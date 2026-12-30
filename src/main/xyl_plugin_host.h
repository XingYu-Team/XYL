// XYL 客户端 · PluginKit 嵌入运行时（XingYu.Plugin.System.dll）生命周期与本地 RPC 桥。
// 仅供 XingYu.Main 内部使用（后续 /xyl/plugin/* 本地命令可通过这里的函数桥接）。
// 说明：所有函数线程安全；plugin_host_start/stop 幂等；回调只投递日志，不重入 PkEmbed。
#pragma once

#include <string>

namespace xyl {

// 启动嵌入插件运行时（插件目录 = <exe>\XYLData\Plugins；目录不存在则失败且不创建）。
// 成功返回 true；失败返回 false 并把可读原因写入 *error（调用方只记日志、不阻断启动）。
// 重复调用：已启动时直接返回 true。
bool plugin_host_start(std::string* error);

// 停止插件运行时：显式 PkEmbedStop(5000) + PkEmbedDestroy；可重复调用（幂等）。
void plugin_host_stop();

// 取全部插件状态（直接返回 PkEmbedList 的扁平文本：每行 id=...;state=...;...）。
// 未启动 / 失败返回 false 并写 *error；成功返回 true 并写 *flat_text（*error 清空）。
bool plugin_host_list(std::string* flat_text, std::string* error);

// 调用插件 RPC（PkEmbedCall）：args 为扁平键值文本（"k=v;k2=v2"；空串 = 空参数表）。
// 成功返回 true 并写 *out（PkEmbedCall 的扁平结果文本）；失败返回 false 并写 *error。
// 同步调用；超时由运行时 rpc_timeout_ms（5000ms）决定。
bool plugin_host_call(const std::string& id, const std::string& method,
                      const std::string& args, std::string* out, std::string* error);

}  // namespace xyl
