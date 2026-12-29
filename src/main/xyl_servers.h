// XYL 客户端 · 服务器列表存储与 Minecraft Java 1.7+ SLP Ping（原生模块，供 /xyl/servers/* 端点调用）
// 存储：<exe>/XYLData/Config/servers.json（UTF-8 无 BOM，原子写）。
// Ping：直连 host:port 的 Java SLP（handshake next state=1 + status），不做 SRV / legacy / Query / RCON。
#pragma once

#include <string>
#include <vector>

namespace xyl {

struct ServerEntry {
  std::string name;
  std::string host;
  int port = 25565;
  bool favorite = false;
};

struct ServerPingResult {
  bool online = false;
  int latency_ms = 0;
  int players_online = 0;
  int players_max = 0;
  std::string version;
  std::string motd;
  std::string error;
};

// 读取 <exe>/XYLData/Config/servers.json：
//   · 文件不存在 → out 清空、error 清空、返回 true（首次运行时正常）；
//   · 文件存在但损坏/结构非法/任一条目无效 → 返回 false 并给出可读 error（不静默丢数据）；
//   · 成功 → out 为文件中的全部条目（保持原顺序）。
bool LoadServers(std::vector<ServerEntry>& out, std::string& error);

// 写入 <exe>/XYLData/Config/servers.json：
//   · 先校验（name/host 非空、port 1..65535）；非法 → false + error，不落盘；
//   · 临时文件 + 原子替换（MOVEFILE_REPLACE_EXISTING），不留下半截 JSON；目录缺失自动创建。
bool SaveServers(const std::vector<ServerEntry>& servers, std::string& error);

// Minecraft Java 1.7+ Server List Ping（直连 host:port）。
//   · 成功：online=true，latency_ms 为建连+请求往返耗时，players_online/players_max，version=version.name，
//     motd=description 扁平化（字符串或 {text,extra} 递归拼接）；
//   · 失败：online=false，error 为非空可读原因（超时/连接失败/DNS/协议/解析），不抛异常、不泄露 socket；
//   · timeout_ms 覆盖建连与读写整体（<=0 按 2000ms 处理）；响应超过 1MB 视为协议错误；
//   · 线程安全：可被多个后台线程并发调用（无共享可变全局；Winsock 初始化用 once）。
ServerPingResult PingServer(const std::string& host, int port, int timeout_ms);

// 辅助（可选）：servers.json 的绝对路径；ConfigDir 不可用时返回空串。
std::string ServersFilePath();

}  // namespace xyl
