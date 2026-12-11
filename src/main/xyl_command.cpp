// XYL 客户端 · 启动器业务命令（/xyl/launch）
//
// 本模块属于业务层，**不接触任何 CEF 类型**：
//   - 日志推送用 xycef_push_log
//   - 命令响应用 XY.CEF.API 提供的 respond 回调
//   - 服务端信封 {ok,data} 的 data 段用字符串平衡括号提取，不引入 JSON 库
// 这样 XY.Main 不需要链接 CEF。
#include "xyl_command.h"

#include <string>
#include <thread>
#include <vector>

#include "xyl_common.h"
#include "xyl_launch.h"
#include "xyl_mc.h"
#include "xyl_net.h"

namespace {

const char kServerBaseDefault[] = "http://127.0.0.1:7010";

// 统一走 API.OS：环境变量 XYL_SERVER > XYLData/Config/server.txt > 默认
std::string ServerBase() { return XY::OS::ServerBase(); }

// 从 {"key":"value"} 里取字符串字段（本地命令体结构固定）
std::string ExtractStringField(const std::string& json, const std::string& key) {
  const std::string marker = "\"" + key + "\":\"";
  const size_t pos = json.find(marker);
  if (pos == std::string::npos) {
    return std::string();
  }
  size_t i = pos + marker.size();
  std::string out;
  while (i < json.size() && json[i] != '"') {
    if (json[i] == '\\' && i + 1 < json.size()) {
      ++i;
    }
    out.push_back(json[i]);
    ++i;
  }
  return out;
}

// 从 {"ok":true,"data":{...}} 中取出 data 的对象原文（含首尾花括号）。
// 用平衡括号 + 跳过字符串，不做完整 JSON 解析。
bool ExtractDataObject(const std::string& json, std::string& out) {
  size_t pos = json.find("\"data\"");
  if (pos == std::string::npos) {
    return false;
  }
  pos = json.find(':', pos);
  if (pos == std::string::npos) {
    return false;
  }
  ++pos;
  while (pos < json.size() && (json[pos] == ' ' || json[pos] == '\t' ||
                               json[pos] == '\r' || json[pos] == '\n')) {
    ++pos;
  }
  if (pos >= json.size() || json[pos] != '{') {
    return false;
  }
  int depth = 0;
  bool in_string = false;
  const size_t start = pos;
  for (size_t i = pos; i < json.size(); ++i) {
    const char c = json[i];
    if (in_string) {
      if (c == '\\') {
        ++i;
        continue;
      }
      if (c == '"') {
        in_string = false;
      }
      continue;
    }
    if (c == '"') {
      in_string = true;
      continue;
    }
    if (c == '{') {
      ++depth;
    } else if (c == '}') {
      --depth;
      if (depth == 0) {
        out = json.substr(start, i - start + 1);
        return true;
      }
    }
  }
  return false;
}

// 取版本 json：优先本地缓存，否则向服务端请求并落盘
bool LoadVersionJson(const std::string& version_id, std::string& out,
                     std::string& error) {
  const std::string dir = xyl::JoinPath(
      xyl::JoinPath(xyl::GameRoot(), "versions"), version_id);
  const std::string cache = xyl::JoinPath(dir, version_id + ".json");

  std::vector<char> raw;
  if (xyl::ReadFileBytes(cache, raw) && raw.size() > 100) {
    out.assign(raw.begin(), raw.end());
    return true;
  }

  std::string body;
  std::string net_error;
  const std::string url = ServerBase() + "/api/v1/meta/version/" + version_id;
  if (!xyl::FetchToString(url, 30000, body, net_error)) {
    error = "从服务端获取版本信息失败: " + net_error;
    return false;
  }

  std::string data;
  if (!ExtractDataObject(body, data) || data.size() < 100) {
    error = "服务端返回的版本信息缺少 data";
    return false;
  }
  out = data;

  // 落盘缓存，便于离线复用
  XY::OS::EnsureDir(dir);
  const std::wstring wcache = xyl::Utf8ToWide(cache);
  HANDLE file = CreateFileW(wcache.c_str(), GENERIC_WRITE, 0, nullptr,
                            CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
  if (file != INVALID_HANDLE_VALUE) {
    DWORD written = 0;
    WriteFile(file, out.data(), static_cast<DWORD>(out.size()), &written,
              nullptr);
    CloseHandle(file);
  }
  return true;
}

std::string ResolveJavaExe() {
  const std::string exe_dir = xyl::ExeDir();
  const std::string candidates[] = {
      xyl::JoinPath(xyl::JoinPath(xyl::JoinPath(exe_dir, "runtime"), "jdk-17"),
                    "bin/java.exe"),
      xyl::JoinPath(
          xyl::JoinPath(xyl::JoinPath(xyl::JoinPath(xyl::JoinPath(exe_dir,
                                                                 "testdata"),
                                                    "jdk17"),
                                      "jdk-17.0.21.1-full"),
                        "bin"),
          "java.exe"),
  };
  for (const auto& path : candidates) {
    if (XY::OS::FileExists(path)) {
      return path;
    }
  }
  return std::string();
}

void RunLaunchWorker(std::string version_id, std::string username,
                     std::string uuid, std::string access_token) {
  xyl::LogSink sink = [](const std::string& line) {
    xycef_push_log(line.c_str());
  };

  sink("开始准备版本 " + version_id);

  std::string version_json;
  std::string error;
  if (!LoadVersionJson(version_id, version_json, error)) {
    sink("[x] " + error);
    xycef_push_log("__XYL_LAUNCH_FAILED__");
    return;
  }

  xyl::McVersion ver;
  if (!xyl::ParseVersionJson(version_json, ver, error)) {
    sink("[x] 版本解析失败: " + error);
    xycef_push_log("__XYL_LAUNCH_FAILED__");
    return;
  }

  xyl::LaunchOptions opt;
  opt.version_id = ver.id;
  opt.username = username;
  opt.uuid = uuid;
  opt.access_token = access_token;
  opt.java_exe = ResolveJavaExe();
  opt.game_dir = xyl::JoinPath(xyl::JoinPath(xyl::GameRoot(), "instances"), ver.id);
  std::string base = ServerBase();
  if (base.empty() || base.back() != '/') {
    base += '/';
  }
  // 不再自拼 "/api/yggdrasil/" 后缀：服务端已在 HTML 页面上返回 ALI
  // （X-Authlib-Injector-API-Location），injector 会自己发现真正的 API 地址。
  // 这样用户填 "http://host:port/" 或 "http://host:port/api/yggdrasil/" 都能用。
  opt.auth_server_url = base;
  sink("认证服务器: " + opt.auth_server_url);

  if (opt.java_exe.empty()) {
    sink("[x] 找不到 Java 运行时");
    xycef_push_log("__XYL_LAUNCH_FAILED__");
    return;
  }
  sink("Java: " + opt.java_exe);

  if (!xyl::EnsureGameFiles(opt, ver, sink, error)) {
    sink("[x] 依赖准备失败: " + error);
    xycef_push_log("__XYL_LAUNCH_FAILED__");
    return;
  }

  if (!xyl::LaunchGame(opt, ver, sink, error)) {
    sink("[x] 启动失败: " + error);
    xycef_push_log("__XYL_LAUNCH_FAILED__");
    return;
  }
  sink("[ok] 游戏进程已启动");
  xycef_push_log("__XYL_LAUNCH_OK__");
}

}  // namespace

extern "C" int xyl_launch_command(const char* path, const char* body,
                                  void* user, XyCefRespondFn respond,
                                  void* respond_ctx) {
  (void)user;
  if (path == nullptr || respond == nullptr) {
    return 0;
  }
  const std::string p(path);

  // ---- 服务端地址配置（设置页用）----
  if (p == "/xyl/config/get") {
    const std::string base = XY::OS::ServerBase();
    const std::string json =
        "{\"ok\":true,\"data\":{\"serverBase\":\"" + base + "\"}}";
    respond(respond_ctx, 1, json.c_str());
    return 1;
  }
  if (p == "/xyl/config/set") {
    const std::string req = (body != nullptr) ? body : "";
    const std::string base = ExtractStringField(req, "serverBase");
    if (base.empty()) {
      respond(respond_ctx, 0, "缺少 serverBase 字段");
      return 1;
    }
    if (!XY::OS::SetServerBase(base)) {
      respond(respond_ctx, 0, "保存失败：仅支持 http:// 或 https:// 地址");
      return 1;
    }
    const std::string saved = XY::OS::ServerBase();
    const std::string json =
        "{\"ok\":true,\"data\":{\"serverBase\":\"" + saved + "\"}}";
    respond(respond_ctx, 1, json.c_str());
    return 1;
  }

  if (p != "/xyl/launch") {
    return 0;  // 不是本处理器负责的命令
  }

  const std::string req = (body != nullptr) ? body : "";
  std::string version = ExtractStringField(req, "version");
  std::string username = ExtractStringField(req, "username");
  std::string uuid = ExtractStringField(req, "uuid");
  std::string token = ExtractStringField(req, "accessToken");
  if (version.empty()) {
    version = "1.20.1";
  }
  if (username.empty()) {
    username = "Player";
  }
  if (uuid.empty()) {
    uuid = "00000000-0000-3000-8000-000000000000";
  }
  if (token.empty()) {
    token = "0";
  }

  // 先回响应（页面不 await），再起后台线程做繁重工作
  const std::string response =
      "{\"ok\":true,\"data\":{\"accepted\":true,\"version\":\"" + version +
      "\"}}";
  respond(respond_ctx, 1, response.c_str());

  std::thread worker(RunLaunchWorker, version, username, uuid, token);
  worker.detach();
  return 1;
}
