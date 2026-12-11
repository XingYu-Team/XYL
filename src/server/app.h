// app.h —— 服务装配与路由
// 职责：读取 server.json 配置、初始化账号库与元数据服务、注册 HTTP 路由、进程主循环。
#pragma once

#include <cstdint>
#include <string>

namespace xyl {

struct ServerConfig {
  std::string bind = "127.0.0.1";
  uint16_t port = 7010;
};

// exeDir 需带尾反斜杠。文件缺失视为使用默认值（不算错误）。
bool LoadServerConfig(const std::string& exeDir, ServerConfig& cfg, std::string& err);

// 启动服务并阻塞直到 Ctrl+C；返回进程退出码。
int RunServer();

}  // namespace xyl
