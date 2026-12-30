/* PluginKit - manager process side: host death detection and restart policy. */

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

void Manager::OnInstanceDown(PluginInstance* inst, uint32_t exitCode, bool pipeBroken) {
  const bool stopping = inst->stop_requested() || quitting() || shuttingDown_;
  if (stopping) {
    pk::LogI("插件 '%s' 已停止 (exitCode=%u%s)", inst->id().c_str(), (unsigned)exitCode,
             pipeBroken ? "，管道已关闭" : "");
    inst->SetState(PS_STOPPED);
    return;
  }
  pk::LogW("插件 '%s' 已退出 (exitCode=%u%s)", inst->id().c_str(), (unsigned)exitCode,
           pipeBroken ? "，管道断开" : "");
  HandleRestartPolicy(inst, exitCode);
}

void Manager::HandleRestartPolicy(PluginInstance* inst, uint32_t exitCode) {
  const PluginManifest& m = inst->manifest();

  /* 三种策略的语义（SPEC 6.4）：
   *   off      永不重启
   *   on-fail  仅非零退出码才重启，且受 max_restarts / restart_window_ms 约束
   *   always   不论退出码都重启，**不受 max_restarts 约束**（真正"总是"），
   *            只保留一个观测用的限流日志，避免崩溃循环把日志刷爆 */
  const bool always = (m.restart == "always");
  bool want = false;
  if (always) {
    want = true;
  } else if (m.restart == "on-fail") {
    want = (exitCode != 0);
  } else {
    want = false;
  }

  if (!want) {
    pk::LogW("插件 '%s'：重启策略 '%s' 表示不重启 (exitCode=%u)",
             inst->id().c_str(), m.restart.c_str(), (unsigned)exitCode);
    inst->SetState(PS_FAILED);
    return;
  }

  if (!always) {
    /* ---- 时间窗：过期就把预算清零（A 方案）----------------------------
     * 只在"本窗口已有重启记录"且距那次已超过 restart_window_ms 时重置；
     * window=0 表示关掉自动重置（保留老行为）。 */
    const uint32_t windowMs = m.restartWindowMs > 0 ? (uint32_t)m.restartWindowMs : 0;
    if (windowMs > 0) {
      const uint64_t start = inst->restart_window_start_ms();
      const uint64_t now = pk::TickMs();
      if (start != 0 && now >= start && (now - start) > windowMs) {
        pk::LogI("插件 '%s'：距本窗口首次重启已 %llu ms（窗口 %u ms），重启预算已重置",
                 inst->id().c_str(), (unsigned long long)(now - start),
                 (unsigned)windowMs);
        inst->ResetRestartBudget();
      }
    }

    const uint32_t maxR = m.maxRestarts < 0 ? 0u : (uint32_t)m.maxRestarts;
    if (inst->restarts() >= maxR) {
      pk::LogE("插件 '%s'：已超过 max_restarts=%u（窗口 %d ms 内），不再重启",
               inst->id().c_str(), (unsigned)maxR, m.restartWindowMs);
      inst->SetState(PS_FAILED);
      return;
    }
    /* 本次是窗口内第一次重启 → 记下窗口起点 */
    if (inst->restarts() == 0) inst->SetRestartWindowStartMs(pk::TickMs());
  }

  inst->IncRestarts();

  if (always) {
    /* 不限次数，但每 10 次提醒一次，避免"一直在重启"被日志淹没却无人察觉 */
    const uint32_t n = inst->restarts();
    if (n <= 3 || (n % 10) == 0) {
      pk::LogW("插件 '%s'：正在重启（第 %u 次；restart=always 不受 max_restarts 限制）",
               inst->id().c_str(), (unsigned)n);
    }
  } else {
    const uint32_t maxR = m.maxRestarts < 0 ? 0u : (uint32_t)m.maxRestarts;
    pk::LogW("插件 '%s'：正在重启（第 %u/%u 次尝试）", inst->id().c_str(),
             (unsigned)inst->restarts(), (unsigned)maxR);
  }
  Sleep(500);
  if (!inst->WaitSessionIdle(3000)) {
    pk::LogE("插件 '%s'：上一个会话尚未结束，无法重启",
             inst->id().c_str());
    inst->SetState(PS_FAILED);
    return;
  }
  if (!inst->StartAsync()) {
    pk::LogE("插件 '%s'：重启时拉起宿主失败", inst->id().c_str());
    inst->SetState(PS_FAILED);
  }
}

} /* namespace mgr */
} /* namespace pk */
