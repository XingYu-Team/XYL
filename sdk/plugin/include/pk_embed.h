/* PluginKit - pkembed: 把 PluginKit 作为"嵌入式插件系统"接进宿主程序的 C ABI。
 *
 * Frozen contract: do not modify.  版本不兼容时 PK_EMBED_API_VERSION 递增。
 *
 * 设计意图
 * --------
 * 宿主程序（游戏 / 桌面应用 / 服务）**不需要**知道 pkhost.exe / 命名管道 /
 * pk::Value 的存在。它只做三件事：
 *
 *   PkEmbedCreate(&cfg, &e, err, sizeof err)   -- 交给 PluginKit 一个插件目录
 *   PkEmbedStart(e)                            -- 内部起线程,不霸占调用方主线程
 *   PkEmbedCall(e, "cef_browser", "browser.create", "url=about:blank", ...)
 *
 * 进程模型不变：每个插件仍是独立的 pkhost.exe 子进程，插件崩溃不会影响宿主。
 * 控制通道（命名管道 ctl）**默认关闭**，只有 cfg.enable_ctl = 1 才监听，
 * 便于开发期用 scripts\ctl.cmd 从外部检查状态。
 *
 * 线程模型
 * --------
 * - 所有 PkEmbed* 函数可从任意线程调用，内部加锁。
 * - PkEmbedCall 是**同步**的：等插件返回或超时（cfg.rpc_timeout_ms）。
 *   不要在 UI 线程上用超时很长的方式调用它。
 * - 回调（on_log / on_state / on_event）在 PluginKit 自己的线程上触发，
 *   回调里不要再调 PkEmbedCall（会自锁到超时），只做投递/记录。
 * - 想知道"PluginKit 自己停了"（例如外部用 ctl 发了 shutdown），用 PkEmbedWaitStop
 *   阻塞等；不要靠轮询 PkEmbedIsStarted 的返回值猜。
 * - 两套超时各管一段，互不覆盖：PkEmbedCall 用 cfg.rpc_timeout_ms；
 *   命名管道 ctl 的 call 用管理器自己的默认值（5000 ms，见 SPEC §5）。
 *
 * C++11 / x64 / Win7 SP1+，与工程其余部分一致。本头文件同时可被 C 编译器包含。
 *
 * 编码提醒：本文件含 UTF-8 中文注释。MSVC 下请加 /utf-8（本工程 build.yml 里已有）；
 * 不加会得到 warning C4819（仅警告，不影响编译）。gcc/clang 默认即 UTF-8，无此问题。
 *
 * 运行期兼容性（宿主分发时最容易搞错的一条）
 * ------------------------------------------
 * XingYu.Plugin.System.lib 只是**链接期**的 import lib；运行期 exe 靠 `LoadLibrary("XingYu.Plugin.System.dll")`
 * 按名字解析。所以：
 *   - 只改 DLL 内部逻辑、**导出表与 ABI 不变** → 直接替换 XingYu.Plugin.System.dll，宿主**不必重编**；
 *   - 导出表或任何函数签名/结构布局变了 → 宿主**必须**用新的 XingYu.Plugin.System.lib 重编。
 * 这就是 PkEmbedApiVersion() 存在的理由：宿主启动时先比版本，不一致就别往下走。
 */
#ifndef PK_EMBED_H
#define PK_EMBED_H

#include <stdint.h>

#include "pk_status.h"

#ifdef __cplusplus
extern "C" {
#endif

/* 契约版本。宿主应把它与 PkEmbedApiVersion() 的返回值比对。 */
#define PK_EMBED_API_VERSION 1

/* 输出缓冲区不够：不是错误，*out_need 已写入所需长度（含结尾 '\0'）。
 * 取值刻意避开 PkStatus（全部 <= 0）。 */
#define PK_EMBED_NEED_BUFFER 1

/* ---- 链接方式 ----------------------------------------------------------
 * 构建 XingYu.Plugin.System.dll 时定义 PK_EMBED_BUILD；
 * 宿主默认按 dllimport 使用；要静态链入就定义 PK_STATIC_LINK。 */
#if defined(PK_EMBED_BUILD)
#  define PK_EMBED_API __declspec(dllexport)
#elif defined(PK_STATIC_LINK)
#  define PK_EMBED_API
#else
#  define PK_EMBED_API __declspec(dllimport)
#endif

/* 不透明句柄。一个进程可以有多个实例（不同插件目录互不干扰）。 */
typedef struct PkEmbed PkEmbed;

/* 日志级别。数值与 include/pk_log.h 的 LogLevel **逐项相同**，
 * 这样嵌入方不必为了日志级别去包含 C++ 头。 */
typedef enum PkEmbedLogLevel {
  PK_EMBED_LOG_TRACE = 0,
  PK_EMBED_LOG_DEBUG = 1,
  PK_EMBED_LOG_INFO  = 2,
  PK_EMBED_LOG_WARN  = 3,
  PK_EMBED_LOG_ERROR = 4,
  PK_EMBED_LOG_FATAL = 5
} PkEmbedLogLevel;

/* ---- 回调（都可为 NULL）----
 * 全部参数都是 UTF-8 字符串，生命周期只到回调返回为止，要留存请自己拷贝。
 * plugin_id 为空串表示"与某个插件无关的系统级消息"（例如管理器自身的启动/停止日志），
 * 宿主在做日志分类时需要处理这种情况。 */
typedef void (*PkEmbedOnLog)(void* user, int level, const char* plugin_id,
                             const char* text);
typedef void (*PkEmbedOnState)(void* user, const char* plugin_id,
                               const char* state, int32_t status);
/* topic 形如 "cef.loadEnd"；payload_text 是扁平文本（规则见 PkEmbedCall 说明）。
 * topic **不是枚举**：插件自定义主题（如 hello 的 "hello.evt"）可以是任意字符串，
 * CEF 插件的 6 个主题列在 SPEC §8。宿主应按"认得的处理、认不得的忽略"来写。 */
typedef void (*PkEmbedOnEvent)(void* user, const char* plugin_id,
                               const char* topic, const char* payload_text);

typedef struct PkEmbedConfigV1 {
  uint32_t struct_size;    /* 必填：sizeof(PkEmbedConfigV1)。用于将来加字段。 */
  uint32_t api_version;    /* 必填：PK_EMBED_API_VERSION。 */

  const char* plugin_dir;  /* 必填：插件根目录（其下每个子目录一个 plugin.ini） */
  const char* host_path;   /* 可空：pkhost.exe 绝对路径；空 = 与 XingYu.Plugin.System.dll 同目录 */
  const char* session;     /* 可空：会话名，影响管道名与日志文件名；空 = "embed" */
  const char* log_dir;     /* 可空：不落盘；非空则写 <log_dir>\pkmgr_<session>.log
                            * 目录不存在时**由实现负责创建**（宿主不必自己 mkdir）。
                            * 文件是**追加**模式（每次 Create 不清空旧内容），同 session 的
                            * 两个实例会交错追加到同一个文件；session 不同则各一份。 */

  int32_t  enable_ctl;     /* 1 = 额外监听命名管道控制通道（默认 0 = 不监听） */
  int32_t  auto_start;     /* 1 = **创建时**即按插件清单的 auto_start 拉起宿主进程
                            *     （默认 1）。0 = 只登记不启动，之后用 PkEmbedLoad 逐个拉。
                            * 注意时序：插件在 PkEmbedCreate 阶段就开始起了，不是 Start。 */
  uint32_t rpc_timeout_ms; /* PkEmbedCall 的默认超时；0 = 5000 */

  void*    user;           /* 原样回传给下面三个回调 */
  PkEmbedOnLog   on_log;
  PkEmbedOnState on_state;
  PkEmbedOnEvent on_event;

  /* 追加字段（struct_size 机制：老宿主填小的 struct_size 时会自动取默认值） */
  int32_t  log_min_level;  /* 低于此级别的日志不推给 on_log，省宿主侧过滤开销。
                            * 取值见 PkEmbedLogLevel；-1 = 不过滤（默认）。
                            * 注意：这只影响回调，不影响写入 log_dir 的文件。 */
} PkEmbedConfigV1;

/* ---- 版本 ---- */
PK_EMBED_API uint32_t PkEmbedApiVersion(void);

/* ---- 生命周期 ----
 * Create 失败返回负的 PkStatus，并把原因写进 errbuf（UTF-8）；**成功时不写 errbuf**。
 * cfg.enable_ctl 为 1 且同 session 的控制通道已被别的实例占用时，Create 返回
 * PK_E_ALREADY（宿主可用它恢复"另一个实例已在运行"的提示）。
 * Destroy 会先 Stop(5000) 再释放；*e 置 NULL，可重复调用。
 *
 * 多实例：一个进程可以有多个实例，但 session **必须互不相同**（管道名按 session 拼）。
 * 另外 CEF 是进程级单例（CefInitialize 全进程只能一次），所以带 CEF 插件的实例
 * 在一个进程里最多只能有一个。 */
PK_EMBED_API int32_t PkEmbedCreate(const PkEmbedConfigV1* cfg, PkEmbed** out,
                                   char* errbuf, uint32_t errbuf_cap);
PK_EMBED_API void    PkEmbedDestroy(PkEmbed** e);

/* 起内部线程（ticker + 生命周期），立即返回。重复调用返回 PK_E_ALREADY。
 * 插件首启发生在 **PkEmbedCreate** 阶段（见 cfg.auto_start），所以 Create 返回后
 * 可能已经有 pkhost.exe 子进程在跑；Start 只是把"运行/等待"这条线程挑起来。
 * 需要"全部就绪再继续"请配合 on_state 回调或 PkEmbedList 轮询。
 * cfg.auto_start = 0 时不会自动拉起任何插件，崩溃自动重启也只在插件被拉起来之后才谈得上。 */
PK_EMBED_API int32_t PkEmbedStart(PkEmbed* e);

/* 请求退出并最多等 timeout_ms；超时返回 PK_E_TIMEOUT（此时后台线程可能还在收尾，
 * 收尾期间仍可能触发回调，但 Destroy 依旧安全）。幂等：未启动时返回 PK_OK。 */
PK_EMBED_API int32_t PkEmbedStop(PkEmbed* e, uint32_t timeout_ms);

/* 状态：**1 = 正在运行，0 = 已停止，负数 = 句柄无效**
 * （就是布尔语义，不是 PK_OK 语义；`e == NULL` 返回 PK_E_INVALID_ARG。
 *   已 Destroy 的悬垂指针属于未定义行为，本库不做句柄合法性校验，宿主自己别再用。）
 * 想知道"它自己停了"（比如外部用 ctl 发了 shutdown），用 PkEmbedWaitStop 阻塞等，
 * 不要靠反复轮询这个函数。 */
PK_EMBED_API int32_t PkEmbedIsStarted(PkEmbed* e);

/* 阻塞等待"PluginKit 自己停下来"（外部 ctl shutdown、内部致命错误、或已 Stop）。
 * timeout_ms = 0 表示不等待、立即返回当前状态。返回 PK_OK 表示已停止；
 * PK_E_TIMEOUT 表示还在跑。这样宿主主线程可以直接用它替代轮询。 */
PK_EMBED_API int32_t PkEmbedWaitStop(PkEmbed* e, uint32_t timeout_ms);

/* ---- 调用插件 RPC ----
 * args 是"扁平键值文本"： "url=about:blank;width=800;height=600"
 *   - ';' 分隔键值对，第一个 '=' 左边是键，右边是值；值可以是空串；
 *   - 整个 args 为 NULL 或 "" 表示空参数表；
 *   - 只支持扁平 map（本工程 RPC 参数本来就是扁平的）。要嵌套/二进制，
 *     用 PkEmbedCallRaw 直接收发 pk::Value 编码的字节流。
 * 结果用同一套文本规则写进 out（二进制值显示为 <bin len=N>）。
 * out 为空指针或 out_cap 不够时返回 PK_EMBED_NEED_BUFFER 并填 *out_need。 */
PK_EMBED_API int32_t PkEmbedCall(PkEmbed* e, const char* plugin_id,
                                 const char* method, const char* args,
                                 char* out, uint32_t out_cap, uint32_t* out_need);

/* 原始字节版：in 是 pk::Value 顶层 Map 的编码（include/pk_wire.h）。
 * 成功时 *out 由 PluginKit 分配，**必须**用 PkEmbedFreeBuf 归还
 * （首字节是 0x07 / VT_MAP 表示顶层是 Map）。
 * 二者可都为 NULL/0（等同于空 map）。
 * **空应答**的表示：`*out == NULL` 且 `*out_len == 0`，返回 PK_OK（不是错误）。 */
PK_EMBED_API int32_t PkEmbedCallRaw(PkEmbed* e, const char* plugin_id,
                                    const char* method,
                                    const uint8_t* in, uint32_t in_len,
                                    uint8_t** out, uint32_t* out_len);
/* 归还 CallRaw 分配的缓冲区。缓冲区归属**库**而不是某个实例：把 A 实例拿到的缓冲
 * 交给 B 实例（或本库任意句柄）释放都是安全的；传 NULL 安全。 */
PK_EMBED_API void    PkEmbedFreeBuf(PkEmbed* e, void* buf);

/* ---- 查询 ----
 * 全部插件的状态，扁平文本，每行一个插件：
 *   id=hello;state=ready;pid=1234;version=1.0.0;restarts=0;uptimeMs=5123
 * 缓冲区不足返回 PK_EMBED_NEED_BUFFER 并填 *out_need；
 * **成功时 *out_need 也写实际长度（含结尾 '\0'）**，所以可以先传 NULL/0 问长度。
 *
 * state 的合法取值（与 SPEC §5 的状态机一致）：
 *   discovered | handshaking | loaded | ready | stopping | stopped | failed
 * 宿主通常只需要关心 ready 与 failed；handshaking 是握手期的中间态，会短暂出现；
 * stopping 也可能短暂可见（正在收尾），**不要依赖它出现**，也不要拿它做同步条件。
 *
 * 文本里嵌套值的渲染：顶层 Map/Array 算第 1 层，**最多展开到第 2 层**，
 * 第 3 层起折叠成 `{...}` / `[...]`；二进制一律 `<bin len=N>`。
 *
 * 注意：这里的扁平文本格式（分号分隔、无空格）与命名管道 ctl 的 `key = value`
 * 逐行格式**刻意不同**——后者是给人/老脚本看的（tests\smoke.cmd 用 findstr 匹配），
 * 前者是给 C 宿主解析用的。不要期待两者能互相替换。 */
PK_EMBED_API int32_t PkEmbedList(PkEmbed* e, char* out, uint32_t out_cap,
                                 uint32_t* out_need);

/* 单个插件状态，同上规则（单行）。id 不存在返回 PK_E_NOT_FOUND。 */
PK_EMBED_API int32_t PkEmbedStatus(PkEmbed* e, const char* id,
                                   char* out, uint32_t out_cap, uint32_t* out_need);

/* ---- 手动装卸 ----
 * - `PkEmbedLoad` 对**已经 ready** 的插件是幂等的：返回 PK_OK，不改 pid、不改 state、
 *   不重启（不会给 PK_E_ALREADY）。
 * - `PkEmbedUnload` 之后 `state` 变 `stopped`，可以再用 `PkEmbedLoad` 拉回来（新 pid）。
 *   `PkEmbedUnload` 本身不改 `restarts`；但 `Load` 成功会清零重启预算（见 SPEC §7）。
 * - **`pid` 在插件停止后仍保留上一代（已死）的 pid**，宿主不要拿它判断存活，
 *   要判断就用 `state`。
 * - `uptimeMs` = **距最近一次进入 ready 的毫秒数**。崩溃/重启/人工 load・restart 后归零；
 *   进入停止态后这个数仍会继续增长，**此时它不再有意义**，不能当作"存活时长"。 */
PK_EMBED_API int32_t PkEmbedLoad(PkEmbed* e, const char* id);
PK_EMBED_API int32_t PkEmbedUnload(PkEmbed* e, const char* id);
PK_EMBED_API int32_t PkEmbedRestart(PkEmbed* e, const char* id);

/* 最近一次失败的详细原因（UTF-8），句柄内保存，下一次可能被覆盖。
 * 只用于把错误码翻成人能看懂的话；不要在回调里长期持有。 */
PK_EMBED_API const char* PkEmbedLastError(PkEmbed* e);

#ifdef __cplusplus
} /* extern "C" */
#endif

#endif /* PK_EMBED_H */
