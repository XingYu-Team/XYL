// XYL 客户端 · MC 依赖准备与进程启动。
//
// 职责边界：
//   EnsureGameFiles —— 把 client.jar / libraries / asset index 落到本地并校验 sha1
//   BuildCommandLine —— 拼出完整 java 命令行（纯计算，可单独自测）
//   LaunchGame —— CreateProcess 拉起 java，并把子进程输出逐行回调出去
#pragma once

#include <windows.h>

#include <functional>
#include <string>

#include "xyl_mc.h"

namespace xyl {

struct LaunchOptions {
  std::string version_id;    // "1.20.1"
  std::string username;      // 显示名
  std::string uuid;          // 离线 UUID（带横线）
  std::string access_token;  // 离线模式下任意非空串
  std::string java_exe;      // java.exe 绝对路径
  std::string game_dir;      // 实例目录（存档、options.txt 等）
  // 认证服务器根地址（形如 http://127.0.0.1:7010/）。非空时会在 jvm 参数区
  // 注入 -javaagent:<exe>\XYLData\Tools\authlib-injector.jar=<该地址>，把 MC 的认证请求重定向到
  // 我们自己的 Yggdrasil 服务端。为空则保持原版（会去连 Mojang 并报 401）。
  std::string auth_server_url;
  int width = 0;             // 0 表示使用游戏默认
  int height = 0;
  // 一键进服（可选）：join_server 非空时，在 BuildArguments 的 game 参数末尾追加
  // --server <join_server> --port <join_port>；为空时完全不追加，保持既有行为。
  std::string join_server;
  int join_port = 25565;
};

using LogSink = std::function<void(const std::string&)>;

// 返回 MC 数据根目录：<exe目录>/.minecraft
std::string GameRoot();

// 准备依赖文件。已存在且 sha1 匹配的文件会跳过。
bool EnsureGameFiles(const LaunchOptions& opt,
                     const McVersion& ver,
                     const LogSink& log,
                     std::string& error);

// 拼装 java 命令行（不含 exe 本身，仅参数；用于日志与自测）。
std::string BuildArguments(const LaunchOptions& opt, const McVersion& ver);

// 启动游戏。返回 true 表示进程已成功创建（不代表游戏能正常进游戏）。
// 子进程 stdout/stderr 会被合并读取并按行推给 log。
bool LaunchGame(const LaunchOptions& opt,
                const McVersion& ver,
                const LogSink& log,
                std::string& error);

}  // namespace xyl
