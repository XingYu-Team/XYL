// XYL 客户端 · PluginKit 嵌入运行时（XingYu.Plugin.System.dll）生命周期与本地 RPC 桥。
// 仅供 XingYu.Main 内部使用（/xyl/plugin/* 本地命令通过这里的函数桥接）。
// 说明：list/call/load/unload/restart 可并发调用（PkEmbed API 线程安全）；stop 会拒绝新操作
// 并等待在途操作结束后再 PkEmbedStop(5000)+PkEmbedDestroy；start/stop 幂等；
// 回调只投递日志，不重入 PkEmbed。
#pragma once

#include <string>

namespace xyl {

// 启动嵌入插件运行时（插件目录 = <exe>\XYLData\Plugins；目录不存在则失败且不创建）。
// 启动前设置 XYL_PLUGIN_STATE_DIR=<exe>\XYLData\Config\plugins 与 XYL_ROOT_DIR=<exe 目录>，
// 由 pkhost 子进程继承（供插件内 API.OS/Logger 解析 XYL 根）；设置失败只 WARN 并继续。
// 成功返回 true；失败返回 false 并把可读原因写入 *error（调用方只记日志、不阻断启动）。
// 重复调用：已启动时直接返回 true；若另一个 stop 正在进行会等其结束。
bool plugin_host_start(std::string* error);

// 停止插件运行时：拒绝新操作、等待在途 list/call/load/unload/restart 结束后显式
// PkEmbedStop(5000) + PkEmbedDestroy；可重复调用（幂等；并发 stop 会等待前一次完成）。
void plugin_host_stop();

// 运行时是否可用（句柄存在、未在停止、PkEmbedIsStarted()==1）。
bool plugin_host_is_started();

// 取全部插件状态（直接返回 PkEmbedList 的扁平文本：每行 id=...;state=...;...）。
// 未启动 / 失败返回 false 并写 *error；成功返回 true 并写 *flat_text（*error 清空）。
bool plugin_host_list(std::string* flat_text, std::string* error);

// 调用插件 RPC（PkEmbedCall）：args 为扁平键值文本（"k=v;k2=v2"；空串 = 空参数表）。
// 成功返回 true 并写 *out（PkEmbedCall 的扁平结果文本）；失败返回 false 并写 *error。
// 同步调用；超时由运行时 rpc_timeout_ms（5000ms）决定。可并发；不要在 UI 线程直接调用，
// 本地命令应通过 /xyl/plugin/job 的 worker 线程执行。
bool plugin_host_call(const std::string& id, const std::string& method,
                      const std::string& args, std::string* out, std::string* error);

// 手动装卸/重启插件（PkEmbedLoad/PkEmbedUnload/PkEmbedRestart）；成功 true、失败 false+error。
// 可并发调用；未启动/正在停止时失败。id 为空直接失败。
bool plugin_host_load(const std::string& id, std::string* error);
bool plugin_host_unload(const std::string& id, std::string* error);
bool plugin_host_restart(const std::string& id, std::string* error);

}  // namespace xyl
