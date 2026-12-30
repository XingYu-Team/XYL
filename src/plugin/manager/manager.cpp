/* PluginKit - manager implementation. */

#include "manager.h"

#include <windows.h>

#include <stdio.h>

#include <algorithm>
#include <chrono>
#include <string>
#include <vector>

#include "control_server.h"
#include "manager_internal.h"
#include "manager_util.h"
#include "pk_frame.h"
#include "pk_log.h"
#include "pk_platform.h"

namespace pk {
namespace mgr {

Manager::Manager()
    : ctl_(NULL),
      quitEvent_(NULL),
      tickerStop_(0),
      tickerRunning_(false),
      managerPid_(0),
      nextReqId_(1),
      quitting_(false),
      shuttingDown_(false) {
  quitEvent_ = CreateEventW(NULL, TRUE, FALSE, NULL);
  managerPid_ = pk::CurrentPid();
}

Manager::~Manager() {
  {
    std::lock_guard<std::mutex> lk(mu_);
    shuttingDown_ = true;
    quitting_ = true;
  }
  if (quitEvent_ != NULL) SetEvent(quitEvent_);

  InterlockedExchange(&tickerStop_, 1);
  if (tickerThread_.joinable()) tickerThread_.join();

  if (ctl_ != NULL) {
    /* No control-connection thread may still touch this object once we start
     * tearing it down: release blocked callers first, then drain. */
    AbortPendingRpcs("manager is being destroyed");
    ctl_->Stop();
    delete ctl_;
    ctl_ = NULL;
  }

  std::vector<PluginInstance*> list;
  {
    std::lock_guard<std::mutex> lk(mu_);
    for (std::map<std::string, PluginInstance*>::iterator it = instances_.begin();
         it != instances_.end(); ++it) {
      list.push_back(it->second);
    }
    instances_.clear();
  }
  for (size_t i = 0; i < list.size(); ++i) delete list[i];

  if (quitEvent_ != NULL) {
    CloseHandle(quitEvent_);
    quitEvent_ = NULL;
  }
}

/* ------------------------------------------------------------------ init */

bool Manager::Init(const ManagerOptions& opt, std::string* err) {
  opt_ = opt;

  std::vector<PluginManifest> manifests;
  std::vector<std::string> warnings;
  const bool scanOk = ScanPluginDir(opt_.pluginDir, &manifests, &warnings);
  for (size_t i = 0; i < warnings.size(); ++i) pk::LogW("%s", warnings[i].c_str());
  if (!scanOk) {
    if (err != NULL) *err = "plugin directory not readable: " + opt_.pluginDir;
    pk::LogE("无法枚举插件目录 '%s'", opt_.pluginDir.c_str());
    return false;
  }

  pk::LogI("插件目录：%s", opt_.pluginDir.c_str());
  pk::LogI("共发现 %u 个插件", (unsigned)manifests.size());
  for (size_t i = 0; i < manifests.size(); ++i) {
    const PluginManifest& m = manifests[i];
    pk::LogI("  %-16s version=%-10s dll=%s [%s] auto_start=%d priority=%d restart=%s",
             m.id.c_str(), m.version.c_str(), m.dllName.c_str(),
             m.dllExists ? "在磁盘" : "缺失", (int)m.autoStart, m.priority,
             m.restart.c_str());
  }

  const bool hostOk = !opt_.hostPath.empty() && pk::FileExists(opt_.hostPath);
  if (!hostOk) {
    pk::LogE("未找到宿主可执行文件 %s，插件无法启动",
             opt_.hostPath.c_str());
  }

  /* start order: dependencies first, then priority, then id */
  std::vector<std::string> orderWarnings;
  std::vector<size_t> order = StartOrderOf(manifests, &orderWarnings);
  for (size_t i = 0; i < orderWarnings.size(); ++i) pk::LogW("%s", orderWarnings[i].c_str());

  InstanceOptions iopt;
  iopt.hostPath = opt_.hostPath;
  iopt.session = opt_.session;
  iopt.pluginDir = opt_.pluginDir;
  iopt.managerPid = managerPid_;
  iopt.verbose = opt_.verbose;

  {
    std::lock_guard<std::mutex> lk(mu_);
    for (size_t i = 0; i < manifests.size(); ++i) {
      PluginInstance* inst = new PluginInstance(manifests[i], iopt, this);
      instances_[manifests[i].id] = inst;
    }
    order_.clear();
    for (size_t i = 0; i < order.size(); ++i) {
      order_.push_back(manifests[order[i]].id);
    }
  }

  /* control channel：嵌入模式（enableCtl = false）不创建、不监听任何命名管道。
   * ctl_ 保持 NULL 时，析构与 ShutdownAll 里的空指针判断负责收尾。 */
  if (opt_.enableCtl) {
    ctl_ = new ControlServer(this);
    std::string ctlErr;
    if (!ctl_->Start(opt_.session, &ctlErr)) {
      pk::LogE("控制通道启动失败：%s", ctlErr.c_str());
    }
  } else {
    pk::LogD("控制通道已关闭（enable_ctl=0）：不监听命名管道");
  }

  /* heartbeat / supervision thread */
  tickerRunning_ = true;
  tickerThread_ = std::thread(&Manager::TickerMain, this);

  /* auto start */
  if (opt_.noAutoStart) {
    pk::LogI("--no-auto-start：插件已登记但未启动");
  } else {
    std::vector<PluginInstance*> toStart;
    for (size_t i = 0; i < order_.size(); ++i) {
      PluginInstance* inst = Find(order_[i]);
      if (inst == NULL) continue;
      if (!inst->manifest().autoStart) {
        pk::LogI("插件 '%s'：auto_start=false，未启动", inst->id().c_str());
        continue;
      }
      toStart.push_back(inst);
    }
    for (size_t i = 0; i < toStart.size(); ++i) {
      if (!hostOk) {
        pk::LogE("插件 '%s'：未启动，宿主可执行文件缺失", toStart[i]->id().c_str());
        continue;
      }
      if (!toStart[i]->manifest().dllExists) {
        pk::LogE("插件 '%s'：未启动，dll 缺失：%s", toStart[i]->id().c_str(),
                 toStart[i]->manifest().dllPath.c_str());
        toStart[i]->SetLastError(PK_E_NOT_FOUND, "dll not found");
        toStart[i]->SetState(PS_FAILED);
        continue;
      }
      if (!toStart[i]->StartAsync()) {
        pk::LogE("插件 '%s'：启动失败", toStart[i]->id().c_str());
      }
    }
  }
  return true;
}

/* ------------------------------------------------------------------ run loop */

int Manager::Run() {
  pk::LogI("manager 已进入运行状态 (session=%s, pid=%u)", opt_.session.c_str(),
           (unsigned)managerPid_);
  const uint64_t startMs = pk::TickMs();

  for (;;) {
    if (quitting()) break;
    WaitForSingleObject(quitEvent_, 200);
    if (quitting()) break;
    if (opt_.runForMs != 0 && (pk::TickMs() - startMs) >= (uint64_t)opt_.runForMs) {
      pk::LogI("--run-for %ums 已到期，开始退出", (unsigned)opt_.runForMs);
      RequestQuit("run-for elapsed");
      break;
    }
  }

  pk::LogI("正在停止所有插件");
  ShutdownAll();
  pk::LogI("manager 已停止");
  return 0;
}

void Manager::RequestQuit(const std::string& reason) {
  {
    std::lock_guard<std::mutex> lk(mu_);
    if (quitting_) return;
    quitting_ = true;
  }
  pk::LogI("收到退出请求：%s", reason.c_str());
  if (quitEvent_ != NULL) SetEvent(quitEvent_);
}

bool Manager::quitting() const {
  std::lock_guard<std::mutex> lk(mu_);
  return quitting_;
}

void Manager::ShutdownAll() {
  /* Release every ctl `call` that is still waiting for a plugin reply.  Without
   * this a wedged plugin RPC would keep its control-connection thread blocked
   * for the whole caller-supplied timeout, and the server would have to wait
   * (or worse, outlive us) before it could be destroyed. */
  AbortPendingRpcs("manager is shutting down");

  std::vector<PluginInstance*> list = Snapshot();
  std::vector<PluginInstance*> waiting;

  for (size_t i = 0; i < list.size(); ++i) {
    if (list[i]->session_active() || StateIsLive(list[i]->state())) {
      list[i]->StopAsync(kStopTimeoutMs);
      waiting.push_back(list[i]);
    } else {
      list[i]->SetState(PS_STOPPED);
    }
  }

  /* kStopTimeoutMs for the polite stop + 1s of slack; a plugin whose rpc thread
   * is busy will not answer and gets terminated below. */
  const uint64_t deadline = pk::TickMs() + kStopTimeoutMs + 1000;
  for (;;) {
    bool allDown = true;
    for (size_t i = 0; i < waiting.size(); ++i) {
      if (!waiting[i]->down_reported() || waiting[i]->session_active()) {
        allDown = false;
        break;
      }
    }
    if (allDown) break;
    if (pk::TickMs() >= deadline) break;
    Sleep(20);
  }

  for (size_t i = 0; i < waiting.size(); ++i) {
    if (!waiting[i]->down_reported()) {
      pk::LogW("插件 '%s'：未在超时内停止，强制终止", waiting[i]->id().c_str());
      waiting[i]->KillProcess();
      waiting[i]->WaitDown(2000);
    }
  }
  for (size_t i = 0; i < list.size(); ++i) list[i]->WaitSessionIdle(3000);

  InterlockedExchange(&tickerStop_, 1);
  if (tickerThread_.joinable()) tickerThread_.join();
  tickerRunning_ = false;

  if (ctl_ != NULL) ctl_->Stop();
}

/* ------------------------------------------------------------------ ticker */

void Manager::TickerMain() {
  pk::LogD("ticker 线程已启动");
  for (;;) {
    if (InterlockedCompareExchange(&tickerStop_, 0, 0) != 0) break;
    const uint64_t now = pk::TickMs();
    std::vector<PluginInstance*> list = Snapshot();
    for (size_t i = 0; i < list.size(); ++i) list[i]->Ticker(now);
    ExpirePending(now);
    Sleep(100);
  }
  pk::LogD("ticker 线程已退出");
}

/* ------------------------------------------------------------------ helpers */

PluginInstance* Manager::Find(const std::string& id) const {
  std::lock_guard<std::mutex> lk(mu_);
  std::map<std::string, PluginInstance*>::const_iterator it = instances_.find(id);
  return (it == instances_.end()) ? NULL : it->second;
}

std::vector<PluginInstance*> Manager::Snapshot() const {
  std::lock_guard<std::mutex> lk(mu_);
  std::vector<PluginInstance*> out;
  for (size_t i = 0; i < order_.size(); ++i) {
    std::map<std::string, PluginInstance*>::const_iterator it = instances_.find(order_[i]);
    if (it != instances_.end()) out.push_back(it->second);
  }
  if (out.size() != instances_.size()) {
    /* keep any instance missing from the order list (defensive) */
    for (std::map<std::string, PluginInstance*>::const_iterator it = instances_.begin();
         it != instances_.end(); ++it) {
      if (std::find(out.begin(), out.end(), it->second) == out.end()) out.push_back(it->second);
    }
  }
  return out;
}

void Manager::FillEntry(PluginInstance* inst, pk::Value* out) {
  out->set("id", pk::Value(inst->id()));
  out->set("pid", pk::Value((int32_t)inst->pid()));
  out->set("state", pk::Value(std::string(StateName(inst->state()))));
  out->set("version", pk::Value(inst->manifest().version));
  out->set("restarts", pk::Value((int32_t)inst->restarts()));
  out->set("uptimeMs", pk::Value((int64_t)inst->uptime_ms()));
}

/* ------------------------------------------------------------------ control commands */

void Manager::OpList(pk::Value* result) {
  pk::Value arr = pk::Value::Array();
  std::vector<PluginInstance*> list = Snapshot();
  for (size_t i = 0; i < list.size(); ++i) {
    pk::Value entry = pk::Value::Map();
    FillEntry(list[i], &entry);
    arr.push(entry);
  }
  result->set("count", pk::Value((int32_t)list.size()));
  result->set("plugins", arr);
}

int Manager::OpStatus(const std::string& id, pk::Value* result) {
  PluginInstance* inst = Find(id);
  if (inst == NULL) return PK_E_NOT_FOUND;

  const PluginManifest& m = inst->manifest();
  FillEntry(inst, result);
  result->set("name", pk::Value(m.name));
  result->set("dll", pk::Value(m.dllPath));
  result->set("dllExists", pk::Value(m.dllExists));
  result->set("dir", pk::Value(m.dirPath));
  result->set("requires", pk::Value(m.requires));
  result->set("requiresCef", pk::Value(m.requiresCef));
  result->set("priority", pk::Value((int32_t)m.priority));
  result->set("autoStart", pk::Value(m.autoStart));
  result->set("restart", pk::Value(m.restart));
  result->set("maxRestarts", pk::Value((int32_t)m.maxRestarts));
  result->set("lastStatus", pk::Value((int32_t)inst->last_status()));
  result->set("lastStatusName", pk::Value(std::string(pk::StatusName(inst->last_status()))));
  result->set("lastError", pk::Value(inst->last_error()));
  result->set("exitCode", pk::Value((int32_t)inst->exit_code()));
  result->set("stopRequested", pk::Value(inst->stop_requested()));

  pk::Value deps = pk::Value::Array();
  for (size_t i = 0; i < m.requiresPlugins.size(); ++i) deps.push(pk::Value(m.requiresPlugins[i]));
  result->set("requiresPlugins", deps);

  pk::Value subs = pk::Value::Array();
  std::vector<std::string> topics = inst->subscriptions();
  for (size_t i = 0; i < topics.size(); ++i) subs.push(pk::Value(topics[i]));
  result->set("subscriptions", subs);

  pk::Value cfg = pk::Value::Map();
  for (std::map<std::string, std::string>::const_iterator it = m.config.begin();
       it != m.config.end(); ++it) {
    cfg.set(it->first.c_str(), pk::Value(it->second));
  }
  result->set("config", cfg);
  return PK_OK;
}

int Manager::OpLoad(const std::string& id, pk::Value* result) {
  PluginInstance* inst = Find(id);
  if (inst == NULL) return PK_E_NOT_FOUND;

  result->set("id", pk::Value(id));

  if (inst->is_ready()) {
    result->set("state", pk::Value(std::string("ready")));
    result->set("alreadyRunning", pk::Value(true));
    return PK_OK;
  }

  if (!inst->manifest().dllExists) {
    result->set("state", pk::Value(std::string("failed")));
    result->set("error", pk::Value(std::string("dll not found: " + inst->manifest().dllPath)));
    inst->SetLastError(PK_E_NOT_FOUND, "dll not found");
    inst->SetState(PS_FAILED);
    return PK_E_NOT_FOUND;
  }

  /* let a previous generation finish before spawning again */
  inst->WaitSessionIdle(3000);
  if (!inst->StartAsync()) return PK_E_STATE;

  const uint64_t deadline = pk::TickMs() + 10000;
  for (;;) {
    const PluginState st = inst->state();
    if (st == PS_READY) {
      /* 人工拉起成功 = 让运维拿回完整预算：否则一个耗尽过 max_restarts 的插件
       * 会被"历史计数"永久钉死——ctl restart 只能续一条命，下次一死就判超限。 */
      if (inst->restarts() != 0) {
        pk::LogI("插件 '%s'：人工加载成功，重启预算已重置（原 restarts=%u）",
                 id.c_str(), (unsigned)inst->restarts());
        inst->ResetRestartBudget();
      }
      result->set("state", pk::Value(std::string(StateName(st))));
      return PK_OK;
    }
    if (st == PS_FAILED || st == PS_STOPPED) {
      result->set("state", pk::Value(std::string(StateName(st))));
      result->set("error", pk::Value(inst->last_error()));
      const int last = inst->last_status();
      return last != PK_OK ? last : PK_E_STATE;
    }
    if (pk::TickMs() >= deadline) {
      result->set("state", pk::Value(std::string(StateName(inst->state()))));
      return PK_E_TIMEOUT;
    }
    Sleep(25);
  }
}

int Manager::OpUnload(const std::string& id, pk::Value* result) {
  PluginInstance* inst = Find(id);
  if (inst == NULL) return PK_E_NOT_FOUND;

  result->set("id", pk::Value(id));

  const PluginState st = inst->state();
  if (!inst->session_active() && !StateIsLive(st)) {
    /* never started (or already down): nothing to stop */
    if (st != PS_FAILED) inst->SetState(PS_STOPPED);
    result->set("state", pk::Value(std::string(StateName(inst->state()))));
    result->set("alreadyStopped", pk::Value(true));
    return PK_OK;
  }

  inst->StopAsync(kStopTimeoutMs);
  inst->WaitStop(kStopTimeoutMs);
  if (!inst->WaitDown(4000)) {
    pk::LogW("插件 '%s'：unload 超时，强制终止", id.c_str());
    inst->KillProcess();
    inst->WaitDown(3000);
  }
  inst->WaitSessionIdle(3000);
  if (inst->state() != PS_FAILED) inst->SetState(PS_STOPPED);

  result->set("state", pk::Value(std::string(StateName(inst->state()))));
  return PK_OK;
}

int Manager::OpRestart(const std::string& id, pk::Value* result) {
  PluginInstance* inst = Find(id);
  if (inst == NULL) return PK_E_NOT_FOUND;

  pk::Value ignored = pk::Value::Map();
  OpUnload(id, &ignored);
  inst->WaitSessionIdle(3000);

  const int rc = OpLoad(id, result);
  if (rc != PK_OK) return rc;
  result->set("restarted", pk::Value(true));
  return PK_OK;
}

void Manager::OpShutdown() {
  RequestQuit("ctl shutdown");
}

int Manager::OpPing(pk::Value* result) {
  result->set("pong", pk::Value((int32_t)1));
  result->set("pid", pk::Value((int32_t)managerPid_));
  result->set("session", pk::Value(opt_.session));
  return PK_OK;
}

/* ------------------------------------------------------------------ listener callbacks */

void Manager::OnStateChanged(PluginInstance* inst, PluginState st) {
  pk::LogD("状态：%s -> %s", inst->id().c_str(), StateName(st));
  if (opt_.observer != NULL) {
    /* 先取完数据再出锁调外层：observer 属于宿主，可能回连 PkEmbed* API。
     * last_status() 只锁 PluginInstance 自己的递归锁，不涉及 manager 的 mu_。 */
    const std::string id = inst->id();
    const std::string state = StateName(st);
    const int status = inst->last_status();
    opt_.observer->OnEmbedState(id, state, status);
  }
}

} /* namespace mgr */
} /* namespace pk */
