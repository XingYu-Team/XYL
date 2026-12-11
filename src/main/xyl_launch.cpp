#include "xyl_launch.h"

#include <cstdio>
#include <vector>

#include "../core/xy_core.h"
#include "xyl_common.h"
#include "xyl_hash.h"
#include "xyl_net.h"

namespace xyl {
namespace {

const int kDownloadTimeoutMs = 600000;  // 单文件 10 分钟

// 递归创建目录；已存在视为成功。
bool EnsureDir(const std::string& path) {
  if (path.empty()) {
    return false;
  }
  const std::wstring wpath = Utf8ToWide(path);
  const DWORD attr = GetFileAttributesW(wpath.c_str());
  if (attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_DIRECTORY)) {
    return true;
  }
  const size_t pos = path.find_last_of("/\\");
  if (pos != std::string::npos && pos > 1) {
    EnsureDir(path.substr(0, pos));
  }
  if (CreateDirectoryW(wpath.c_str(), nullptr)) {
    return true;
  }
  return GetLastError() == ERROR_ALREADY_EXISTS;
}

std::string ParentDir(const std::string& path) {
  const size_t pos = path.find_last_of("/\\");
  if (pos == std::string::npos) {
    return std::string();
  }
  return path.substr(0, pos);
}

bool FileExists(const std::string& path) {
  const std::wstring wpath = Utf8ToWide(path);
  const DWORD attr = GetFileAttributesW(wpath.c_str());
  return attr != INVALID_FILE_ATTRIBUTES && !(attr & FILE_ATTRIBUTE_DIRECTORY);
}

// 删除字符串里所有残留的 ${xxx}，避免把未替换的占位符当参数传给 java。
std::string StripResidualPlaceholders(const std::string& s) {
  std::string out;
  out.reserve(s.size());
  size_t i = 0;
  while (i < s.size()) {
    if (s[i] == '$' && i + 1 < s.size() && s[i + 1] == '{') {
      const size_t close = s.find('}', i + 2);
      if (close != std::string::npos) {
        i = close + 1;
        continue;
      }
    }
    out.push_back(s[i]);
    ++i;
  }
  return out;
}

// 命令行参数引用：含空格或为空时用双引号包起来。
std::string QuoteArg(const std::string& arg) {
  if (arg.empty()) {
    return "\"\"";
  }
  if (arg.find(' ') == std::string::npos && arg.find('\t') == std::string::npos) {
    return arg;
  }
  std::string out = "\"";
  for (char c : arg) {
    if (c == '"') {
      out += "\\\"";
    } else {
      out += c;
    }
  }
  out += "\"";
  return out;
}

// 子进程输出读取线程的上下文。
struct PipeReader {
  HANDLE pipe = nullptr;
  LogSink log;
};

DWORD WINAPI PipeReaderThread(LPVOID param) {
  PipeReader* reader = static_cast<PipeReader*>(param);
  std::string pending;
  std::vector<char> buffer(4096);
  for (;;) {
    DWORD read = 0;
    if (!ReadFile(reader->pipe, buffer.data(),
                  static_cast<DWORD>(buffer.size()), &read, nullptr) ||
        read == 0) {
      break;
    }
    pending.append(buffer.data(), read);
    size_t pos = 0;
    while ((pos = pending.find('\n')) != std::string::npos) {
      std::string line = pending.substr(0, pos);
      pending.erase(0, pos + 1);
      while (!line.empty() && (line.back() == '\r' || line.back() == ' ')) {
        line.pop_back();
      }
      if (!line.empty()) {
        reader->log(line);
      }
    }
  }
  while (!pending.empty() && (pending.back() == '\r' || pending.back() == '\n')) {
    pending.pop_back();
  }
  if (!pending.empty()) {
    reader->log(pending);
  }

  CloseHandle(reader->pipe);
  delete reader;
  return 0;
}

}  // namespace

// 下载 asset index 里登记的全部 objects。
// 目录规则：objects/<hash 前两位>/<hash>；下载源为 resources.download.minecraft.net。
// 这些对象包含字体、贴图、音效等，缺失会导致游戏在渲染阶段直接抛 NoSuchFileException。
bool EnsureAssetObjects(const std::string& index_file,
                        const std::string& objects_root,
                        const LogSink& log,
                        std::string& error) {
  error.clear();
  std::vector<char> raw;
  if (!ReadFileBytes(index_file, raw)) {
    error = "读取 asset index 失败: " + index_file;
    return false;
  }

  char parse_err[256] = {};
  const std::string text(raw.begin(), raw.end());
  void* root = xyjson_parse(text.c_str(), parse_err, sizeof(parse_err));
  if (root == nullptr) {
    error = std::string("asset index 解析失败: ") + parse_err;
    return false;
  }
  void* objects = xyjson_find(root, "objects");
  if (objects == nullptr) {
    error = "asset index 缺少 objects";
    xyjson_free(root);
    return false;
  }

  const int total = xyjson_size(objects);
  log("asset objects 共 " + std::to_string(total) + " 个");

  size_t reused = 0;
  size_t downloaded = 0;
  size_t failed = 0;
  int index = 0;
  EnsureDir(objects_root);
  // 注意：objects 是借用指针，必须等循环结束后才 xyjson_free(root)
  for (int i = 0; i < total; ++i) {
    ++index;
    std::vector<char> keybuf(1024, '\0');
    size_t key_len = 0;
    if (!xyjson_key_at(objects, i, keybuf.data(), keybuf.size(), &key_len)) {
      continue;
    }
    void* obj = xyjson_find(objects, keybuf.data());
    if (obj == nullptr) {
      continue;
    }
    std::vector<char> hashbuf(256, '\0');
    size_t hash_len = 0;
    if (!xyjson_get_string(obj, "hash", hashbuf.data(), hashbuf.size(),
                           &hash_len)) {
      continue;
    }
    const std::string hash(hashbuf.data(), hash_len);
    if (hash.size() < 2) {
      continue;
    }
    const std::string prefix = hash.substr(0, 2);
    const std::string dest = JoinPath(JoinPath(objects_root, prefix), hash);
    if (FileExists(dest)) {
      ++reused;
      continue;
    }
    EnsureDir(JoinPath(objects_root, prefix));
    const std::string url =
        "https://resources.download.minecraft.net/" + prefix + "/" + hash;
    const DownloadResult r =
        DownloadToFile(url, dest, kDownloadTimeoutMs, nullptr);
    if (!r.ok) {
      ++failed;
      log("资源下载失败 " + hash + ": " + r.error);
      if (failed > 30) {
        error = "资源下载失败过多，中止";
        xyjson_free(root);
        return false;
      }
      continue;
    }
    ++downloaded;
    if ((index % 200) == 0) {
      log("assets 进度 " + std::to_string(index) + "/" + std::to_string(total));
    }
  }

  xyjson_free(root);
  log("assets 就绪：复用 " + std::to_string(reused) + "，新下载 " +
      std::to_string(downloaded) + "，失败 " + std::to_string(failed));
  return true;
}

// 游戏数据根目录：<exe目录>/.minecraft
// （与主流启动器一致，便于直接复用已有存档/资源）
std::string GameRoot() { return JoinPath(ExeDir(), ".minecraft"); }

bool EnsureGameFiles(const LaunchOptions& opt,
                     const McVersion& ver,
                     const LogSink& log,
                     std::string& error) {
  error.clear();
  const std::string root = GameRoot();
  const std::string library_root = JoinPath(root, "libraries");
  const std::string version_dir = JoinPath(JoinPath(root, "versions"), ver.id);
  const std::string assets_dir = JoinPath(root, "assets");
  const std::string index_dir = JoinPath(assets_dir, "indexes");

  if (!EnsureDir(library_root) || !EnsureDir(version_dir) ||
      !EnsureDir(index_dir)) {
    error = "无法创建 MC 数据目录: " + root;
    return false;
  }

  // ---- client.jar ----
  const std::string client_jar = JoinPath(version_dir, "client.jar");
  const std::string existing_sha1 =
      FileExists(client_jar) ? Sha1FileHex(client_jar) : std::string();
  if (existing_sha1 != ver.client_sha1) {
    log("下载 client.jar (" + std::to_string(ver.client_size / (1024 * 1024)) +
        " MB)…");
    const DownloadResult r =
        DownloadToFile(ver.client_url, client_jar, kDownloadTimeoutMs, nullptr);
    if (!r.ok) {
      error = "下载 client.jar 失败: " + r.error;
      return false;
    }
    if (Sha1FileHex(client_jar) != ver.client_sha1) {
      error = "client.jar sha1 校验失败";
      return false;
    }
    log("client.jar 完成");
  } else {
    log("client.jar 已存在且校验通过");
  }

  // ---- libraries ----
  int reused = 0;
  int downloaded = 0;
  for (const auto& lib : ver.libraries) {
    const std::string path = JoinPath(library_root, lib.path);
    if (FileExists(path) && Sha1FileHex(path) == lib.sha1) {
      ++reused;
      continue;
    }
    EnsureDir(ParentDir(path));
    const DownloadResult r =
        DownloadToFile(lib.url, path, kDownloadTimeoutMs, nullptr);
    if (!r.ok) {
      error = "下载库失败 " + lib.name + ": " + r.error;
      return false;
    }
    ++downloaded;
    if ((downloaded % 10) == 0) {
      log("已下载 " + std::to_string(downloaded) + " 个库…");
    }
  }
  log("libraries 就绪：复用 " + std::to_string(reused) + " 个，新下载 " +
      std::to_string(downloaded) + " 个");

  // ---- asset index ----
  const std::string index_file =
      JoinPath(index_dir, ver.assets_id + ".json");
  if (!FileExists(index_file) && !ver.asset_index_url.empty()) {
    const DownloadResult r = DownloadToFile(ver.asset_index_url, index_file,
                                            kDownloadTimeoutMs, nullptr);
    if (!r.ok) {
      error = "下载 asset index 失败: " + r.error;
      return false;
    }
    log("asset index 完成");
  }

  // ---- assets objects ----
  // 字体、贴图、音效都在这里；缺失会让游戏在渲染阶段抛 NoSuchFileException。
  const std::string objects_root = JoinPath(assets_dir, "objects");
  if (!EnsureAssetObjects(index_file, objects_root, log, error)) {
    return false;
  }

  // ---- natives 目录（1.19+ 由 LWJGL 运行时自动解压，这里只需目录存在）----
  const std::string natives = JoinPath(version_dir, "natives");
  if (!EnsureDir(natives)) {
    error = "无法创建 natives 目录";
    return false;
  }

  (void)opt;
  return true;
}

std::string BuildArguments(const LaunchOptions& opt, const McVersion& ver) {
  const std::string root = GameRoot();
  const std::string library_root = JoinPath(root, "libraries");
  const std::string version_dir = JoinPath(JoinPath(root, "versions"), ver.id);
  const std::string assets_dir = JoinPath(root, "assets");
  const std::string natives_dir = JoinPath(version_dir, "natives");

  // classpath：client.jar 在最前，随后是所有库
  std::string classpath = JoinPath(version_dir, "client.jar");
  for (const auto& lib : ver.libraries) {
    classpath += ";";
    classpath += JoinPath(library_root, lib.path);
  }

  std::vector<std::pair<std::string, std::string>> vars;
  vars.emplace_back("auth_player_name", opt.username);
  vars.emplace_back("version_name", ver.id);
  vars.emplace_back("game_directory", opt.game_dir);
  vars.emplace_back("assets_root", assets_dir);
  vars.emplace_back("assets_index_name", ver.assets_id);
  vars.emplace_back("auth_uuid", opt.uuid);
  vars.emplace_back("auth_access_token", opt.access_token);
  vars.emplace_back("auth_session", opt.access_token);
  // 离线模式下这两个值无实际意义，但占位符不能留空：空值会让
  // --clientId / --xuid 变成"有标志无参数"，导致 java 解析后续参数错位。
  vars.emplace_back("clientid", "0");
  vars.emplace_back("auth_xuid", "0");
  vars.emplace_back("user_type", "legacy");
  vars.emplace_back("version_type", "release");
  vars.emplace_back("natives_directory", natives_dir);
  vars.emplace_back("launcher_name", "XYL");
  vars.emplace_back("launcher_version", "0.1.0");
  vars.emplace_back("classpath", classpath);
  vars.emplace_back("resolution_width",
                    opt.width > 0 ? std::to_string(opt.width) : "");
  vars.emplace_back("resolution_height",
                    opt.height > 0 ? std::to_string(opt.height) : "");

  std::string args;

  // authlib-injector 必须作为 jvm 参数注入，且要排在 -cp / 主类之前。
  // 它会在 premain 阶段改写 authlib 的字节码，把认证地址指向我们的服务端。
  if (!opt.auth_server_url.empty()) {
    const std::string agent_jar = JoinPath(ExeDir(), "authlib-injector.jar");
    if (FileExists(agent_jar)) {
      args += QuoteArg("-javaagent:" + agent_jar + "=" + opt.auth_server_url);
      args += " ";
    }
  }

  auto append = [&args](const std::string& raw) {
    const std::string clean = StripResidualPlaceholders(raw);
    if (clean.empty()) {
      return;
    }
    if (!args.empty()) {
      args += " ";
    }
    args += QuoteArg(clean);
  };

  for (const auto& tpl : ver.jvm_template) {
    append(SubstitutePlaceholders(tpl, vars));
  }
  args += " ";
  args += ver.main_class;
  for (const auto& tpl : ver.game_template) {
    append(SubstitutePlaceholders(tpl, vars));
  }
  return args;
}

bool LaunchGame(const LaunchOptions& opt,
                const McVersion& ver,
                const LogSink& log,
                std::string& error) {
  error.clear();
  if (opt.java_exe.empty() || !FileExists(opt.java_exe)) {
    error = "找不到 java 可执行文件: " + opt.java_exe;
    return false;
  }
  if (!EnsureDir(opt.game_dir)) {
    error = "无法创建实例目录: " + opt.game_dir;
    return false;
  }

  SECURITY_ATTRIBUTES sa = {};
  sa.nLength = sizeof(sa);
  sa.bInheritHandle = TRUE;
  HANDLE read_pipe = nullptr;
  HANDLE write_pipe = nullptr;
  if (!CreatePipe(&read_pipe, &write_pipe, &sa, 0)) {
    error = "CreatePipe 失败";
    return false;
  }
  SetHandleInformation(read_pipe, HANDLE_FLAG_INHERIT, 0);

  STARTUPINFOW si = {};
  si.cb = sizeof(si);
  si.dwFlags = STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW;
  si.wShowWindow = SW_HIDE;
  si.hStdOutput = write_pipe;
  si.hStdError = write_pipe;
  si.hStdInput = nullptr;

  const std::string args = BuildArguments(opt, ver);
  const std::wstring cmdline =
      Utf8ToWide("\"" + opt.java_exe + "\" " + args);
  std::vector<wchar_t> mutable_cmd(cmdline.begin(), cmdline.end());
  mutable_cmd.push_back(L'\0');
  const std::wstring wjava = Utf8ToWide(opt.java_exe);
  const std::wstring wdir = Utf8ToWide(opt.game_dir);

  PROCESS_INFORMATION pi = {};
  const BOOL ok = CreateProcessW(
      wjava.c_str(), mutable_cmd.data(), nullptr, nullptr, TRUE,
      CREATE_NO_WINDOW, nullptr, wdir.c_str(), &si, &pi);

  CloseHandle(write_pipe);

  if (!ok) {
    const DWORD code = GetLastError();
    CloseHandle(read_pipe);
    error = "CreateProcess 失败，错误码 " +
            std::to_string(static_cast<long>(code));
    return false;
  }

  CloseHandle(pi.hThread);

  PipeReader* reader = new PipeReader();
  reader->pipe = read_pipe;
  reader->log = log;  // 拷贝一份，避免调用方栈帧销毁后悬空
  HANDLE thread = CreateThread(nullptr, 0, PipeReaderThread, reader, 0, nullptr);
  if (thread != nullptr) {
    CloseHandle(thread);
  } else {
    CloseHandle(read_pipe);
    delete reader;
  }

  CloseHandle(pi.hProcess);
  return true;
}

}  // namespace xyl
