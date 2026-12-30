/* PluginKit - pkembed: C ABI 层（实现 include/pk_embed.h 的 16 个导出）。
 *
 * 本文件只放：
 *   1. 句柄 PkEmbed 的生命周期（Create/Start/Stop/WaitStop/Destroy/IsStarted）
 *   2. 回调桥 EmbedObserver（ManagerObserver -> 宿主的三个回调）
 *   3. 实例注册表 + 系统级日志扇出（plugin_id = "" 的那些消息）
 *   4. RPC/装卸的转调（Invoke / NormalizeTarget / CallInternal / OpWrap）
 *   5. 16 个 PK_EMBED_API 导出，每个都套 try/catch(...)：异常绝不穿越 C ABI
 *
 * 文本与缓冲（"k=v;k=v" 规则、<bin len=N>、out_need 协议）在 pkembed_text.cpp；
 * 两边共享的声明 + "契约没写清、实现时拍板"的 13 条说明在 pkembed_internal.h。
 *
 * 进程模型没变：插件仍是独立的 pkhost.exe 子进程；命名管道 ctl 默认不监听。
 *
 * 线程模型：生命周期三件套用 lifeMu 串行化；run 线程的完成通知用 doneMu + doneCv；
 * lastError 用 errMu。回调在 PluginKit 自己的线程上触发且不持本文件的锁，
 * 所以宿主可以在回调里安全调用 PkEmbedList/Status 这类轻量接口。
 */

#include "pkembed_internal.h"

#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>

#include <chrono>
#include <exception>
#include <new>

#include "manager.h"
#include "pk_frame.h"
#include "pk_log.h"
#include "pk_platform.h"
#include "pk_status.h"
#include "pk_wire.h"

/* 文本层在 pkembed_text.cpp；这里显式引名字，保持调用点与原实现逐字一致。 */
using pk::embed::Dec;
using pk::embed::DecU;
using pk::embed::DecodePayload;
using pk::embed::EmitText;
using pk::embed::EntryLine;
using pk::embed::EventPayloadText;
using pk::embed::FlattenText;
using pk::embed::NormalizeState;
using pk::embed::ParseArgText;

namespace {

const uint32_t kDefaultRpcTimeoutMs = 5000;  /* pk_embed.h：0 = 5000 */
const uint32_t kDestroyStopMs = 5000;        /* pk_embed.h：Destroy 内部 Stop(5000) */
const char kDefaultSession[] = "embed";      /* pk_embed.h：空 = "embed" */

} /* namespace */

PkEmbed::PkEmbed()
    : rpcTimeoutMs(kDefaultRpcTimeoutMs),
      logMinLevel(-1),
      user(NULL),
      onLog(NULL),
      onState(NULL),
      onEvent(NULL),
      mgr(NULL),
      obs(NULL),
      started(false),
      stopped(false),
      runDone(false) {
  lastError[0] = '\0';
}

/* 析构函数定义在 EmbedObserver 之后（那里才是不完整类型的定义点）：
 * 否则 `delete obs` 会报 C4150（删除指向不完整类型的指针）。 */

/* ================================================================== 小工具 */

namespace {

/* 取 DLL 自身所在目录（带结尾反斜杠）。
 *
 * 为什么不是宿主 exe 的目录：XingYu.Plugin.System.dll 与 pkhost.exe 是"一套东西"，宿主
 * （游戏/服务/pkmgr）可能放在完全不同的地方。GET_MODULE_HANDLE_EX_FLAG_PIN
 * 顺带把本 DLL 钉在进程里到退出——这样即使宿主忘了 PkEmbedDestroy，也不会出现
 * "DLL_PROCESS_DETACH 时后台线程还在本 DLL 里跑"这种经典崩溃。 */
std::string SelfDirectory(std::string* err) {
  HMODULE mod = NULL;
  const BOOL ok = ::GetModuleHandleExW(
      GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
      reinterpret_cast<LPCWSTR>(&PkEmbedCreate), &mod);
  if (!ok || mod == NULL) {
    if (err != NULL) *err = "GetModuleHandleExW 取不到 XingYu.Plugin.System.dll 的模块句柄";
    return std::string();
  }

  wchar_t buf[MAX_PATH * 4];
  const DWORD cap = (DWORD)(sizeof(buf) / sizeof(buf[0]));
  const DWORD n = ::GetModuleFileNameW(mod, buf, cap);
  if (n == 0 || n >= cap) {
    if (err != NULL) *err = "GetModuleFileNameW 取不到 XingYu.Plugin.System.dll 的路径";
    return std::string();
  }

  std::wstring w(buf, n);
  const size_t slash = w.find_last_of(L"\\/");
  if (slash == std::wstring::npos) {
    if (err != NULL) *err = "XingYu.Plugin.System.dll 的路径里没有目录分隔符";
    return std::string();
  }
  w.resize(slash + 1);
  return pk::Utf8FromWide(w.c_str());
}

/* 相对路径按当前工作目录解析成绝对路径（与 pkmgr.exe 一致）：pkhost.exe 是
 * 另一个进程，它的 CWD 不一定还是我们的。 */
std::string AbsPath(const std::string& p) {
  if (p.empty()) return p;
  const std::wstring w = pk::WideFromUtf8(p);
  const DWORD need = ::GetFullPathNameW(w.c_str(), 0, NULL, NULL);
  if (need == 0) return p;
  std::vector<wchar_t> buf((size_t)need + 1, L'\0');
  const DWORD got = ::GetFullPathNameW(w.c_str(), (DWORD)buf.size(), &buf[0], NULL);
  if (got == 0 || got >= (DWORD)buf.size()) return p;
  return pk::Utf8FromWide(&buf[0]);
}

/* 把 errbuf 写成 UTF-8 的原因并返回错误码。 */
int32_t Fail(char* errbuf, uint32_t errbufCap, int32_t code, const std::string& msg) {
  if (errbuf != NULL && errbufCap > 0) {
    std::string m = msg;
    if (m.size() >= (size_t)errbufCap) m.resize((size_t)errbufCap - 1);
    memcpy(errbuf, m.c_str(), m.size());
    errbuf[m.size()] = '\0';
  }
  return code;
}

} /* namespace */

/* ========================================================== 实例注册与系统日志 */

/* plugin_id = "" 表示"与具体插件无关的系统级消息"（管理器自身的启动/停止等）。
 *
 * 插件日志走 ManagerObserver（带 plugin_id）；系统级消息只从 pk_log 的 primary
 * sink 出来，这里把它们也转给 on_log。多个实例共享同一个 sink，所以用一张全局
 * 注册表扇出——注册表本身故意"永不析构"（new 之后不 delete），否则进程退出时的
 * 静态析构 + 后台线程日志就是典型的退出期崩溃。 */
namespace {

std::mutex& RegistryMutex() {
  static std::mutex* m = new std::mutex();
  return *m;
}

std::vector<PkEmbed*>& Registry() {
  static std::vector<PkEmbed*>* v = new std::vector<PkEmbed*>();
  return *v;
}

/* 正在投递中的 sink 次数（由 RegistryMutex 保护）。注销实例时必须等它归零，
 * 否则"释放实例"和"另一个线程正拿着它的指针调回调"就会撞在一起。 */
int& ActiveDeliveries() {
  static int* n = new int(0);
  return *n;
}

std::condition_variable& RegistryCv() {
  static std::condition_variable* cv = new std::condition_variable();
  return *cv;
}

void SystemLogSink(void* user, int level, const char* line, uint64_t tickMs) {
  (void)user;
  (void)tickMs;
  if (line == NULL) return;
  /* 行格式：<iso> [L] text —— 只把 text 交给宿主（与插件日志的裸文本一致）。 */
  const char* body = strstr(line, "] ");
  body = (body != NULL) ? (body + 2) : line;
  /* 插件日志已经由 ManagerObserver 带 plugin_id 送出，这里不重复。 */
  if (strncmp(body, "host:", 5) == 0) return;

  std::vector<PkEmbed*> copy;
  {
    std::lock_guard<std::mutex> lk(RegistryMutex());
    ++ActiveDeliveries(); /* 与快照同一把锁：注销后再不会有新的投递指到旧实例 */
    copy = Registry();
  }
  for (size_t i = 0; i < copy.size(); ++i) {
    copy[i]->DeliverLog(level, std::string(), std::string(body));
  }
  {
    std::lock_guard<std::mutex> lk(RegistryMutex());
    if (--ActiveDeliveries() == 0) RegistryCv().notify_all();
  }
}

/* 注意锁序：pk_log 的 g_mutex 会包住 sink 调用，而 sink 要拿 RegistryMutex，
 * 所以 SetLogSink 一律在**释放 RegistryMutex 之后**调用，避免反向持有。 */
void RegisterInstance(PkEmbed* e) {
  bool install = false;
  {
    std::lock_guard<std::mutex> lk(RegistryMutex());
    Registry().push_back(e);
    install = (Registry().size() == 1);
  }
  if (install) pk::SetLogSink(&SystemLogSink, NULL);
}

void UnregisterInstance(PkEmbed* e) {
  bool clear = false;
  {
    std::lock_guard<std::mutex> lk(RegistryMutex());
    std::vector<PkEmbed*>& v = Registry();
    for (size_t i = 0; i < v.size(); ++i) {
      if (v[i] == e) {
        v.erase(v.begin() + (ptrdiff_t)i);
        break;
      }
    }
    clear = v.empty();
  }
  {
    /* 等在途投递退出（正常情况下是 0，最多等 2s，绝不无限等）。 */
    std::unique_lock<std::mutex> lk(RegistryMutex());
    RegistryCv().wait_for(lk, std::chrono::milliseconds(2000),
                          []() { return ActiveDeliveries() == 0; });
  }
  if (clear) pk::SetLogSink(NULL, NULL);
}

/* 同 session 的 ctl 管道是不是已经被别人监听。
 *
 * 注意 PipeNameForControl() 返回的是**裸名字**（"pluginkit.<session>.ctl"），
 * 管道客户端 API 要的是全名，所以要自己补 "\\\\.\\pipe\\"。漏了这个前缀时
 * WaitNamedPipe 会以 ERROR_PATH_NOT_FOUND/BAD_PATHNAME 失败，被误判成"已被占用"。
 *
 * WaitNamedPipe(0) 不建立连接，只问"有空闲实例吗"：
 *   TRUE                        = 有人在听 -> 占用
 *   FALSE + ERROR_FILE_NOT_FOUND= 名字不存在 -> 空闲
 *   其他（SEM_TIMEOUT 等）      = 管道存在但忙 -> 按占用处理 */
bool CtlPipeInUse(const std::string& session) {
  const std::string full = "\\\\.\\pipe\\" + pk::PipeNameForControl(session);
  const std::wstring name = pk::WideFromUtf8(full);
  if (name.empty()) return false;
  if (::WaitNamedPipeW(name.c_str(), 0)) return true;
  const DWORD err = ::GetLastError();
  if (err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND ||
      err == ERROR_INVALID_NAME) {
    return false;
  }
  return true;
}

} /* namespace */

void PkEmbed::DeliverLog(int level, const std::string& pluginId, const std::string& text) {
  PkEmbedOnLog cb = onLog; /* Create 之后只读，不需要加锁 */
  if (cb == NULL) return;
  if (logMinLevel >= 0 && level < logMinLevel) return;
  try {
    cb(user, level, pluginId.c_str(), text.c_str());
  } catch (...) {
  }
}

/* ================================================================== 回调桥 */

/* ManagerObserver -> 宿主回调。三个方法都不持 PkEmbed 的锁（配置字段 Create 之后
 * 只读），因为宿主回调可能回头调 PkEmbed*。异常在这里吞掉：它们是从 Manager 的
 * 线程里冒出来的，不能让 std::bad_alloc 穿透到 IPC 循环。 */
class EmbedObserver : public pk::mgr::ManagerObserver {
 public:
  explicit EmbedObserver(PkEmbed* owner) : owner_(owner) {}

  virtual void OnEmbedLog(int level, const std::string& pluginId, const std::string& text) {
    owner_->DeliverLog(level, pluginId, text);
  }

  virtual void OnEmbedState(const std::string& pluginId, const std::string& state, int status) {
    try {
      PkEmbedOnState cb = owner_->onState;
      if (cb == NULL) return;
      const char* st = NormalizeState(state.c_str());
      cb(owner_->user, pluginId.c_str(), st, (int32_t)status);
    } catch (...) {
    }
  }

  virtual void OnEmbedEvent(const std::string& pluginId, const std::string& topic,
                            const pk::Value& payload) {
    try {
      PkEmbedOnEvent cb = owner_->onEvent;
      if (cb == NULL) return;
      /* topic 形如 "cef.loadEnd"；payload_text 与 PkEmbedCall 用同一套文本规则。
       * 事件体多是 pk::Writer 编码的 binary，也可能是插件 publish 的裸文本，
       * 统一交给 EventPayloadText 处理——它不会失败，也不会把异常漏进会话线程。 */
      const std::string text = EventPayloadText(payload);
      cb(owner_->user, pluginId.c_str(), topic.c_str(), text.c_str());
    } catch (...) {
    }
  }

 private:
  EmbedObserver(const EmbedObserver&);
  EmbedObserver& operator=(const EmbedObserver&);
  PkEmbed* owner_;
};

/* 正常路径到不了这里（Destroy 先 Stop 再 delete）；只有 Create 中途失败会走到。
 * 那时 Manager 要么还没建、要么只是 Init 失败（还没起 ticker/插件）。
 * 万一带着活插件进来也安全：~Manager 会 KillProcess + WaitSessionIdle 收干净。 */
PkEmbed::~PkEmbed() {
  if (run.joinable()) {
    /* 不可达（Destroy 发现线程还在跑时选择泄漏对象而不是 delete）。真到了这里，
     * 宁可把 Manager/observer 一起泄漏，也不能让后台线程跑在已释放的内存上。 */
    run.detach();
    mgr = NULL;
    obs = NULL;
    return;
  }
  delete mgr;
  mgr = NULL;
  delete obs; /* 必须在 mgr 之后：Manager 只拿它当裸指针 */
  obs = NULL;
}

/* ================================================================== 生命周期 */

void PkEmbed::SetLastErr(int status, const std::string& detail) {
  std::string s = pk::StatusName(status);
  s += " (";
  s += Dec((int64_t)status);
  s += ")";
  if (!detail.empty()) s += ": " + detail;

  std::lock_guard<std::mutex> lk(errMu);
  const size_t cap = sizeof(lastError) - 1;
  if (s.size() > cap) s.resize(cap);
  memcpy(lastError, s.c_str(), s.size());
  lastError[s.size()] = '\0';
}

void PkEmbed::ThreadMain() {
  /* Manager::Run() = 等退出信号 + ShutdownAll（停插件、停 ticker、停 ctl）。
   * 兜一层是为了让 runDone 一定被置上，否则 Stop 会白等到超时。 */
  try {
    if (mgr != NULL) mgr->Run();
  } catch (...) {
  }
  {
    std::lock_guard<std::mutex> lk(doneMu);
    runDone = true;
  }
  doneCv.notify_all();
}

int32_t PkEmbed::StopLocked(uint32_t timeoutMs) {
  if (mgr == NULL) return PK_OK;

  if (!started) {
    /* 没 Start 过也要把已起来的插件收掉：Manager::Init 里 ticker 与 auto_start
     * 插件都已经在跑。Run() 是唯一公开的"等退出 + 收尾"入口，先 RequestQuit
     * 再同步调它 → quitting() 已为真，立刻 ShutdownAll 后返回。 */
    if (stopped) return PK_OK;
    mgr->RequestQuit("PkEmbedStop（未 Start）");
    try {
      mgr->Run();
    } catch (...) {
    }
    stopped = true;
    return PK_OK;
  }

  mgr->RequestQuit("PkEmbedStop");
  bool done = false;
  {
    std::unique_lock<std::mutex> lk(doneMu);
    done = doneCv.wait_for(lk, std::chrono::milliseconds((int64_t)timeoutMs),
                           [this]() { return runDone; });
  }
  if (!done) {
    SetLastErr(PK_E_TIMEOUT, "后台线程在超时内未结束，仍在收尾");
    return PK_E_TIMEOUT;
  }
  if (run.joinable()) run.join(); /* 线程已置 runDone，join 只是同步，很快 */
  started = false;
  stopped = true;
  return PK_OK;
}

/* 事件体与 RPC 应答的 payload 在协议里是 `payload:binary`（SPEC §5），即
 * pk::Writer 编码过的 pk::Value。文本通道必须先解码再套文本规则，
 * 否则宿主只会看到 "<bin len=77>"。非 binary 的值原样使用。
 * 这个定义放在第一个匿名 namespace 里（见 FlattenText 之前），因为
 * EmbedObserver 在更靠前的位置就要用它。 */

/* ================================================================== 调用实现 */

namespace {

/* 已编码参数 -> Manager::OpCall -> 应答 payload（**未解码**，交给调用方决定）。 */
int32_t Invoke(PkEmbed* e, const std::string& id, const std::string& meth,
               const std::vector<uint8_t>& encodedArgs, pk::Value* payloadOut) {
  const pk::Value in = pk::Value::Binary(encodedArgs.empty() ? NULL : (const void*)&encodedArgs[0],
                                         encodedArgs.size());

  pk::Value result = pk::Value::Map();
  const int rc = e->mgr->OpCall(id, meth, &in, &result, e->rpcTimeoutMs);
  if (rc != PK_OK) {
    std::string why = "调用 '" + id + "." + meth + "' 失败";
    if (rc == PK_E_NOT_FOUND) {
      why += "：没有这个插件";
    } else if (rc == PK_E_NO_TARGET) {
      why += "：插件不存在或未就绪";
    } else if (rc == PK_E_TIMEOUT) {
      why += "：在 " + DecU((uint64_t)e->rpcTimeoutMs) + "ms 内无应答";
    }
    e->SetLastErr(rc, why);
    return rc;
  }

  /* OpCall 拿到应答只说明"通信成功"；插件自己的返回码在 status 里。 */
  const int32_t status = (int32_t)result.getInt("status", PK_OK);
  if (status < 0) {
    std::string why = "插件 '" + id + "' 的 '" + meth + "' 返回 ";
    why += pk::StatusName(status);
    const std::string detail = result.getStr("statusName");
    if (!detail.empty()) why += "（" + detail + "）";
    e->SetLastErr(status, why);
    return status;
  }

  const pk::Value* body = result.find("payload");
  *payloadOut = (body != NULL) ? *body : pk::Value();
  return PK_OK;
}

/* 校验 id/method 并规范化（插件 id 一律小写，与 ctl 的行为一致）。 */
int32_t NormalizeTarget(PkEmbed* e, const char* plugin_id, const char* method, std::string* id,
                        std::string* meth) {
  *id = pk::LowerAscii(pk::Trim(plugin_id != NULL ? plugin_id : ""));
  *meth = pk::Trim(method != NULL ? method : "");
  if (id->empty()) {
    e->SetLastErr(PK_E_INVALID_ARG, "plugin_id 不能为空");
    return PK_E_INVALID_ARG;
  }
  if (meth->empty()) {
    e->SetLastErr(PK_E_INVALID_ARG, "method 不能为空");
    return PK_E_INVALID_ARG;
  }
  if (e->mgr == NULL) {
    e->SetLastErr(PK_E_STATE, "句柄尚未初始化");
    return PK_E_STATE;
  }
  return PK_OK;
}

/* 扁平文本参数 -> 编码流 -> 未解码的应答 payload。 */
int32_t CallInternal(PkEmbed* e, const char* plugin_id, const char* method, const char* args,
                     pk::Value* payloadOut) {
  std::string id;
  std::string meth;
  const int32_t nrc = NormalizeTarget(e, plugin_id, method, &id, &meth);
  if (nrc != PK_OK) return nrc;

  pk::Value argMap;
  ParseArgText(args, &argMap);
  pk::Writer w;
  w.value(argMap);
  return Invoke(e, id, meth, w.data(), payloadOut);
}

/* Load/Unload/Restart 共用：转调 Op*，结果 map 丢掉，只回状态码。 */
int32_t OpWrap(PkEmbed* e, const char* plugin_id, int which) {
  const std::string id = pk::LowerAscii(pk::Trim(plugin_id != NULL ? plugin_id : ""));
  const char* verb = (which == 0) ? "load" : (which == 1) ? "unload" : "restart";
  if (id.empty()) {
    e->SetLastErr(PK_E_INVALID_ARG, "id 不能为空");
    return PK_E_INVALID_ARG;
  }
  if (e->mgr == NULL) {
    e->SetLastErr(PK_E_STATE, "句柄尚未初始化");
    return PK_E_STATE;
  }

  pk::Value result = pk::Value::Map();
  int rc = PK_E_INTERNAL;
  if (which == 0) {
    rc = e->mgr->OpLoad(id, &result);
  } else if (which == 1) {
    rc = e->mgr->OpUnload(id, &result);
  } else {
    rc = e->mgr->OpRestart(id, &result);
  }
  if (rc != PK_OK) {
    std::string why = std::string("插件 '") + id + "' " + verb + " 失败";
    const std::string detail = result.getStr("error");
    if (!detail.empty()) why += "：" + detail;
    e->SetLastErr(rc, why);
  }
  return rc;
}

} /* namespace */

/* ================================================================== 导出实现 */

extern "C" {

PK_EMBED_API uint32_t PkEmbedApiVersion(void) { return (uint32_t)PK_EMBED_API_VERSION; }

PK_EMBED_API int32_t PkEmbedCreate(const PkEmbedConfigV1* cfg, PkEmbed** out, char* errbuf,
                                   uint32_t errbuf_cap) {
  try {
    if (out != NULL) *out = NULL;
    if (errbuf != NULL && errbuf_cap > 0) errbuf[0] = '\0';

    if (out == NULL) return Fail(errbuf, errbuf_cap, PK_E_INVALID_ARG, "out 不能为 NULL");
    if (cfg == NULL) return Fail(errbuf, errbuf_cap, PK_E_INVALID_ARG, "cfg 不能为 NULL");

    /* struct_size 向后兼容：老宿主填的小 = 缺的尾部字段取默认值；
     * 比本 DLL 认识的更大 = 宿主比 DLL 新，无法安全地读那些字节 -> PK_E_ABI。 */
    const uint32_t coreSize = (uint32_t)offsetof(PkEmbedConfigV1, log_min_level);
    if (cfg->struct_size < coreSize || cfg->struct_size > (uint32_t)sizeof(PkEmbedConfigV1)) {
      return Fail(errbuf, errbuf_cap, PK_E_ABI,
                  "struct_size 不兼容：" + Dec((int64_t)cfg->struct_size) + " 不在 [" +
                      Dec((int64_t)coreSize) + ", " +
                      Dec((int64_t)sizeof(PkEmbedConfigV1)) + "] 内");
    }
    if (cfg->api_version != (uint32_t)PK_EMBED_API_VERSION) {
      return Fail(errbuf, errbuf_cap, PK_E_ABI,
                  "api_version 不匹配：" + Dec((int64_t)cfg->api_version) + " != " +
                      Dec((int64_t)PK_EMBED_API_VERSION));
    }
    if (cfg->plugin_dir == NULL || *cfg->plugin_dir == '\0') {
      return Fail(errbuf, errbuf_cap, PK_E_INVALID_ARG, "plugin_dir 不能为空");
    }

    PkEmbed* e = new (std::nothrow) PkEmbed();
    if (e == NULL) return Fail(errbuf, errbuf_cap, PK_E_NOMEM, "内存不足：无法分配句柄");

    /* ---- 配置快照 ---- */
    e->pluginDir = AbsPath(cfg->plugin_dir);
    e->session = (cfg->session != NULL && *cfg->session != '\0') ? std::string(cfg->session)
                                                                : std::string(kDefaultSession);
    e->logDir = (cfg->log_dir != NULL && *cfg->log_dir != '\0') ? AbsPath(cfg->log_dir)
                                                               : std::string();
    e->rpcTimeoutMs = (cfg->rpc_timeout_ms != 0) ? cfg->rpc_timeout_ms : kDefaultRpcTimeoutMs;
    /* log_min_level 是追加字段：老宿主的 struct_size 到不了它，就保持默认 -1。 */
    e->logMinLevel = -1;
    if (cfg->struct_size >= coreSize + (uint32_t)sizeof(int32_t)) {
      e->logMinLevel = cfg->log_min_level;
    }
    e->user = cfg->user;
    e->onLog = cfg->on_log;
    e->onState = cfg->on_state;
    e->onEvent = cfg->on_event;

    /* ---- host_path：空 = XingYu.Plugin.System.dll 同目录的 pkhost.exe ---- */
    if (cfg->host_path != NULL && *cfg->host_path != '\0') {
      e->hostPath = AbsPath(cfg->host_path);
    } else {
      std::string selfErr;
      const std::string selfDir = SelfDirectory(&selfErr);
      if (selfDir.empty()) {
        delete e;
        return Fail(errbuf, errbuf_cap, PK_E_NOT_FOUND,
                    "host_path 为空且无法定位 XingYu.Plugin.System.dll：" + selfErr);
      }
      e->hostPath = pk::JoinPath(selfDir, "pkhost.exe");
    }
    if (!pk::FileExists(e->hostPath)) {
      const std::string missing = e->hostPath;
      delete e;
      return Fail(errbuf, errbuf_cap, PK_E_NOT_FOUND,
                  "找不到宿主可执行文件（host_path）：" + missing);
    }

    /* ---- enable_ctl 时先确认同 session 的控制通道没被别人占着 ----
     * 只有在要监听管道时这条限制才有意义：不监听就没有"抢占"问题，
     * 同一进程里多个不监听 ctl 的实例完全合法。 */
    if (cfg->enable_ctl != 0 && CtlPipeInUse(e->session)) {
      const std::string sess = e->session;
      delete e;
      return Fail(errbuf, errbuf_cap, PK_E_ALREADY,
                  "session '" + sess + "' 的控制通道已被其他实例占用（另一个实例已在运行）");
    }

    /* ---- 日志：log_dir 为空就完全不落盘（也不加强制 stderr sink）。
     * 级别固定 INFO：嵌入模式没有 --verbose，TRACE 只会给 IPC 循环添开销。 ---- */
    pk::SetLogMinLevel(pk::PKL_INFO);
    if (!e->logDir.empty()) {
      if (pk::MakeDirs(e->logDir)) {
        const std::string logFile = pk::JoinPath(e->logDir, "pkmgr_" + e->session + ".log");
        pk::AddFileSink(logFile);
        pk::LogI("pkembed：日志文件 %s", logFile.c_str());
      } else {
        pk::LogW("pkembed：无法创建日志目录 '%s'，本次不落盘", e->logDir.c_str());
      }
    }

    /* ---- observer 必须先于 Manager 存在，并且活得比它久 ---- */
    e->obs = new (std::nothrow) EmbedObserver(e);
    if (e->obs == NULL) {
      delete e;
      return Fail(errbuf, errbuf_cap, PK_E_NOMEM, "内存不足：无法分配回调桥");
    }

    pk::mgr::ManagerOptions opt;
    opt.pluginDir = e->pluginDir;
    opt.session = e->session;
    opt.logDir = e->logDir;
    opt.hostPath = e->hostPath;
    opt.verbose = false;
    opt.noAutoStart = (cfg->auto_start == 0);
    opt.runForMs = 0; /* 一直运行到 PkEmbedStop */
    /* 契约：enable_ctl 默认 0。永远显式赋值，不依赖 ManagerOptions 的默认值。 */
    opt.enableCtl = (cfg->enable_ctl != 0);
    opt.observer = e->obs;

    e->mgr = new (std::nothrow) pk::mgr::Manager();
    if (e->mgr == NULL) {
      delete e;
      return Fail(errbuf, errbuf_cap, PK_E_NOMEM, "内存不足：无法分配 Manager");
    }

    /* 注册到系统日志扇出表：Init 期间管理器自己的日志也要能进 on_log。 */
    RegisterInstance(e);

    std::string initErr;
    if (!e->mgr->Init(opt, &initErr)) {
      const std::string msg = initErr.empty() ? std::string("Manager::Init 失败") : initErr;
      UnregisterInstance(e);
      delete e;
      return Fail(errbuf, errbuf_cap, PK_E_LOAD, msg);
    }

    pk::LogI("pkembed：已创建 (session=%s, plugins=%s, ctl=%d)", e->session.c_str(),
             e->pluginDir.c_str(), (int)opt.enableCtl);
    *out = e;
    return PK_OK;
  } catch (const std::exception& ex) {
    return Fail(errbuf, errbuf_cap, PK_E_INTERNAL, std::string("Create 抛出异常：") + ex.what());
  } catch (...) {
    return Fail(errbuf, errbuf_cap, PK_E_INTERNAL, "Create 抛出未知异常");
  }
}

PK_EMBED_API void PkEmbedDestroy(PkEmbed** e) {
  try {
    if (e == NULL || *e == NULL) return;
    PkEmbed* x = *e;
    *e = NULL; /* 立刻置空：重复调用 / 重入都安全 */

    bool abandoned = false;
    {
      std::lock_guard<std::mutex> lk(x->lifeMu);
      const int32_t rc = x->StopLocked(kDestroyStopMs);
      if (rc == PK_E_TIMEOUT) {
        abandoned = true; /* 线程还在收尾：释放 = 释放后使用，宁可不释放 */
      } else if (x->run.joinable()) {
        x->run.join();
      }
    }
    if (abandoned) {
      if (x->run.joinable()) x->run.detach();
      return; /* 故意泄漏对象，交给进程退出统一回收 */
    }
    UnregisterInstance(x); /* 先脱离系统日志扇出表，再释放 */
    delete x;
  } catch (...) {
    /* Destroy 没有错误码，异常绝不穿越 ABI。 */
  }
}

PK_EMBED_API int32_t PkEmbedStart(PkEmbed* e) {
  try {
    if (e == NULL) return PK_E_INVALID_ARG;
    std::lock_guard<std::mutex> lk(e->lifeMu);
    if (e->started) return PK_E_ALREADY;
    if (e->mgr == NULL) return PK_E_STATE;
    if (e->stopped) {
      /* 已经 Stop 过：插件已被收干净，不能再启动。 */
      e->SetLastErr(PK_E_STATE, "该句柄已经 Stop 过，不能再 Start");
      return PK_E_STATE;
    }
    {
      std::lock_guard<std::mutex> dl(e->doneMu);
      e->runDone = false;
    }
    try {
      e->run = std::thread(&PkEmbed::ThreadMain, e);
    } catch (...) {
      e->SetLastErr(PK_E_INTERNAL, "无法创建内部线程");
      return PK_E_INTERNAL;
    }
    e->started = true;
    return PK_OK;
  } catch (...) {
    return PK_E_INTERNAL;
  }
}

PK_EMBED_API int32_t PkEmbedStop(PkEmbed* e, uint32_t timeout_ms) {
  try {
    if (e == NULL) return PK_E_INVALID_ARG;
    std::lock_guard<std::mutex> lk(e->lifeMu);
    return e->StopLocked(timeout_ms);
  } catch (...) {
    return PK_E_INTERNAL;
  }
}

PK_EMBED_API int32_t PkEmbedIsStarted(PkEmbed* e) {
  try {
    if (e == NULL) return PK_E_INVALID_ARG;
    /* 布尔语义（不是 PK_OK 语义）：1 = 运行中；0 = 已停止；负数 = 句柄无效。
     * 线程已自行结束（例如外部 ctl shutdown）同样算"已停止"。 */
    bool started = false;
    {
      std::lock_guard<std::mutex> lk(e->lifeMu);
      started = e->started;
    }
    if (!started) return 0;
    std::lock_guard<std::mutex> dl(e->doneMu);
    return e->runDone ? 0 : 1;
  } catch (...) {
    return PK_E_INTERNAL;
  }
}

/* 阻塞等"PluginKit 自己停下来"（外部 ctl shutdown / 内部致命错误 / 已 Stop）。
 * timeout_ms = 0 表示只查一次当前状态。这里**不 join** 线程：join 是 Stop 的事，
 * 两处同时 join 同一个 thread 是未定义行为。 */
PK_EMBED_API int32_t PkEmbedWaitStop(PkEmbed* e, uint32_t timeout_ms) {
  try {
    if (e == NULL) return PK_E_INVALID_ARG;
    bool started = false;
    {
      std::lock_guard<std::mutex> lk(e->lifeMu);
      started = e->started;
    }
    if (!started) return PK_OK; /* 没在跑 = 已停止 */

    std::unique_lock<std::mutex> lk(e->doneMu);
    const bool done = e->doneCv.wait_for(lk, std::chrono::milliseconds((int64_t)timeout_ms),
                                         [e]() { return e->runDone; });
    return done ? PK_OK : PK_E_TIMEOUT;
  } catch (...) {
    return PK_E_INTERNAL;
  }
}
/* ---------------------------------------------------------------- RPC 调用 */

PK_EMBED_API int32_t PkEmbedCall(PkEmbed* e, const char* plugin_id, const char* method,
                                 const char* args, char* out, uint32_t out_cap,
                                 uint32_t* out_need) {
  try {
    if (e == NULL) return PK_E_INVALID_ARG;
    if (out_need == NULL) return PK_E_INVALID_ARG;
    *out_need = 0;

    pk::Value payload;
    const int32_t rc = CallInternal(e, plugin_id, method, args, &payload);
    if (rc != PK_OK) return rc;

    /* 插件应答是 pk::Writer 编码的 binary：先解码成 Value 再套文本规则。 */
    pk::Value decoded;
    if (!DecodePayload(payload, &decoded)) {
      e->SetLastErr(PK_E_INTERNAL, "插件应答的 payload 不是合法的 pk::Value 编码");
      return PK_E_INTERNAL;
    }
    return EmitText(FlattenText(decoded), out, out_cap, out_need);
  } catch (...) {
    return PK_E_INTERNAL;
  }
}

PK_EMBED_API int32_t PkEmbedCallRaw(PkEmbed* e, const char* plugin_id, const char* method,
                                    const uint8_t* in, uint32_t in_len, uint8_t** out,
                                    uint32_t* out_len) {
  try {
    if (e == NULL || out == NULL || out_len == NULL) return PK_E_INVALID_ARG;
    *out = NULL;
    *out_len = 0;

    pk::Value args = pk::Value::Map();
    if (in != NULL && in_len > 0) {
      pk::Reader r((const void*)in, (size_t)in_len);
      if (!r.value(&args) || !args.isMap()) {
        e->SetLastErr(PK_E_INVALID_ARG, "in 不是 pk::Writer 编码的顶层 Map");
        return PK_E_INVALID_ARG;
      }
    }

    std::string id;
    std::string meth;
    const int32_t nrc = NormalizeTarget(e, plugin_id, method, &id, &meth);
    if (nrc != PK_OK) return nrc;

    pk::Writer w;
    w.value(args);
    pk::Value payload;
    const int32_t rc = Invoke(e, id, meth, w.data(), &payload);
    if (rc != PK_OK) return rc;

    /* 契约：*out 是"pk::Value 顶层 Map 的编码"。插件回来的 payload 本来就是
     * 编码好的二进制，**直接原样交给宿主**——再套一层 Writer 的话，宿主用
     * pk::Reader 解出来会得到一个 VT_BINARY 而不是 Map（就是多包一层的 bug）。
     * 只有当 payload 不是二进制（插件回了空/null）时才自己编码一次。 */
    std::vector<uint8_t> outBytes;
    if (payload.type() == pk::VT_BINARY) {
      outBytes = payload.asBinary();
    } else if (!payload.isNull()) {
      pk::Writer rw;
      rw.value(payload);
      outBytes = rw.data();
    }
    if (outBytes.empty()) return PK_OK; /* 空应答：*out 保持 NULL、*out_len = 0 */

    uint8_t* buf = new (std::nothrow) uint8_t[outBytes.size()];
    if (buf == NULL) {
      e->SetLastErr(PK_E_NOMEM, "无法分配应答缓冲区");
      return PK_E_NOMEM;
    }
    memcpy(buf, &outBytes[0], outBytes.size());
    *out = buf;
    *out_len = (uint32_t)outBytes.size();
    return PK_OK;
  } catch (...) {
    return PK_E_INTERNAL;
  }
}

PK_EMBED_API void PkEmbedFreeBuf(PkEmbed* e, void* buf) {
  (void)e; /* 缓冲区属于本 DLL 的 CRT；句柄留给将来校验 */
  try {
    if (buf != NULL) delete[] reinterpret_cast<uint8_t*>(buf);
  } catch (...) {
  }
}

/* ---------------------------------------------------------------- 查询 */

PK_EMBED_API int32_t PkEmbedList(PkEmbed* e, char* out, uint32_t out_cap,
                                 uint32_t* out_need) {
  try {
    if (e == NULL) return PK_E_INVALID_ARG;
    if (out_need == NULL) return PK_E_INVALID_ARG;
    *out_need = 0;
    if (e->mgr == NULL) {
      e->SetLastErr(PK_E_STATE, "句柄尚未初始化");
      return PK_E_STATE;
    }

    pk::Value result = pk::Value::Map();
    e->mgr->OpList(&result);

    std::string text;
    const pk::Value* arr = result.find("plugins");
    if (arr != NULL && arr->isArray()) {
      for (size_t i = 0; i < arr->size(); ++i) {
        if (i != 0) text.push_back('\n'); /* 行间 '\n'，末尾不留空行 */
        text += EntryLine(arr->at(i), false);
      }
    }
    return EmitText(text, out, out_cap, out_need);
  } catch (...) {
    return PK_E_INTERNAL;
  }
}

PK_EMBED_API int32_t PkEmbedStatus(PkEmbed* e, const char* id, char* out, uint32_t out_cap,
                                   uint32_t* out_need) {
  try {
    if (e == NULL) return PK_E_INVALID_ARG;
    if (out_need == NULL) return PK_E_INVALID_ARG;
    *out_need = 0;

    const std::string key = pk::LowerAscii(pk::Trim(id != NULL ? id : ""));
    if (key.empty()) {
      e->SetLastErr(PK_E_INVALID_ARG, "id 不能为空");
      return PK_E_INVALID_ARG;
    }
    if (e->mgr == NULL) {
      e->SetLastErr(PK_E_STATE, "句柄尚未初始化");
      return PK_E_STATE;
    }

    pk::Value result = pk::Value::Map();
    const int rc = e->mgr->OpStatus(key, &result);
    if (rc != PK_OK) {
      e->SetLastErr(rc, "没有插件 '" + key + "'");
      return rc;
    }
    return EmitText(EntryLine(result, true), out, out_cap, out_need);
  } catch (...) {
    return PK_E_INTERNAL;
  }
}

/* ---------------------------------------------------------------- 手动装卸 */

PK_EMBED_API int32_t PkEmbedLoad(PkEmbed* e, const char* id) {
  try {
    if (e == NULL) return PK_E_INVALID_ARG;
    return OpWrap(e, id, 0);
  } catch (...) {
    return PK_E_INTERNAL;
  }
}

PK_EMBED_API int32_t PkEmbedUnload(PkEmbed* e, const char* id) {
  try {
    if (e == NULL) return PK_E_INVALID_ARG;
    return OpWrap(e, id, 1);
  } catch (...) {
    return PK_E_INTERNAL;
  }
}

PK_EMBED_API int32_t PkEmbedRestart(PkEmbed* e, const char* id) {
  try {
    if (e == NULL) return PK_E_INVALID_ARG;
    return OpWrap(e, id, 2);
  } catch (...) {
    return PK_E_INTERNAL;
  }
}

PK_EMBED_API const char* PkEmbedLastError(PkEmbed* e) {
  static const char kEmpty[] = "";
  try {
    if (e == NULL) return kEmpty;
    return e->lastError; /* 固定缓冲：下一次失败前一直有效 */
  } catch (...) {
    return kEmpty;
  }
}

} /* extern "C" */
