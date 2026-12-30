/* PluginKit - pkembed 内部共享头（不对外，不属于 include\ 的冻结契约）。
 *
 * pkembed 拆成两个翻译单元后共享的东西都在这里：
 *   - PkEmbed 句柄结构（只有 pkembed.cpp 真的读写它，但布局放一处免得两份漂移）
 *   - 文本/缓冲函数的原型（pkembed_text.cpp 实现，pkembed.cpp 调用）
 *
 * 为什么拆：C ABI 层（16 个导出 + 生命周期 + 回调桥 + 日志扇出）与文本层
 * （pk::Value <-> "k=v;k=v"、out/out_cap/out_need 协议）没有共享状态，
 * 混在一个 1000+ 行的文件里既难读，也没法两个人同时改。
 *
 * ---------------------------------------------------------------------------
 * 契约没写清、实现时拍板的地方（SPEC/USAGE 会同步这一份；改行为前先对齐）
 * ---------------------------------------------------------------------------
 * 1. 参数文本：";" 分隔，第一个 "=" 左边是键；**键两侧 trim、值逐字保留**
 *    （于是 "text=hello world" 能原样送到插件）；没有 "=" 的片段按"键 + 空值"；
 *    空片段（例如结尾多一个 ";"）跳过；值里**不转义** ";" / "="——要嵌套或
 *    二进制，请用 PkEmbedCallRaw。
 * 2. 结果文本：顶层 Map 按键的字典序输出 "k=v;k=v"（保证同一份数据每次一致）。
 *    嵌套值渲染成 "{k=v;k=v}" / "[a,b]"，**深度上限 2 层**，超出显示
 *    "{...}" / "[...]"，防止深层结构把宿主的固定缓冲撑爆。
 * 3. PkEmbedStatus 的 "lastError=" **总是输出**（为空就是 "lastError="），
 *    宿主可以按固定列切片解析，不必判断字段是否出现。
 * 4. state 名称收敛：Manager 内部的 spawning / connecting 统一映射成
 *    handshaking；PkEmbedList 与 on_state 都只出现 pk_embed.h 列的那 7 个值。
 * 5. PkEmbedStop 在"从未 Start"时也要收尾：Manager::Init 已经起了 ticker 与
 *    auto_start 插件，那种情况下 Stop 会同步跑一次 Run()→ShutdownAll 再返回
 *    PK_OK（幂等）。否则"Create 完忘了 Start"就永远停不掉子进程。
 * 6. PkEmbedWaitStop **不 join 线程**（join 归 Stop），所以它可以与 Stop 并发
 *    调用；返回 PK_OK 只表示"运行线程已结束"，不代表对象已释放。
 * 7. Create 时 host_path 不存在 → **PK_E_NOT_FOUND 快速失败**（Manager::Init
 *    只会记一条错误继续跑，那样 Start 之后一个插件都起不来还看不出原因）。
 * 8. cfg.struct_size 接受区间是 [offsetof(log_min_level),
 *    sizeof(PkEmbedConfigV1)]：更小 = 老宿主（缺的尾部字段取默认值）；
 *    更大 = 宿主比 DLL 新、无法安全读那些字节 → PK_E_ABI。
 * 9. 事件体解码三层策略（**永不失败**）：① 按 pk::Writer 编码解 → 是 Map/Array
 *    就扁平化；② 解不开就当 UTF-8 文本原样给（hello 的 pub 就是裸文本）；
 *    ③ 连文本都不像才给 "<bin len=N>"。RPC 应答则**必须**解得开，否则
 *    PkEmbedCall 返回 PK_E_INTERNAL——那是协议错误，不该被静默美化。
 * 10. on_log 的 text 是**裸消息**：已从 pk_log 的 "<iso> [L] 正文" 里剥掉前缀，
 *     与插件日志（FT_LOG 的 text）格式一致。plugin_id 为空串 = 系统级消息。
 * 11. Destroy 的 Stop(5000) 超时后**故意泄漏对象**（detach 线程、不 delete）：
 *     释放会让后台线程跑在已释放内存上；进程退出时由 OS 统一回收。
 * 12. 带 CEF 插件时 PkEmbedStop(5000) 很可能返回 PK_E_TIMEOUT（CefShutdown
 *     实测 > 5 s），manager 随后会强行 kill、不留残留；宿主应以
 *     PkEmbedDestroy（内部再 Stop(5000) + 强杀）兜底，或把超时调大。
 * 13. 多实例：ManagerOptions::enableCtl 在 manager.h 里默认 **true**（为兼容
 *     老 pkmgr），pkembed 永远按 cfg.enable_ctl 显式赋值，所以对外语义仍是
 *     "默认不监听"。同 session 且 enable_ctl=1 时会探测
 *     \\\\.\\pipe\\pluginkit.<session>.ctl 是否已被占用 → PK_E_ALREADY。
 *     注意 pk::PipeNameForControl() 返回的是**裸名字**，前缀要自己补。
 */
#ifndef PK_EMBED_INTERNAL_H
#define PK_EMBED_INTERNAL_H

#include <windows.h>

#include <stdint.h>

#include <condition_variable>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#include "pk_embed.h"
#include "pk_value.h"

namespace pk {
namespace mgr {
class Manager; /* 只在句柄里存裸指针；完整定义在 manager.h */
}
} /* namespace pk */

class EmbedObserver; /* 定义在 pkembed.cpp（回调桥） */

/* ================================================================== 句柄 */

/* 不透明句柄的真实定义：只有 XingYu.Plugin.System.dll 知道它的布局。 */
struct PkEmbed {
  PkEmbed();
  ~PkEmbed();

  /* 配置快照：字符串已转成 std::string（宿主的 const char* 随时可能失效），
   * 回调与 user 原样保存。Create 之后只读，所以读它们不需要加锁。 */
  std::string pluginDir;
  std::string session;
  std::string logDir;
  std::string hostPath;
  uint32_t rpcTimeoutMs;
  int logMinLevel; /* 低于此级别的日志不推给 on_log；-1 = 不过滤 */
  void* user;
  PkEmbedOnLog onLog;
  PkEmbedOnState onState;
  PkEmbedOnEvent onEvent;

  pk::mgr::Manager* mgr; /* 拥有；Destroy 时 delete */
  EmbedObserver* obs;    /* 拥有；必须比 mgr 活得久（mgr 只存裸指针） */

  std::thread run;
  std::mutex lifeMu; /* started / stopped */
  std::mutex doneMu; /* runDone + doneCv */
  std::mutex errMu;  /* lastError */
  std::condition_variable doneCv;
  bool started;
  bool stopped;
  bool runDone;

  /* 固定长度缓冲：PkEmbedLastError 给的指针在下一次失败前一直有效
   * （std::string 会重新分配，野指针就是这么来的）。 */
  char lastError[1024];

  void ThreadMain();
  void SetLastErr(int status, const std::string& detail);
  /* 交给宿主 on_log（过 log_min_level；异常不外泄）。pluginId 为空 = 系统级消息。 */
  void DeliverLog(int level, const std::string& pluginId, const std::string& text);
  /* 调用者必须持 lifeMu。返回 PK_E_TIMEOUT 表示后台线程可能还在收尾。 */
  int32_t StopLocked(uint32_t timeoutMs);
};

/* ============================================================== 文本/缓冲层 */
/* 实现在 pkembed_text.cpp。全部是纯函数（不碰句柄、不加锁），所以两个翻译
 * 单元之间不引入任何生命周期耦合。 */

namespace pk {
namespace embed {

std::string Dec(int64_t v);  /* 131 -> "131" */
std::string DecU(uint64_t v);
std::string DecD(double v);  /* %g，避免 3.1400000000000001 那种噪声 */

/* 顶层 Map -> "k=v;k=v"（键字典序）；非 Map 结果输出"单个值"。 */
std::string FlattenText(const pk::Value& v);

/* "k1=v1;k2=v2" -> Map（NULL/"" = 空 Map）。规则见本文件顶部第 1 条。 */
void ParseArgText(const char* args, pk::Value* out);

/* 协议里的 payload:binary（pk::Writer 编码的 pk::Value）-> Value。
 * 返回 false = 解不开，调用方决定报错还是退回原值。 */
bool DecodePayload(const pk::Value& v, pk::Value* out);

/* 事件体 -> 文本，三层降级策略（本文件顶部第 9 条），永不失败。 */
std::string EventPayloadText(const pk::Value& payload);

/* 输出缓冲协议：*outNeed 一律写（含结尾 '\0'）；不够或 out==NULL 返回
 * PK_EMBED_NEED_BUFFER，够才写并返回 PK_OK（成功时 *outNeed 也是实际长度）。 */
int32_t EmitText(const std::string& text, char* out, uint32_t outCap, uint32_t* outNeed);

/* Manager 的状态名 -> 契约允许的 7 个值之一（第 4 条）。 */
const char* NormalizeState(const char* s);

/* List / Status 的单行格式（字段名小写、顺序固定；第 3 条）。 */
std::string EntryLine(const pk::Value& e, bool withLastError);

} /* namespace embed */
} /* namespace pk */

#endif /* PK_EMBED_INTERNAL_H */
