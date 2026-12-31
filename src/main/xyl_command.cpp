// XYL 客户端 · 启动器业务命令（/xyl/launch）
//
// 本模块属于业务层，**不接触任何 CEF 类型**：
//   - 日志推送用 xycef_push_log
//   - 命令响应用 XingYu.CEF.API 提供的 respond 回调
//   - 服务端信封 {ok,data} 的 data 段用字符串平衡括号提取，不引入 JSON 库
// 这样 XingYu.Main 不需要链接 CEF。
#include "xyl_command.h"

#include <windows.h>
#include <winver.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <exception>
#include <map>
#include <mutex>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#include "../core/xy_core.h"
#include "../logger/xy_logger.h"
#include "xyl_common.h"
#include "xyl_launch.h"
#include "xyl_mc.h"
#include "xyl_net.h"
#include "xyl_plugin_command.h"
#include "xyl_servers.h"

namespace {

const char kServerBaseDefault[] = "http://127.0.0.1:7010";

// 统一走 API.OS：环境变量 XYL_SERVER > XYLData/Config/server.txt > 默认
std::string ServerBase() { return XY::OS::ServerBase(); }

// 服务端地址规范化（与 API.OS 的 NormalizeServerBase 同规则）：去首尾空白、去末尾 '/'，
// 剥离 "/api/yggdrasil"（可带尾斜杠）后缀 —— 用于比较 "地址是否变化"。
std::string NormalizeServerBase(const std::string& raw) {
  std::string s = raw;
  size_t begin = 0;
  while (begin < s.size() && (s[begin] == ' ' || s[begin] == '\t' ||
                              s[begin] == '\r' || s[begin] == '\n')) {
    ++begin;
  }
  size_t end = s.size();
  while (end > begin && (s[end - 1] == ' ' || s[end - 1] == '\t' ||
                         s[end - 1] == '\r' || s[end - 1] == '\n')) {
    --end;
  }
  s = s.substr(begin, end - begin);
  while (!s.empty() && s.back() == '/') {
    s.pop_back();
  }
  static const char kYggSuffix[] = "/api/yggdrasil";
  const size_t suffix_len = sizeof(kYggSuffix) - 1;
  for (;;) {
    if (s.size() < suffix_len) {
      break;
    }
    std::string tail = s.substr(s.size() - suffix_len);
    for (size_t i = 0; i < tail.size(); ++i) {
      if (tail[i] >= 'A' && tail[i] <= 'Z') {
        tail[i] = static_cast<char>(tail[i] - 'A' + 'a');
      }
    }
    if (tail != kYggSuffix) {
      break;
    }
    s.erase(s.size() - suffix_len);
    while (!s.empty() && s.back() == '/') {
      s.pop_back();
    }
  }
  return s;
}

// 比较键：与 ui/app.js 的 normalizeServerBaseForCompare 对齐（trim、去尾 '/'、
// 去 /api/yggdrasil 后缀、整体小写）。仅用于判断切服，不用于保存。
std::string ServerBaseCompareKey(const std::string& raw) {
  std::string s = NormalizeServerBase(raw);
  for (size_t i = 0; i < s.size(); ++i) {
    if (s[i] >= 'A' && s[i] <= 'Z') {
      s[i] = static_cast<char>(s[i] - 'A' + 'a');
    }
  }
  return s;
}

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

// ---------------------------- Java 运行时探测 ----------------------------
//
// 探测顺序的设计理由：越"贴近本程序、越可预期"的来源越靠前。
//   1. JAVA_HOME —— 用户/安装器显式指定，语义最明确；
//   2. <exe>\runtime|jre|jdk —— 整合包自带的便携运行时，随包分发、版本可控；
//   3. <exe>\testdata\jdk17 —— 仅保留给端到端自测脚本的旧路径（兼容用）；
//   4. %ProgramFiles%\<发行商> —— 系统级安装的 JDK，版本可能不受控但通常可用；
//   5. 注册表 —— 本次未实现（见下方说明）；
//   6. PATH —— 最不确定的兜底，放最后。
//
// 全部只用 Win32（GetEnvironmentVariableW / FindFirstFileW / GetFileAttributesW），
// 不产生异常，可在 CEF 回调线程里安全调用；UTF-8 与宽字符互转复用 xyl_common.h
// 已有的包装，不重复造轮子。

// 单条候选：绝对路径 + 来源标签（来源要能直接进 JSON 给页面展示）
struct JavaCandidate {
    std::string path;
    std::string source;
    bool exists = false;
};

// 候选条数上限：页面只展示这么多，避免把 PATH 里几十个目录全铺出来
const std::size_t kJavaCandidateLimit = 20;

// JSON 字符串转义。Windows 路径不会含双引号，但反斜杠**必须**转成 \\：
// 否则页面 JSON.parse 会把 "\r" "\n" "\t" 之类的两字符序列当成控制字符，
// 整个响应直接解析失败（这是本命令最关键的安全点）。
std::string JsonEscape(const std::string& in) {
    std::string out;
    out.reserve(in.size() + 8);
    for (char c : in) {
        if (c == '\\') {
            out += "\\\\";
        } else if (c == '"') {
            out += "\\\"";
        } else if (static_cast<unsigned char>(c) < 0x20) {
            out.push_back(' ');  // 控制字符兜底，宁可丢字符也不要产生非法 JSON
        } else {
            out.push_back(c);  // 其余字节（含 UTF-8 中文）原样透传
        }
    }
    return out;
}

// 读环境变量（宽字符读、UTF-8 出）。变量不存在或为空时返回空串。
std::string ReadEnv(const wchar_t* name) {
    const DWORD need = GetEnvironmentVariableW(name, nullptr, 0);
    if (need == 0) {
        return std::string();
    }
    std::vector<wchar_t> buf(static_cast<std::size_t>(need), L'\0');
    const DWORD len = GetEnvironmentVariableW(name, buf.data(), need);
    if (len == 0 || len >= need) {
        return std::string();
    }
    return xyl::WideToUtf8(std::wstring(buf.data(), len));
}

// 目录是否存在（UTF-8 进）。路径含中文/空格都由 UTF-8->宽字符转换处理。
bool DirExists(const std::string& path) {
    if (path.empty()) {
        return false;
    }
    const std::wstring w = xyl::Utf8ToWide(path);
    if (w.empty()) {
        return false;
    }
    const DWORD attr = GetFileAttributesW(w.c_str());
    return attr != INVALID_FILE_ATTRIBUTES &&
           (attr & FILE_ATTRIBUTE_DIRECTORY) != 0;
}

// 抠出名字里的数字段："jdk-17.0.21.1" -> {17,0,21,1}，"jre1.8.0_301" -> {1,8,0,301}。
// 为什么要抠数字：纯字符串比较会把 "jdk-8u392" 排到 "jdk-17.0.21.1" 前面，正好与新到旧相反。
std::vector<long long> VersionNumbers(const std::string& name) {
    std::vector<long long> nums;
    long long cur = -1;
    for (char ch : name) {
        if (ch >= '0' && ch <= '9') {
            if (cur < 0) {
                cur = 0;
            }
            // 防御：异常长的数字段封顶，避免溢出后排序结果错乱
            if (cur < 1000000000LL) {
                cur = cur * 10 + (ch - '0');
            }
        } else if (cur >= 0) {
            nums.push_back(cur);
            cur = -1;
        }
    }
    if (cur >= 0) {
        nums.push_back(cur);
    }
    return nums;
}

// 新到旧比较：数字段逐个降序；邻居相同则段数多者更新（17.0.21.1 > 17.0.21）；
// 完全相同则按名字倒序，保证 std::sort 的比较严格弱序、结果稳定。
bool VersionNewer(const std::string& a, const std::string& b) {
    const std::vector<long long> na = VersionNumbers(a);
    const std::vector<long long> nb = VersionNumbers(b);
    const std::size_t n = na.size() < nb.size() ? na.size() : nb.size();
    for (std::size_t i = 0; i < n; ++i) {
        if (na[i] != nb[i]) {
            return na[i] > nb[i];
        }
    }
    if (na.size() != nb.size()) {
        return na.size() > nb.size();
    }
    return a > b;
}

// 列出目录下的一级子目录名（UTF-8），按版本从新到旧。读不到就返回空。
std::vector<std::string> ListSubDirs(const std::string& dir) {
    std::vector<std::string> names;
    const std::wstring wdir = xyl::Utf8ToWide(dir);
    if (wdir.empty()) {
        return names;
    }
    std::wstring pattern = wdir;
    if (!pattern.empty() && pattern.back() != L'\\' && pattern.back() != L'/') {
        pattern.push_back(L'\\');
    }
    pattern += L'*';

    WIN32_FIND_DATAW fd = {};
    HANDLE h = FindFirstFileW(pattern.c_str(), &fd);
    if (h == INVALID_HANDLE_VALUE) {
        return names;
    }
    do {
        if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0) {
            continue;
        }
        // 跳过 "." 与 ".."
        if (fd.cFileName[0] == L'.' &&
            (fd.cFileName[1] == L'\0' ||
             (fd.cFileName[1] == L'.' && fd.cFileName[2] == L'\0'))) {
            continue;
        }
        const std::string name = xyl::WideToUtf8(fd.cFileName);
        if (!name.empty()) {
            names.push_back(name);
        }
    } while (FindNextFileW(h, &fd));
    FindClose(h);

    std::sort(names.begin(), names.end(), VersionNewer);
    return names;
}

// 去掉目录末尾的分隔符："C:\Java\" -> "C:\Java"。
// 否则拼接后会得到 "C:\Java\\bin\javaw.exe"，Windows 虽能接受，但展示与日志很脏。
std::string TrimTrailingSep(const std::string& dir) {
    std::string out = dir;
    while (!out.empty() && (out.back() == '\\' || out.back() == '/')) {
        out.pop_back();
    }
    return out;
}

// 追加 <home>\bin\javaw.exe 与 <home>\bin\java.exe 两条候选。
// 为什么先 javaw：MC 是 GUI 程序，javaw 不会在桌面上留一个黑框控制台；
// 个别精简 JRE 不带 javaw，再退 java.exe（也是本文件历史上的用法）。
void AddHomeCandidates(std::vector<JavaCandidate>& out, const std::string& home,
                       const char* source) {
    const std::string root = TrimTrailingSep(home);
    if (root.empty()) {
        return;
    }
    const std::string bin = xyl::JoinPath(root, "bin");
    const char* exes[2] = {"javaw.exe", "java.exe"};
    for (const char* exe : exes) {
        if (out.size() >= kJavaCandidateLimit) {
            return;
        }
        JavaCandidate c;
        c.path = xyl::JoinPath(bin, exe);
        c.source = source;
        out.push_back(c);
    }
}

// 展开一个"容器目录"：优先认它本身就是 JavaHome（root\bin 存在），
// 否则把它的每个一级子目录当成 JavaHome（root\jdk-17.0.21.1\bin ...），
// 子目录按版本从新到旧，因此新版本会先被尝试。
void AddVersionedRoot(std::vector<JavaCandidate>& out, const std::string& root,
                      const char* source) {
    if (!DirExists(root)) {
        return;
    }
    if (DirExists(xyl::JoinPath(root, "bin"))) {
        AddHomeCandidates(out, root, source);
    }
    for (const std::string& sub : ListSubDirs(root)) {
        if (out.size() >= kJavaCandidateLimit) {
            return;
        }
        const std::string home = xyl::JoinPath(root, sub);
        if (!DirExists(xyl::JoinPath(home, "bin"))) {
            continue;
        }
        AddHomeCandidates(out, home, source);
    }
}

// 按优先级生成完整候选链并填好 exists。
std::vector<JavaCandidate> ProbeJavaCandidates() {
    std::vector<JavaCandidate> out;
    const std::string exe_dir = xyl::ExeDir();

    // 1) JAVA_HOME：用户/安装器显式指定，最可信
    AddHomeCandidates(out, ReadEnv(L"JAVA_HOME"), "JAVA_HOME");

    // 2) 本程序自带的便携运行时：<exe>\runtime\jdk-17.0.21.1\bin\javaw.exe
    //    runtime 放整合包自带的多版本；jre / jdk 兼容老的目录布局
    const char* local_roots[3] = {"runtime", "jre", "jdk"};
    for (const char* root : local_roots) {
        AddVersionedRoot(out, xyl::JoinPath(exe_dir, root), root);
    }

    // 3) 旧自测路径（兼容保留：端到端脚本仍从这里取 JDK）
    AddHomeCandidates(
        out,
        xyl::JoinPath(xyl::JoinPath(xyl::JoinPath(exe_dir, "testdata"), "jdk17"),
                      "jdk-17.0.21.1-full"),
        "testdata");

    // 4) 系统级安装：%ProgramFiles% 下各发行商的版本目录
    const std::string program_files = ReadEnv(L"ProgramFiles");
    if (!program_files.empty()) {
        const char* vendors[5] = {"Java", "Eclipse Adoptium", "BellSoft",
                                  "Amazon Corretto", "Zulu"};
        for (const char* vendor : vendors) {
            AddVersionedRoot(out, xyl::JoinPath(program_files, vendor), vendor);
            if (out.size() >= kJavaCandidateLimit) {
                break;
            }
        }
    }

    // 5) 注册表 HKLM\SOFTWARE\JavaSoft\Java Runtime Environment / Java Development Kit
    //    本次**跳过**：XingYu.Main 的 CMake 里没有链接 advapi32.lib（只有 API.OS 链了），
    //    而本任务禁止改 CMakeLists.txt，硬调 RegOpenKeyExW 会给本 DLL 留下未解析
    //    符号的链接风险；另外 32 位进程还需 KEY_WOW64_64KEY 才能看到 64 位 JDK，
    //    收益不高。需要的机器上靠 JAVA_HOME 或 ProgramFiles 扫描即可覆盖。

    // 6) 最后兜底：PATH 里逐个目录直找 javaw.exe / java.exe
    const std::string path_env = ReadEnv(L"PATH");
    std::size_t start = 0;
    while (!path_env.empty() && start < path_env.size() &&
           out.size() < kJavaCandidateLimit) {
        const std::size_t semi = path_env.find(';', start);
        const std::size_t end =
            (semi == std::string::npos) ? path_env.size() : semi;
        std::string dir = path_env.substr(start, end - start);
        // 去掉可能包裹的引号与首尾空白（有的安装器会写 "C:\Program Files\java\bin"）
        while (!dir.empty() &&
               (dir.front() == '"' || dir.front() == ' ' || dir.front() == '\t')) {
            dir.erase(0, 1);
        }
        while (!dir.empty() && (dir.back() == '"' || dir.back() == ' ' ||
                                dir.back() == '\t' || dir.back() == '\r')) {
            dir.pop_back();
        }
        if (!dir.empty()) {
            dir = TrimTrailingSep(dir);
        }
        if (!dir.empty() && DirExists(dir)) {
            const char* exes[2] = {"javaw.exe", "java.exe"};
            for (const char* exe : exes) {
                if (out.size() >= kJavaCandidateLimit) {
                    break;
                }
                JavaCandidate c;
                c.path = xyl::JoinPath(dir, exe);
                c.source = "PATH";
                out.push_back(c);
            }
        }
        if (semi == std::string::npos) {
            break;
        }
        start = semi + 1;
    }

    // 统一落一次存在性判定（只做一次，避免在遍历时反复查盘）
    for (JavaCandidate& c : out) {
        c.exists = XY::OS::FileExists(c.path);
    }

    // 各优先级来源贡献了几条候选：只写**一行** DEBUG，方便排查"为什么某一步没探测到"，
    // 但不按候选逐条刷日志（PATH 一项就可能几十条，刷屏会淹没真正的错误）。
    std::vector<std::pair<std::string, int>> stats;
    for (const JavaCandidate& c : out) {
        bool merged = false;
        for (auto& kv : stats) {
            if (kv.first == c.source) {
                ++kv.second;
                merged = true;
                break;
            }
        }
        if (!merged) {
            stats.push_back(std::make_pair(c.source, 1));
        }
    }
    std::string stats_line = "候选来源统计:";
    for (const auto& kv : stats) {
        stats_line += " " + kv.first + "=" + std::to_string(kv.second);
    }
    XY::Log::Write(XY::Log::kDebug, "java", stats_line.c_str(), false);

    return out;
}

// ---------------------------- Java 主版本预检 ----------------------------
//
// 背景：ver.java_major（来自 version json 的 javaVersion.majorVersion）一直只被
// 解析、从未被使用。JAVA_HOME 指向 Java 8 的机器上，候选链第 1 名立刻命中，而
// 1.20.1 需要 Java 17 → 游戏启动瞬间 UnsupportedClassVersionError，玩家只看到
// 一屏 Java 堆栈。这里在「选定 java 路径」这一步插入一次廉价预检：对候选链前
// 几个真实存在的可执行文件跑一次 `-version`，拿到主版本号后按 java_major 过滤。
//
// 三条硬性要求（缺一不可）：
//   1) 隐藏窗口 + 重定向输出：java 把版本信息打到 **stderr**，不是 stdout；
//   2) 3 秒超时，超时 TerminateProcess 并当作「未知版本」，绝不能让启动卡死；
//   3) 任何失败（超时 / 启动失败 / 输出解析不了）都**放行**该候选：宁可让它去
//      试一次，也不要因为探测不了就把游戏挡在门外。

// 最多探测几个候选：每多探一个最多多花 3 秒，3 个是本模块能接受的启动延迟上限。
const int kJavaPrecheckLimit = 3;
// 单次 `-version` 的超时（毫秒）。java 正常在 100~400ms 内输出并退出。
const DWORD kJavaProbeTimeoutMs = 3000;
// 单次探测最多收多少字节输出：版本串在最前面，收多了只会浪费内存。
const std::size_t kJavaProbeOutputLimit = 4096;

// 进程内缓存：可执行文件路径 -> 主版本号。0 表示「探测过但拿不到版本」，
// 同样要缓存，避免每次启动都为一个坏 JDK 白等 3 秒。
// 加锁原因：/xyl/launch 在后台线程跑，/xyl/java/candidates 在 CEF 回调线程跑。
std::map<std::string, int> g_java_major_cache;
std::mutex g_java_major_mutex;

// 只读缓存、绝不现探测。给 /xyl/java/candidates 用：那是可以反复点开的诊断
// 接口，真去跑 20 次 -version 会把页面卡住十几秒。
bool CachedJavaMajor(const std::string& path, int* out) {
    std::lock_guard<std::mutex> lock(g_java_major_mutex);
    const std::map<std::string, int>::const_iterator it =
        g_java_major_cache.find(path);
    if (it == g_java_major_cache.end()) {
        return false;
    }
    if (out != nullptr) {
        *out = it->second;
    }
    return true;
}

// 大小写不敏感的后缀判定（Windows 路径大小写随意）。
bool EndsWithIgnoreCase(const std::string& s, const std::string& suffix) {
    if (s.size() < suffix.size()) {
        return false;
    }
    const std::size_t offset = s.size() - suffix.size();
    for (std::size_t i = 0; i < suffix.size(); ++i) {
        char a = s[offset + i];
        char b = suffix[i];
        if (a >= 'A' && a <= 'Z') {
            a = static_cast<char>(a - 'A' + 'a');
        }
        if (b >= 'A' && b <= 'Z') {
            b = static_cast<char>(b - 'A' + 'a');
        }
        if (a != b) {
            return false;
        }
    }
    return true;
}

// 从 `-version` 的输出里抠出主版本号；拿不到返回 0。
// 能认这几种形态：
//   openjdk version "17.0.21" 2024-02-15
//   java version "1.8.0_392"
//   openjdk version "21" 2023-09-19
//   openjdk version "1.8.0_392-b08"
// 归一化规则：取版本串里第一段数字（遇到 '.' 或结尾为止）；
//   第一段是 1 时说明是老式 1.x 命名，改取第二段（1.8 -> 8，1.7 -> 7）；
//   否则第一段本身就是主版本（8 / 11 / 17 / 21 原样返回）。
int ParseJavaMajorFromVersionText(const std::string& text) {
    const std::string marker = "version \"";
    std::size_t pos = text.find(marker);
    if (pos == std::string::npos) {
        return 0;
    }
    pos += marker.size();
    const std::size_t end = text.find('"', pos);
    if (end == std::string::npos || end <= pos) {
        return 0;
    }
    const std::string ver = text.substr(pos, end - pos);

    // 第一段数字
    long long first = 0;
    std::size_t i = 0;
    while (i < ver.size() && ver[i] >= '0' && ver[i] <= '9') {
        if (first < 1000) {
            first = first * 10 + (ver[i] - '0');
        }
        ++i;
    }
    if (i == 0) {
        return 0;  // 不以数字开头：可能是 "-version" 之外的杂讯
    }
    if (first != 1) {
        return static_cast<int>(first);
    }

    // 1.x：取第二段
    if (i >= ver.size() || ver[i] != '.') {
        return 0;
    }
    ++i;
    long long second = 0;
    std::size_t digits = 0;
    while (i < ver.size() && ver[i] >= '0' && ver[i] <= '9') {
        if (second < 1000) {
            second = second * 10 + (ver[i] - '0');
        }
        ++i;
        ++digits;
    }
    if (digits == 0) {
        return 0;
    }
    return static_cast<int>(second);
}

// 真正跑一次 `<exe> -version`。返回主版本号，拿不到返回 0。
// out_probe_exe 回传实际被执行的那个可执行文件（可能换成同目录的 java.exe）。
// 管道与重定向的写法照抄 xyl_launch.cpp 的 LaunchGame（CreatePipe + STARTF_-
// USESTDHANDLES + CREATE_NO_WINDOW），只是这里改成非阻塞地边等边收。
int ProbeJavaMajorOnce(const std::string& exe_path, std::string* out_probe_exe) {
    if (exe_path.empty() || !XY::OS::FileExists(exe_path)) {
        return 0;
    }

    // javaw.exe 是「无控制台」启动器：即使重定向，它通常也不吐任何东西，
    // 版本探测会永远读不到输出。同目录一般有孪生的 java.exe，用它去问。
    std::string probe = exe_path;
    if (EndsWithIgnoreCase(probe, "javaw.exe")) {
        std::size_t sep = probe.find_last_of("\\/");
        const std::string dir =
            (sep == std::string::npos) ? std::string() : probe.substr(0, sep + 1);
        const std::string sibling = dir + "java.exe";
        if (XY::OS::FileExists(sibling)) {
            probe = sibling;
        }
    }
    if (out_probe_exe != nullptr) {
        *out_probe_exe = probe;
    }

    SECURITY_ATTRIBUTES sa = {};
    sa.nLength = sizeof(sa);
    sa.bInheritHandle = TRUE;
    HANDLE read_pipe = nullptr;
    HANDLE write_pipe = nullptr;
    if (!CreatePipe(&read_pipe, &write_pipe, &sa, 0)) {
        return 0;
    }
    // 读端只留给自己：不设这个标志，子进程会继承读端，我们永远等不到 EOF
    SetHandleInformation(read_pipe, HANDLE_FLAG_INHERIT, 0);

    // stdin 接 NUL（可继承的假句柄），避免把宿主的输入句柄递给子进程
    HANDLE nul_in = CreateFileW(L"NUL", GENERIC_READ,
                                FILE_SHARE_READ | FILE_SHARE_WRITE, &sa,
                                OPEN_EXISTING, 0, nullptr);

    STARTUPINFOW si = {};
    si.cb = sizeof(si);
    si.dwFlags = STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW;
    si.wShowWindow = SW_HIDE;
    si.hStdOutput = write_pipe;
    si.hStdError = write_pipe;  // 版本信息在这里
    if (nul_in != nullptr && nul_in != INVALID_HANDLE_VALUE) {
        si.hStdInput = nul_in;
    }

    const std::wstring wexe = xyl::Utf8ToWide(probe);
    const std::wstring cmdline = L"\"" + wexe + L"\" -version";
    std::vector<wchar_t> mutable_cmd(cmdline.begin(), cmdline.end());
    mutable_cmd.push_back(L'\0');

    PROCESS_INFORMATION pi = {};
    const BOOL ok = CreateProcessW(
        wexe.c_str(), mutable_cmd.data(), nullptr, nullptr, TRUE,
        CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi);

    // 写端必须由本进程立即关闭，否则子进程退出后管道也不会 EOF
    CloseHandle(write_pipe);
    if (nul_in != nullptr && nul_in != INVALID_HANDLE_VALUE) {
        CloseHandle(nul_in);
    }
    if (!ok) {
        CloseHandle(read_pipe);
        return 0;
    }
    CloseHandle(pi.hThread);

    std::string out;
    bool timed_out = false;
    const ULONGLONG start = GetTickCount64();
    for (;;) {
        // 先尽力把已到达的输出读干净（PeekNamedPipe 不阻塞）
        DWORD avail = 0;
        bool drained = false;
        if (PeekNamedPipe(read_pipe, nullptr, 0, nullptr, &avail, nullptr) &&
            avail > 0) {
            char buf[1024];
            const DWORD want =
                (avail < static_cast<DWORD>(sizeof(buf)) ? avail
                                                         : static_cast<DWORD>(sizeof(buf)));
            DWORD got = 0;
            if (ReadFile(read_pipe, buf, want, &got, nullptr) && got > 0) {
                if (out.size() < kJavaProbeOutputLimit) {
                    out.append(buf, got);
                }
                drained = true;
            }
        }
        if (drained) {
            continue;
        }
        // 没数据可读：进程已退出就收工，否则等到超时为止（Sleep 20ms 轮询，
        // 不用 WaitForMultipleObjects + 管道事件那套，省得再维护一个事件对象）
        if (WaitForSingleObject(pi.hProcess, 0) == WAIT_OBJECT_0) {
            break;
        }
        if (GetTickCount64() - start > kJavaProbeTimeoutMs) {
            timed_out = true;
            break;
        }
        Sleep(20);
    }

    if (timed_out) {
        // 只杀我们自己刚起的这个 `-version` 进程，不碰任何游戏进程
        TerminateProcess(pi.hProcess, 1);
        WaitForSingleObject(pi.hProcess, 1000);
    }
    CloseHandle(pi.hProcess);
    CloseHandle(read_pipe);

    if (timed_out) {
        return 0;  // 超时一律视为「未知版本」
    }
    return ParseJavaMajorFromVersionText(out);
}

// 带缓存的版本探测：同一路径只探一次。返回 0 表示未知（调用方必须放行）。
int ProbeJavaMajor(const std::string& exe_path) {
    int cached = 0;
    if (CachedJavaMajor(exe_path, &cached)) {
        return cached;
    }
    std::string probed_exe;
    const int major = ProbeJavaMajorOnce(exe_path, &probed_exe);
    {
        std::lock_guard<std::mutex> lock(g_java_major_mutex);
        g_java_major_cache[exe_path] = major;
        // javaw.exe 与同目录的 java.exe 是同一个 JVM：顺手把实际探测路径也写进
        // 缓存，免得候选链里孪生的另一条又白花一次探测（还要多占一个探测名额）。
        if (!probed_exe.empty() && probed_exe != exe_path) {
            g_java_major_cache[probed_exe] = major;
        }
    }
    const std::string line =
        "探测 Java 版本: " + exe_path + " -> " +
        (major > 0 ? std::to_string(major) : std::string("未知（按放行处理）"));
    XY::Log::Write(major > 0 ? XY::Log::kDebug : XY::Log::kWarn, "java",
                   line.c_str(), false);
    return major;
}

// 取第一个真实存在、且在已知所需主版本时版本达标的可执行文件；
// out_source 回传命中的来源。required_major <= 0 表示该版本没有声明要求，
// 退化成旧行为：第一个存在的候选直接命中，不做任何探测（不拖慢启动）。
//
// 失败一律放行：探测失败 / 超时 / 解析不出 -> 当作「未知版本」，仍然采用。
// 全部低于要求时也只记一条 ERROR、仍然用第一个候选 —— 与「放行」一致，
// 宁可让游戏自己去报错，也不要在启动器这一步把玩家挡死。
std::string ResolveJavaExe(std::string* out_source, int required_major = 0) {
    const std::vector<JavaCandidate> list = ProbeJavaCandidates();

    std::string first_path;    // 第一个存在的候选：所有候选都低于要求时的兜底
    std::string first_source;
    int probed = 0;            // 已经花时间探测过的候选数（上限 kJavaPrecheckLimit）

    for (const JavaCandidate& c : list) {
        if (!c.exists) {
            continue;
        }
        if (first_path.empty()) {
            first_path = c.path;
            first_source = c.source;
        }

        bool adopt = (required_major <= 0);
        int major = 0;
        if (!adopt && probed < kJavaPrecheckLimit) {
            ++probed;
            major = ProbeJavaMajor(c.path);
            // 未知版本（major == 0）一律放行；已知版本才按上限比较
            adopt = (major <= 0) || (major >= required_major);
            if (!adopt) {
                const std::string skip =
                    "跳过 Java " + std::to_string(major) + "（要求 ≥" +
                    std::to_string(required_major) + "）：" + c.path;
                XY::Log::Write(XY::Log::kInfo, "java", skip.c_str(), false);
                continue;
            }
        } else if (!adopt) {
            // 超出探测上限：为了不让启动继续变慢，剩下的候选按「未知版本」放行
            adopt = true;
        }
        if (!adopt) {
            continue;
        }

        if (out_source != nullptr) {
            *out_source = c.source;
        }
        std::string line = "命中 " + c.path + "（来源 " + c.source + "，共探测 " +
                           std::to_string(list.size()) + " 个候选";
        if (major > 0) {
            line += "，Java " + std::to_string(major);
        }
        line += "）";
        XY::Log::Write(XY::Log::kInfo, "java", line.c_str(), false);
        return c.path;
    }

    if (!first_path.empty()) {
        // 所有候选都低于要求：仍然用第一个（与「失败放行」一致），但必须留下
        // 一条明确的 ERROR，否则玩家又只能看到一屏 Java 堆栈却查不到原因。
        const std::string line =
            "未找到满足 Java ≥" + std::to_string(required_major) +
            " 的运行时，已回退到 " + first_path + "，可能无法启动";
        XY::Log::Write(XY::Log::kError, "java", line.c_str(), true);
        if (out_source != nullptr) {
            *out_source = first_source;
        }
        return first_path;
    }

    const std::string line = "未找到 Java 运行时：共探测 " +
                             std::to_string(list.size()) + " 个候选，均不存在";
    XY::Log::Write(XY::Log::kWarn, "java", line.c_str(), true);
    if (out_source != nullptr) {
        out_source->clear();
    }
    return std::string();
}

// 拼 /xyl/java/candidates 的响应：沿用本文件"手工拼 JSON"的风格，
// 所有字符串字段一律过 JsonEscape（关键：\ -> \\）。
std::string BuildJavaCandidatesJson() {
    const std::vector<JavaCandidate> list = ProbeJavaCandidates();

    std::string items;
    std::string found;
    std::string source;
    for (std::size_t i = 0; i < list.size(); ++i) {
        if (i > 0) {
            items += ',';
        }
        const JavaCandidate& c = list[i];
        if (found.empty() && c.exists) {
            found = c.path;
            source = c.source;
        }
        std::string item = "{\"path\":\"" + JsonEscape(c.path) +
                           "\",\"source\":\"" + JsonEscape(c.source) +
                           "\",\"exists\":" + (c.exists ? "true" : "false");
        // 只在已经探测过时附加 major（加法，不改既有字段）。
        // major=0 表示「探测过但未知」，页面可据此提示「版本未知」。
        int major = 0;
        if (CachedJavaMajor(c.path, &major)) {
            item += ",\"major\":" + std::to_string(major);
        }
        item += "}";
        items += item;
    }

    const std::string hit = found.empty() ? std::string("(无)") : found;
    XY::Log::Write(XY::Log::kDebug, "java",
                   ("候选链查询：共 " + std::to_string(list.size()) +
                    " 条，命中=" + hit)
                       .c_str(),
                   false);

    return std::string("{\"ok\":true,\"data\":{\"found\":\"") +
           JsonEscape(found) + "\",\"source\":\"" + JsonEscape(source) +
           "\",\"candidates\":[" + items + "]}}";
}

// ---------------------------- 版本设置（client.json） ----------------------------
//
// 磁盘位置：<exe目录>\XYLData\Config\client.json
//   - 目录由 API.OS 的 XY::OS::ConfigDir() 决定（内部已递归创建），
//     本文件只负责拼最后一段文件名，不手拼目录；
//   - 与 xyl_launch.cpp 的 LoadBootSettings 是**同一份文件的两端**：
//     这里负责读写与校验，那边只读 memoryMb / jvmArgs / width+height 做注入。
//     改字段名要两边一起改。
// 写入策略：先写 client.json.tmp，再 MoveFileEx 原子替换。这样即使进程在写盘
// 中间被杀，磁盘上要么是旧的完整版本、要么是新的完整版本，不会留下半截 JSON
// 把玩家的设置永久弄坏。
// 页面契约（另一个 agent 实现 UI，字段名与顺序必须严格一致）：
//   {"javaExe":"C:\\...\\javaw.exe","javaAuto":true,"memoryMb":2048,
//    "jvmArgs":["-XX:+UseG1GC"],"width":854,"height":480,"versionId":""}

const char kClientConfigName[] = "client.json";

const int kMemoryMinMb = 512;
const int kMemoryMaxMb = 16384;
const int kMemoryStepMb = 256;
const int kWidthMinPx = 640;
const int kWidthMaxPx = 3840;
const int kHeightMinPx = 480;
const int kHeightMaxPx = 2160;
const std::size_t kJvmArgsLimit = 20;
const std::size_t kJvmArgMaxLen = 200;

// 版本设置的内存模型。字段名与磁盘 JSON / 页面契约一一对应：
//   javaExe -> java_exe、javaAuto -> java_auto、memoryMb -> memory_mb、
//   jvmArgs -> jvm_args、width / height、versionId -> version_id
struct ClientSettings {
  std::string java_exe;
  bool java_auto = true;
  int memory_mb = 2048;
  std::vector<std::string> jvm_args;
  int width = 854;
  int height = 480;
  std::string version_id;
};

bool IsSpaceChar(char c) {
  return c == ' ' || c == '\t' || c == '\r' || c == '\n';
}

std::string TrimText(const std::string& in) {
  std::size_t begin = 0;
  std::size_t end = in.size();
  while (begin < end && IsSpaceChar(in[begin])) {
    ++begin;
  }
  while (end > begin && IsSpaceChar(in[end - 1])) {
    --end;
  }
  return in.substr(begin, end - begin);
}

// 控制字符（NUL / TAB / LF / CR / DEL 等）：既能破坏命令行参数，也能破坏 JSON，
// 一律拒收。UTF-8 多字节的中文高位字节 >= 0x80，不受影响。
bool HasControlChar(const std::string& s) {
  for (char c : s) {
    const unsigned char u = static_cast<unsigned char>(c);
    if (u < 0x20 || u == 0x7F) {
      return true;
    }
  }
  return false;
}

int ClampInt(long long value, int lo, int hi) {
  if (value < static_cast<long long>(lo)) {
    return lo;
  }
  if (value > static_cast<long long>(hi)) {
    return hi;
  }
  return static_cast<int>(value);
}

// memoryMb：先夹到 [512,16384]，再按 256 就近取整。
// 上下界本身是 256 的整数倍，所以夹取后仍然是"取整"后的值。
int NormalizeMemoryMb(long long value) {
  long long mb = value;
  if (mb < kMemoryMinMb) {
    mb = kMemoryMinMb;
  }
  if (mb > kMemoryMaxMb) {
    mb = kMemoryMaxMb;
  }
  mb = ((mb + kMemoryStepMb / 2) / kMemoryStepMb) * kMemoryStepMb;
  return ClampInt(mb, kMemoryMinMb, kMemoryMaxMb);
}

std::string ClientConfigPath() {
  const std::string dir = XY::OS::ConfigDir();
  if (dir.empty()) {
    return std::string();
  }
  return xyl::JoinPath(dir, kClientConfigName);
}

// xyjson_ 的 C 接口没有"取布尔值"的导出，这里对**扁平**对象做一次原文扫描。
// 只有 "key" 后面紧跟 ':' 再紧跟 true/false 才算命中，避免误吞嵌套对象里的同名键。
enum class BoolField { kAbsent, kTrue, kFalse, kInvalid };

BoolField FindBoolField(const std::string& text, const std::string& key) {
  const std::string marker = "\"" + key + "\"";
  std::size_t pos = 0;
  while ((pos = text.find(marker, pos)) != std::string::npos) {
    std::size_t i = pos + marker.size();
    while (i < text.size() && IsSpaceChar(text[i])) {
      ++i;
    }
    if (i < text.size() && text[i] == ':') {
      ++i;
      while (i < text.size() && IsSpaceChar(text[i])) {
        ++i;
      }
      if (i + 4 <= text.size() && text.compare(i, 4, "true") == 0) {
        return BoolField::kTrue;
      }
      if (i + 5 <= text.size() && text.compare(i, 5, "false") == 0) {
        return BoolField::kFalse;
      }
      return BoolField::kInvalid;
    }
    pos += marker.size();
  }
  return BoolField::kAbsent;
}

// 取字符串字段：found 表示"键存在且类型是字符串"，两者都不满足时 found=false。
std::string GetStringField(void* object, const char* key, bool& found) {
  found = false;
  if (object == nullptr || key == nullptr) {
    return std::string();
  }
  void* node = xyjson_find(object, key);
  if (node == nullptr || xyjson_type(node) != 3) {
    return std::string();
  }
  std::vector<char> buf(8192, '\0');
  std::size_t len = 0;
  if (!xyjson_get_string(object, key, buf.data(), buf.size(), &len)) {
    return std::string();
  }
  found = true;
  return std::string(buf.data(), len);
}

// 读 client.json。返回 false 表示文件缺失或已损坏，调用方直接使用默认值即可；
// corrupt 用于区分"没有文件"（正常）与"文件坏了"（要留一行日志）。
bool LoadClientSettings(ClientSettings& out, bool* corrupt = nullptr) {
  out = ClientSettings();
  if (corrupt != nullptr) {
    *corrupt = false;
  }
  const std::string path = ClientConfigPath();
  if (path.empty()) {
    return false;
  }
  std::vector<char> raw;
  if (!XY::OS::ReadFileBytes(path, raw) || raw.empty()) {
    return false;
  }
  const std::string text(raw.begin(), raw.end());

  char parse_err[256] = {};
  void* root = xyjson_parse(text.c_str(), parse_err, sizeof(parse_err));
  if (root == nullptr) {
    if (corrupt != nullptr) {
      *corrupt = true;
    }
    XY::Log::Write(XY::Log::kWarn, "settings",
                   ("client.json 解析失败，按默认设置处理: " +
                    std::string(parse_err))
                       .c_str(),
                   false);
    return false;
  }
  if (xyjson_type(root) != 5) {
    xyjson_free(root);
    if (corrupt != nullptr) {
      *corrupt = true;
    }
    return false;
  }

  bool found = false;
  out.java_exe = TrimText(GetStringField(root, "javaExe", found));
  out.version_id = TrimText(GetStringField(root, "versionId", found));

  if (FindBoolField(text, "javaAuto") == BoolField::kFalse) {
    out.java_auto = false;
  }

  int ok = 0;
  const long long memory = xyjson_get_int(root, "memoryMb", &ok);
  if (ok != 0) {
    out.memory_mb = NormalizeMemoryMb(memory);
  }
  const long long width = xyjson_get_int(root, "width", &ok);
  if (ok != 0) {
    out.width = ClampInt(width, kWidthMinPx, kWidthMaxPx);
  }
  const long long height = xyjson_get_int(root, "height", &ok);
  if (ok != 0) {
    out.height = ClampInt(height, kHeightMinPx, kHeightMaxPx);
  }

  void* args = xyjson_find(root, "jvmArgs");
  if (args != nullptr && xyjson_type(args) == 4) {
    const int count = xyjson_size(args);
    for (int i = 0; i < count && out.jvm_args.size() < kJvmArgsLimit; ++i) {
      void* item = xyjson_at(args, i);
      if (item == nullptr || xyjson_type(item) != 3) {
        continue;
      }
      std::vector<char> buf(4096, '\0');
      std::size_t len = 0;
      if (!xyjson_string_value(item, buf.data(), buf.size(), &len)) {
        continue;
      }
      const std::string arg = TrimText(std::string(buf.data(), len));
      if (arg.empty() || arg.size() > kJvmArgMaxLen || HasControlChar(arg)) {
        continue;
      }
      out.jvm_args.push_back(arg);
    }
  }

  xyjson_free(root);
  return true;
}

// 序列化为 settings 的 data 段（也是 client.json 文件内容本身）。
// 字段名与顺序严格按页面契约；字符串一律过 JsonEscape（关键：\ -> \\）。
std::string BuildClientSettingsData(const ClientSettings& s) {
  std::string args;
  for (std::size_t i = 0; i < s.jvm_args.size(); ++i) {
    if (i > 0) {
      args += ',';
    }
    args += "\"" + JsonEscape(s.jvm_args[i]) + "\"";
  }
  std::string out = "{\"javaExe\":\"" + JsonEscape(s.java_exe) + "\",";
  out += "\"javaAuto\":";
  out += s.java_auto ? "true" : "false";
  out += ",\"memoryMb\":" + std::to_string(s.memory_mb);
  out += ",\"jvmArgs\":[" + args + "]";
  out += ",\"width\":" + std::to_string(s.width);
  out += ",\"height\":" + std::to_string(s.height);
  out += ",\"versionId\":\"" + JsonEscape(s.version_id) + "\"}";
  return out;
}

// 原子落盘：写 .tmp 成功后整文件替换；失败时删掉 .tmp，旧文件保持原状。
bool SaveClientSettings(const ClientSettings& s) {
  const std::string path = ClientConfigPath();
  if (path.empty()) {
    return false;
  }
  const std::string text = BuildClientSettingsData(s) + "\r\n";
  const std::string tmp = path + ".tmp";
  if (!XY::OS::WriteFileText(tmp, text)) {
    return false;
  }
  const std::wstring wtmp = xyl::Utf8ToWide(tmp);
  const std::wstring wdst = xyl::Utf8ToWide(path);
  if (!wtmp.empty() && !wdst.empty() &&
      MoveFileExW(wtmp.c_str(), wdst.c_str(),
                  MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)) {
    return true;
  }
  DeleteFileW(wtmp.c_str());
  return false;
}

void RespondSettingsOk(XyCefRespondFn respond, void* ctx,
                       const ClientSettings& s) {
  const std::string json =
      "{\"ok\":true,\"data\":" + BuildClientSettingsData(s) + "}";
  respond(ctx, 1, json.c_str());
}

// 失败响应。注意 respond 的第二个参数用 1（通道成功）：
// 页面侧 rpc() 只把 onSuccess 的正文 JSON.parse 成信封再读 ok 字段，
// 传 0 会把这段 JSON 变成一句 Error 字符串，契约里的 error.code 就丢了。
void RespondSettingsError(XyCefRespondFn respond, void* ctx, const char* code,
                          const std::string& message) {
  const std::string json = "{\"ok\":false,\"error\":{\"code\":\"" +
                           JsonEscape(code) + "\",\"message\":\"" +
                           JsonEscape(message) + "\"}}";
  respond(ctx, 1, json.c_str());
  XY::Log::Write(XY::Log::kWarn, "settings",
                 ("设置请求被拒绝: " + std::string(code) + " " + message)
                     .c_str(),
                 false);
}

// 把请求体合并进当前设置（字段全部可选，缺省即保持原值）。
// 返回 false 表示应当回 400，原因写在 message 里。
bool ApplySettingsPatch(const std::string& req, ClientSettings& s,
                        std::string& message) {
  message.clear();
  if (TrimText(req).empty()) {
    // 空 body：什么都不改，直接回当前设置（避免误清空）
    return true;
  }

  char parse_err[256] = {};
  void* root = xyjson_parse(req.c_str(), parse_err, sizeof(parse_err));
  if (root == nullptr) {
    message = "请求体不是合法 JSON: " + std::string(parse_err);
    return false;
  }
  if (xyjson_type(root) != 5) {
    xyjson_free(root);
    message = "请求体必须是 JSON 对象";
    return false;
  }

  auto fail = [&root, &message](const std::string& why) {
    message = why;
    xyjson_free(root);
    return false;
  };

  // ---- 字符串字段 ----
  if (xyjson_has(root, "javaExe") &&
      xyjson_type(xyjson_find(root, "javaExe")) != 3) {
    return fail("javaExe 必须是字符串");
  }
  if (xyjson_has(root, "versionId") &&
      xyjson_type(xyjson_find(root, "versionId")) != 3) {
    return fail("versionId 必须是字符串");
  }
  bool found = false;
  const std::string java_exe = TrimText(GetStringField(root, "javaExe", found));
  if (found) {
    if (HasControlChar(java_exe)) {
      return fail("javaExe 含换行或其他控制字符");
    }
    s.java_exe = java_exe;
  }
  const std::string version_id =
      TrimText(GetStringField(root, "versionId", found));
  if (found) {
    if (HasControlChar(version_id)) {
      return fail("versionId 含换行或其他控制字符");
    }
    s.version_id = version_id;
  }

  // ---- javaAuto（布尔，走原文扫描）----
  const BoolField auto_field = FindBoolField(req, "javaAuto");
  if (auto_field == BoolField::kInvalid) {
    return fail("javaAuto 必须是布尔值");
  }
  if (auto_field == BoolField::kTrue) {
    s.java_auto = true;
  } else if (auto_field == BoolField::kFalse) {
    s.java_auto = false;
  }

  // ---- 整数字段：1=命中、0=不存在、-1=类型不对 ----
  auto read_int = [&root](const char* key, long long& value) -> int {
    if (!xyjson_has(root, key)) {
      return 0;
    }
    if (xyjson_type(xyjson_find(root, key)) != 2) {
      return -1;
    }
    int ok = 0;
    value = xyjson_get_int(root, key, &ok);
    return ok != 0 ? 1 : -1;
  };

  long long value = 0;
  int state = read_int("memoryMb", value);
  if (state < 0) {
    return fail("memoryMb 必须是整数");
  }
  if (state > 0) {
    s.memory_mb = NormalizeMemoryMb(value);
  }
  state = read_int("width", value);
  if (state < 0) {
    return fail("width 必须是整数");
  }
  if (state > 0) {
    s.width = ClampInt(value, kWidthMinPx, kWidthMaxPx);
  }
  state = read_int("height", value);
  if (state < 0) {
    return fail("height 必须是整数");
  }
  if (state > 0) {
    s.height = ClampInt(value, kHeightMinPx, kHeightMaxPx);
  }

  // ---- jvmArgs：全量替换（不是追加），逐项 trim / 去空 / 限长 / 拒控制字符 ----
  if (xyjson_has(root, "jvmArgs")) {
    void* arr = xyjson_find(root, "jvmArgs");
    if (arr == nullptr || xyjson_type(arr) != 4) {
      return fail("jvmArgs 必须是字符串数组");
    }
    std::vector<std::string> args;
    const int count = xyjson_size(arr);
    for (int i = 0; i < count; ++i) {
      void* item = xyjson_at(arr, i);
      if (item == nullptr || xyjson_type(item) != 3) {
        return fail("jvmArgs 的每一项都必须是字符串");
      }
      std::vector<char> buf(4096, '\0');
      std::size_t len = 0;
      if (!xyjson_string_value(item, buf.data(), buf.size(), &len)) {
        return fail("jvmArgs 的某一项过长");
      }
      const std::string arg = TrimText(std::string(buf.data(), len));
      if (arg.empty()) {
        continue;  // 空项直接丢弃，不算错误
      }
      if (HasControlChar(arg)) {
        return fail("jvmArgs 的某一项含换行或其他控制字符");
      }
      if (arg.size() > kJvmArgMaxLen) {
        return fail("jvmArgs 的单项长度不能超过 200 字符");
      }
      args.push_back(arg);
    }
    if (args.size() > kJvmArgsLimit) {
      return fail("jvmArgs 最多 20 条");
    }
    s.jvm_args = args;
  }

  // ---- 合并后的最终校验：固定 java 时必须真实存在，否则启动一定失败 ----
  if (!s.java_auto) {
    if (s.java_exe.empty()) {
      return fail("javaAuto=false 时必须提供 javaExe");
    }
    if (!XY::OS::FileExists(s.java_exe)) {
      return fail("javaExe 指向的文件不存在: " + s.java_exe);
    }
  }

  xyjson_free(root);
  return true;
}

// ---------------------- /xyl/launch 的 native 侧互斥 ----------------------
//
// 为什么必须在这里挡住：页面侧的 launching 标志只能在**响应到达的那一刻**复位
// （见 ui/app.js doLaunch 的 finally），而本命令是"先回 200 再在后台线程里准备"，
// 于是整个依赖准备期（最多几千个 asset 的下载与校验）按钮都是可点的。
// 第二次点击会起第二个 RunLaunchWorker，两个线程同时写 instances/<id>/assets/objects，
// EnsureAssetObjects 会删掉另一边正在写的半截文件，表现为随机缺文件、校验失败。
// 页面侧已经有 if (launching) return，但那只是 UI 提示；真正的闸门必须落在 native。
std::atomic<bool> g_launching{false};

// 占用互斥闸门的任务类型：安装（/xyl/install）与启动（/xyl/launch）共用 g_launching，
// 借此让取消端点只影响自己的任务（安装取消不得误伤 launch）。
enum ActiveTaskKind {
  kTaskNone = 0,
  kTaskLaunch = 1,
  kTaskInstall = 2,
};
std::atomic<int> g_active_kind{kTaskNone};

// 本次启动/安装流程的开始时间（steady_clock 毫秒）。只用于日志诊断：
// 拒绝重复请求时把"上一轮已经跑了多久"写进日志，便于区分"正常准备中"和"真的卡死"。
std::atomic<long long> g_launch_started_ms{0};

long long MonotonicMs() {
  return static_cast<long long>(
      std::chrono::duration_cast<std::chrono::milliseconds>(
          std::chrono::steady_clock::now().time_since_epoch())
          .count());
}

// 释放互斥闸门并复位任务类型/开始时间。launch 与 install 的 worker 及失败分支共用。
void ReleaseLaunchGate() {
  g_launch_started_ms.store(0);
  g_active_kind.store(kTaskNone);
  g_launching.store(false);
}

// RAII 守卫：启动/安装 worker 有多条退出路径（正常结束 + 多个 early return），
// 任何一处漏写 store(false) 都会让客户端此后再也无法启动/安装（只能重启进程）。
// 用析构函数收口，路径怎么变都不会漏。
struct LaunchGuard {
  ~LaunchGuard() { ReleaseLaunchGate(); }
};

// ---------------------- 诊断（R3-N3）与日志路径 ----------------------
// 客户端版本：目前与 BuildArguments 的 launcher_version 同值；后续若集中版本常量再统一。
std::string ClientVersionString() { return "0.1.0"; }

// 日志目录/文件：与 XingYu.Logger（xyl.log）和 XingYu.CEF.API（cef.log）的实际落点一致。
std::string LogsDirPath() { return xyl::JoinPath(XY::OS::ConfigDir(), "logs"); }
std::string LogFilePath() { return xyl::JoinPath(LogsDirPath(), "xyl.log"); }
std::string CefLogFilePath() { return xyl::JoinPath(XY::OS::ConfigDir(), "cef.log"); }

// 取 <exe>\XYLData\bin\libcef.dll 的文件版本（四段数字）。用 GetProcAddress 动态取 version.dll 的导出，
// 避免仅为此给 XingYu.Main 增加 version.lib 链接依赖；缺库/缺文件返回空串。
std::string ReadLibCefVersion() {
  const std::string path = xyl::JoinPath(
      xyl::JoinPath(xyl::JoinPath(xyl::ExeDir(), "XYLData"), "bin"), "libcef.dll");
  const std::wstring wpath = xyl::Utf8ToWide(path);
  if (wpath.empty()) {
    return std::string();
  }
  HMODULE ver = ::LoadLibraryW(L"version.dll");
  if (ver == nullptr) {
    return std::string();
  }
  using SizeFn = DWORD(WINAPI*)(LPCWSTR, LPDWORD);
  using InfoFn = BOOL(WINAPI*)(LPCWSTR, DWORD, DWORD, LPVOID);
  using QueryFn = BOOL(WINAPI*)(LPCVOID, LPCWSTR, LPVOID*, PUINT);
  const SizeFn p_size = reinterpret_cast<SizeFn>(
      reinterpret_cast<void*>(::GetProcAddress(ver, "GetFileVersionInfoSizeW")));
  const InfoFn p_info = reinterpret_cast<InfoFn>(
      reinterpret_cast<void*>(::GetProcAddress(ver, "GetFileVersionInfoW")));
  const QueryFn p_query = reinterpret_cast<QueryFn>(
      reinterpret_cast<void*>(::GetProcAddress(ver, "VerQueryValueW")));
  std::string result;
  if (p_size != nullptr && p_info != nullptr && p_query != nullptr) {
    DWORD dummy = 0;
    const DWORD size = p_size(wpath.c_str(), &dummy);
    if (size > 0) {
      std::vector<unsigned char> buf(size, 0);
      if (p_info(wpath.c_str(), 0, size, buf.data()) != FALSE) {
        VS_FIXEDFILEINFO* info = nullptr;
        UINT len = 0;
        if (p_query(buf.data(), L"\\", reinterpret_cast<LPVOID*>(&info), &len) != FALSE &&
            info != nullptr) {
          result = std::to_string(static_cast<unsigned>(HIWORD(info->dwFileVersionMS))) +
                   "." + std::to_string(static_cast<unsigned>(LOWORD(info->dwFileVersionMS))) +
                   "." + std::to_string(static_cast<unsigned>(HIWORD(info->dwFileVersionLS))) +
                   "." + std::to_string(static_cast<unsigned>(LOWORD(info->dwFileVersionLS)));
        }
      }
    }
  }
  ::FreeLibrary(ver);
  return result;
}

// ---------------------- 第一版原生 RPC 辅助（安装 / 服务器 / 目录 / 进服） ----------------------

// 统一错误/成功信封：respond 第二参数固定 1（通道成功），页面只解析 JSON 信封。
// 失败时 error.code / error.message 均经 JsonEscape，保证页面 rpc() 能拿到可读 message。
void RespondCommandError(XyCefRespondFn respond, void* respond_ctx, const char* code,
                         const std::string& message) {
  const std::string json = "{\"ok\":false,\"error\":{\"code\":\"" +
                           JsonEscape(code) + "\",\"message\":\"" +
                           JsonEscape(message) + "\"}}";
  respond(respond_ctx, 1, json.c_str());
}

void RespondCommandOk(XyCefRespondFn respond, void* respond_ctx,
                      const std::string& data_json) {
  const std::string json = "{\"ok\":true,\"data\":" + data_json + "}";
  respond(respond_ctx, 1, json.c_str());
}

// 版本号/目录名校验：1-64 位，仅 ASCII 字母数字与 . _ + -；
// 拒绝 "." / ".." / 连续 ".."（避免路径穿越）与所有路径分隔符/空白/控制字符。
bool IsSafeVersionId(const std::string& id) {
  if (id.empty() || id.size() > 64) return false;
  if (id == "." || id == "..") return false;
  if (id.find("..") != std::string::npos) return false;
  for (char c : id) {
    const bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') ||
                    (c >= 'A' && c <= 'Z') || c == '.' || c == '_' || c == '+' ||
                    c == '-';
    if (!ok) return false;
  }
  return true;
}

// 主机名字段校验（服务器列表、ping、一键进服共用）：去首尾空白、非空、无控制字符、<=253 字符。
bool NormalizeHostField(const std::string& raw, std::string& out, std::string& error) {
  out = TrimText(raw);
  if (out.empty()) {
    error = "host 不能为空";
    return false;
  }
  if (HasControlChar(out)) {
    error = "host 含控制字符";
    return false;
  }
  if (out.find(' ') != std::string::npos) {
    error = "host 不能含空格";
    return false;
  }
  if (out.size() > 253) {
    error = "host 不能超过 253 字符";
    return false;
  }
  return true;
}

// 端口解析（JSON 对象字段）：数值必须为 1-65535 的整数；allow_string 时也接受纯数字字符串。
// 字段缺失由调用方处理（本函数返回 false + "缺少 port 字段"）。
bool ParsePortFromObject(void* object, const char* key, bool allow_string, int& out,
                         std::string& error) {
  error.clear();
  void* node = xyjson_find(object, key);
  if (node == nullptr) {
    error = "缺少 port 字段";
    return false;
  }
  long long value = 0;
  const int type = xyjson_type(node);
  if (type == 2) {
    int ok = 0;
    value = xyjson_get_int(object, key, &ok);
    if (!ok) {
      error = "port 必须是 1-65535 的整数";
      return false;
    }
  } else if (type == 3 && allow_string) {
    std::vector<char> buf(64, '\0');
    std::size_t len = 0;
    if (!xyjson_get_string(object, key, buf.data(), buf.size(), &len) || len == 0 ||
        len > 16) {
      error = "port 必须是 1-65535 的整数";
      return false;
    }
    for (std::size_t i = 0; i < len; ++i) {
      const char c = buf[i];
      if (c < '0' || c > '9') {
        error = "port 必须是 1-65535 的整数";
        return false;
      }
      value = value * 10 + (c - '0');
      if (value > 1000000) {
        error = "port 超过 65535";
        return false;
      }
    }
  } else {
    error = allow_string ? "port 必须是整数或数字字符串" : "port 必须是整数";
    return false;
  }
  if (value < 1 || value > 65535) {
    error = "port 必须在 1-65535 之间";
    return false;
  }
  out = static_cast<int>(value);
  return true;
}

// xyjson 没有读取 bool 值的导出：仅把服务器条目里形如 "favorite": true/false 的键改写为
// 哨兵键 + 1/0，其余形态（"favorite":1 / "favorite":"true" / "favorite":null 等）保留原键，
// 由 ParseServersPayload 以"仍存在 favorite 键"判为非法；字符串内部的文本不会被触碰。
const char kFavoriteSentinelKey[] = "__xyl_favorite_bool__";

std::string RewriteFavoriteBooleans(const std::string& in) {
  const std::string src_key = "\"favorite\"";
  const std::string dst_key = "\"__xyl_favorite_bool__\"";
  std::string out;
  out.reserve(in.size() + 32);
  const size_t n = in.size();
  size_t i = 0;
  auto is_ws = [](char c) {
    return c == ' ' || c == '\t' || c == '\r' || c == '\n';
  };
  while (i < n) {
    if (in[i] != '"') {
      out.push_back(in[i]);
      ++i;
      continue;
    }
    const size_t start = i;
    ++i;
    while (i < n) {
      if (in[i] == '\\') {
        i += (i + 1 < n) ? 2 : 1;
        continue;
      }
      if (in[i] == '"') {
        ++i;
        break;
      }
      ++i;
    }
    const std::string token = in.substr(start, i - start);
    if (token == src_key) {
      size_t j = i;
      while (j < n && is_ws(in[j])) ++j;
      if (j < n && in[j] == ':') {
        ++j;
        while (j < n && is_ws(in[j])) ++j;
        if (j + 4 <= n && in.compare(j, 4, "true") == 0 &&
            (j + 4 == n || is_ws(in[j + 4]) || in[j + 4] == ',' || in[j + 4] == '}')) {
          out += dst_key;
          out += in.substr(i, j - i);
          out += "1";
          i = j + 4;
          continue;
        }
        if (j + 5 <= n && in.compare(j, 5, "false") == 0 &&
            (j + 5 == n || is_ws(in[j + 5]) || in[j + 5] == ',' || in[j + 5] == '}')) {
          out += dst_key;
          out += in.substr(i, j - i);
          out += "0";
          i = j + 5;
          continue;
        }
      }
    }
    out += token;
  }
  return out;
}

std::string LowerAscii(std::string s) {
  for (char& c : s) {
    if (c >= 'A' && c <= 'Z') {
      c = static_cast<char>(c - 'A' + 'a');
    }
  }
  return s;
}

// 校验并解析 POST /xyl/servers/set 的 {"servers":[...]} 全量列表。
// 校验项：最多 50 条；name/host 去首尾空白且不能为空、不能含控制字符；host <=253；
// port 1..65535 整数（缺省 25565）；favorite 必须是布尔（缺省 false）；host+port 去重（host 大小写不敏感）。
bool ParseServersPayload(const std::string& req, std::vector<xyl::ServerEntry>& out,
                         std::string& error) {
  out.clear();
  error.clear();
  const std::string rewritten = RewriteFavoriteBooleans(req);
  char parse_err[256] = {};
  void* root = xyjson_parse(rewritten.c_str(), parse_err, sizeof(parse_err));
  if (root == nullptr) {
    error = "请求体不是合法 JSON: " + std::string(parse_err);
    return false;
  }
  if (xyjson_type(root) != 5) {
    xyjson_free(root);
    error = "请求体必须是 JSON 对象";
    return false;
  }
  void* arr = xyjson_find(root, "servers");
  if (arr == nullptr || xyjson_type(arr) != 4) {
    xyjson_free(root);
    error = "缺少 servers 数组";
    return false;
  }
  const int count = xyjson_size(arr);
  if (count > 50) {
    xyjson_free(root);
    error = "服务器数量最多 50 条（当前 " + std::to_string(count) + " 条）";
    return false;
  }
  std::map<std::string, int> seen;
  for (int i = 0; i < count; ++i) {
    const std::string row = "第 " + std::to_string(i + 1) + " 条";
    void* item = xyjson_at(arr, i);
    auto fail = [&root, &error](const std::string& why) {
      error = why;
      xyjson_free(root);
      return false;
    };
    if (item == nullptr || xyjson_type(item) != 5) {
      return fail(row + "不是 JSON 对象");
    }
    bool name_found = false;
    bool host_found = false;
    std::string name = GetStringField(item, "name", name_found);
    std::string host = GetStringField(item, "host", host_found);
    if (!name_found) return fail(row + "的 name 必须是字符串");
    if (!host_found) return fail(row + "的 host 必须是字符串");
    name = TrimText(name);
    host = TrimText(host);
    if (name.empty()) return fail(row + "的 name 不能为空");
    if (HasControlChar(name)) return fail(row + "的 name 含控制字符");
    if (host.empty()) return fail(row + "的 host 不能为空");
    if (HasControlChar(host)) return fail(row + "的 host 含控制字符");
    if (host.size() > 253) return fail(row + "的 host 不能超过 253 字符");

    int port = 25565;
    if (xyjson_has(item, "port")) {
      int port_ok = 0;
      const long long p = xyjson_get_int(item, "port", &port_ok);
      if (!port_ok || p < 1 || p > 65535) {
        return fail(row + "的 port 必须是 1-65535 的整数");
      }
      port = static_cast<int>(p);
    }

    bool favorite = false;
    if (xyjson_has(item, "favorite")) {
      return fail(row + "的 favorite 必须是布尔值");
    }
    if (xyjson_has(item, kFavoriteSentinelKey)) {
      int fav_ok = 0;
      const long long fav = xyjson_get_int(item, kFavoriteSentinelKey, &fav_ok);
      if (!fav_ok || (fav != 0 && fav != 1)) {
        return fail(row + "的 favorite 必须是布尔值");
      }
      favorite = (fav == 1);
    }

    const std::string dup_key = LowerAscii(host) + ":" + std::to_string(port);
    if (seen.find(dup_key) != seen.end()) {
      return fail(row + "与前面的条目重复（host+port 相同，host 不区分大小写）: " +
                  host + ":" + std::to_string(port));
    }
    seen[dup_key] = i;

    xyl::ServerEntry entry;
    entry.name = name;
    entry.host = host;
    entry.port = port;
    entry.favorite = favorite;
    out.push_back(entry);
  }
  xyjson_free(root);
  return true;
}

std::string BuildServersDataJson(const std::vector<xyl::ServerEntry>& servers) {
  std::string out = "{\"servers\":[";
  for (size_t i = 0; i < servers.size(); ++i) {
    if (i > 0) out += ",";
    const xyl::ServerEntry& s = servers[i];
    out += "{\"name\":\"" + JsonEscape(s.name) + "\"";
    out += ",\"host\":\"" + JsonEscape(s.host) + "\"";
    out += ",\"port\":" + std::to_string(s.port);
    out += ",\"favorite\":";
    out += (s.favorite ? "true" : "false");
    out += "}";
  }
  out += "]}";
  return out;
}

// 安装完成/失败/取消后通知页面（页面可能尚未实现该函数：&& 守卫短路为空语句）。
// 不发送 __XYL_LAUNCH_OK__ / __XYL_LAUNCH_FAILED__（那是 /xyl/launch 专用标记）。
void EmitInstallDone(const std::string& version, bool ok, bool cancelled,
                     const std::string& message) {
  std::string js = "window.__xylInstallDone && window.__xylInstallDone({";
  js += "\"version\":\"" + JsonEscape(version) + "\"";
  js += ",\"ok\":";
  js += (ok ? "true" : "false");
  js += ",\"cancelled\":";
  js += (cancelled ? "true" : "false");
  js += ",\"message\":\"" + JsonEscape(message) + "\"});";
  xycef_execute_in_page(js.c_str());
}

// 安装 worker：只下载核心文件（复用 EnsureGameFiles），不探测/不启动 Java、不拉起游戏。
void RunInstallWorker(std::string version_id) {
  // 第一行接管：所有 return 都会经 ~LaunchGuard 复位共享互斥闸门/任务类型/开始时间。
  LaunchGuard guard;
  xyl::LogSink sink = [](const std::string& line) {
    xycef_push_log(line.c_str());
  };
  sink("开始安装版本 " + version_id);

  if (xyl::IsDownloadCancelled()) {
    sink("[x] 已取消安装");
    EmitInstallDone(version_id, false, true, "已取消安装");
    return;
  }

  std::string version_json;
  std::string error;
  if (!LoadVersionJson(version_id, version_json, error)) {
    sink("[x] 安装失败: " + error);
    EmitInstallDone(version_id, false, false,
                    error.empty() ? "获取版本信息失败" : error);
    return;
  }

  xyl::McVersion ver;
  if (!xyl::ParseVersionJson(version_json, ver, error)) {
    sink("[x] 版本解析失败: " + error);
    EmitInstallDone(version_id, false, false,
                    error.empty() ? "版本解析失败" : error);
    return;
  }

  xyl::LaunchOptions opt;
  opt.version_id = ver.id;
  // 安装只准备 <exe>/.minecraft/{versions,libraries,assets}；实例目录与 Java 不参与。
  opt.game_dir = xyl::JoinPath(xyl::JoinPath(xyl::GameRoot(), "instances"), ver.id);

  if (!xyl::EnsureGameFiles(opt, ver, sink, error)) {
    const bool cancelled = error == "已取消下载" || xyl::IsDownloadCancelled();
    if (cancelled) {
      sink("[x] 已取消安装");
      EmitInstallDone(version_id, false, true, "已取消安装");
    } else {
      sink("[x] 安装失败: " + error);
      EmitInstallDone(version_id, false, false, error.empty() ? "安装失败" : error);
    }
    return;
  }

  const std::string ok_msg = "版本 " + version_id + " 核心文件已下载完成";
  sink("[ok] " + ok_msg);
  EmitInstallDone(version_id, true, false, ok_msg);
}

// 探活结果回传页面：window.__xylServerStatus && window.__xylServerStatus({...})；
// 所有字符串 JsonEscape；由后台线程调用 xycef_execute_in_page（内部排队到 UI 线程）。
void EmitServerStatus(const std::string& host, int port, const xyl::ServerPingResult& r) {
  std::string js = "window.__xylServerStatus && window.__xylServerStatus({";
  js += "\"host\":\"" + JsonEscape(host) + "\"";
  js += ",\"port\":" + std::to_string(port);
  js += ",\"online\":";
  js += (r.online ? "true" : "false");
  js += ",\"latencyMs\":" + std::to_string(r.latency_ms);
  js += ",\"playersOnline\":" + std::to_string(r.players_online);
  js += ",\"playersMax\":" + std::to_string(r.players_max);
  js += ",\"version\":\"" + JsonEscape(r.version) + "\"";
  js += ",\"motd\":\"" + JsonEscape(r.motd) + "\"";
  js += ",\"error\":\"" + JsonEscape(r.error) + "\"});";
  xycef_execute_in_page(js.c_str());
}

void RunServerPingWorker(std::string host, int port) {
  const xyl::ServerPingResult r = xyl::PingServer(host, port, 2000);
  EmitServerStatus(host, port, r);
  XY::Log::Write(XY::Log::kInfo, "servers",
                 ("服务器探活完成: " + host + ":" + std::to_string(port) +
                  (r.online ? " 在线" : " 离线/失败") +
                  (r.error.empty() ? std::string() : "（" + r.error + "）"))
                     .c_str(),
                 false);
}

// 扫描 <exe>/.minecraft/versions：<id>/<id>.json 与 <id>/client.jar 都存在才算已安装
// （"核心文件已下载"语义，不保证 assets 完整）。目录名按 IsSafeVersionId 过滤，结果升序排序。
std::vector<std::string> ListInstalledVersions() {
  std::vector<std::string> out;
  const std::string versions_root = xyl::JoinPath(xyl::GameRoot(), "versions");
  const std::wstring pattern =
      xyl::Utf8ToWide(xyl::JoinPath(versions_root, "*"));
  if (pattern.empty()) return out;
  WIN32_FIND_DATAW fd = {};
  HANDLE find = ::FindFirstFileW(pattern.c_str(), &fd);
  if (find == INVALID_HANDLE_VALUE) return out;
  do {
    if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0) continue;
    const std::string name = xyl::WideToUtf8(std::wstring(fd.cFileName));
    if (!IsSafeVersionId(name)) continue;
    const std::string dir = xyl::JoinPath(versions_root, name);
    if (XY::OS::FileExists(xyl::JoinPath(dir, name + ".json")) &&
        XY::OS::FileExists(xyl::JoinPath(dir, "client.jar"))) {
      out.push_back(name);
    }
  } while (::FindNextFileW(find, &fd));
  ::FindClose(find);
  std::sort(out.begin(), out.end());
  return out;
}

// 解析 /xyl/launch 的可选 joinServer/joinPort；false = 参数非法（调用方回 BAD_REQUEST）。
// 空 body / 非 JSON 对象按"未提供"处理（保持既有 launch 请求的宽松行为）；
// 合法 JSON 对象里字段类型错 / 端口非法则拒绝。
bool TryParseJoinRequest(const std::string& req, std::string& join_host, int& join_port,
                         std::string& error) {
  join_host.clear();
  join_port = 25565;
  error.clear();
  if (TrimText(req).empty()) return true;
  char parse_err[256] = {};
  void* root = xyjson_parse(req.c_str(), parse_err, sizeof(parse_err));
  if (root == nullptr) return true;
  if (xyjson_type(root) != 5) {
    xyjson_free(root);
    return true;
  }
  if (xyjson_has(root, "joinServer")) {
    bool found = false;
    const std::string raw = GetStringField(root, "joinServer", found);
    if (!found) {
      xyjson_free(root);
      error = "joinServer 必须是字符串";
      return false;
    }
    const std::string trimmed = TrimText(raw);
    if (!trimmed.empty()) {
      std::string host;
      if (!NormalizeHostField(trimmed, host, error)) {
        xyjson_free(root);
        error = "joinServer " + error;
        return false;
      }
      join_host = host;
    }
  }
  if (xyjson_has(root, "joinPort")) {
    std::string perr;
    if (!ParsePortFromObject(root, "joinPort", true, join_port, perr)) {
      xyjson_free(root);
      error = "joinPort " + perr;
      return false;
    }
  }
  xyjson_free(root);
  return true;
}

// 固定目录路径（诊断/打开目录用；不接受任何用户路径参数）。
std::string ConfigDirPath() { return XY::OS::ConfigDir(); }
std::string GameDirPath() { return xyl::GameRoot(); }

// 复用 /xyl/open-log-dir 的 explorer.exe 方式打开目录（不引入 shell32 链接依赖、不弹控制台）。
bool StartExplorerForDir(const std::string& dir) {
  if (dir.empty()) return false;
  const std::wstring wdir = xyl::Utf8ToWide(dir);
  if (wdir.empty()) return false;
  std::wstring cmd = L"explorer.exe \"" + wdir + L"\"";
  STARTUPINFOW si = {};
  si.cb = sizeof(si);
  PROCESS_INFORMATION pi = {};
  const BOOL started = ::CreateProcessW(nullptr, &cmd[0], nullptr, nullptr, FALSE, 0,
                                       nullptr, nullptr, &si, &pi);
  if (started == FALSE) return false;
  ::CloseHandle(pi.hThread);
  ::CloseHandle(pi.hProcess);
  return true;
}

void RunLaunchWorker(std::string version_id, std::string username,
                     std::string uuid, std::string access_token,
                     std::string join_host, int join_port) {
  // 第一行就接管：下面所有 return（含未来新增的分支）都会经过 ~LaunchGuard。
  LaunchGuard guard;
  xyl::LogSink sink = [](const std::string& line) {
    xycef_push_log(line.c_str());
  };

  sink("开始准备版本 " + version_id);

  // R3-N2：取消可能发生在受理之后、worker 启动之前，先检查一次。
  // 不新增页面事件 token：取消由 UI 调 /xyl/launch/cancel 后自行收起进度；
  // native 只保证进度 active:false、g_launching 复位（允许重新启动）。
  if (xyl::IsDownloadCancelled()) {
    sink("[x] 已取消启动");
    return;
  }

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
  // java 选择：版本设置里固定了就用它，否则走自动候选链
  // （JAVA_HOME -> 自带 runtime/jre/jdk -> ProgramFiles -> PATH）。
  ClientSettings launch_settings;
  LoadClientSettings(launch_settings);  // 失败即默认值（javaAuto=true）
  std::string java_source;
  if (!launch_settings.java_auto && !launch_settings.java_exe.empty() &&
      XY::OS::FileExists(launch_settings.java_exe)) {
    opt.java_exe = launch_settings.java_exe;
    java_source = "版本设置";
  } else {
    if (!launch_settings.java_auto) {
      sink("[!] 版本设置里的 javaExe 已失效，回退到自动探测");
    }
    // 带上版本声明的 java 主版本要求（version json 的 javaVersion.majorVersion，
    // 缺省 8）：候选链里前 3 个存在的会被 `-version` 预检，低于要求则跳过。
    // 这样 JAVA_HOME 停着 Java 8 时不会再一路撞到 UnsupportedClassVersionError。
    sink("Java 版本要求: ≥" + std::to_string(ver.java_major));
    opt.java_exe = ResolveJavaExe(&java_source, ver.java_major);
  }
  opt.game_dir = xyl::JoinPath(xyl::JoinPath(xyl::GameRoot(), "instances"), ver.id);
  std::string base = ServerBase();
  if (base.empty() || base.back() != '/') {
    base += '/';
  }
  // 服务端地址在配置层已规范化为服务端根地址（用户粘贴的 "/api/yggdrasil" 后缀
  // 会被剥离）；这里直接以 base + "/" 作为注入器地址。服务端 HTML 页面会返回 ALI
  // （X-Authlib-Injector-API-Location），injector 会自己发现真正的 API 地址。
  opt.auth_server_url = base;
  sink("认证服务器: " + opt.auth_server_url);
  // 一键进服（可选）：join_host 非空时 BuildArguments 在 game 参数末尾追加 --server/--port。
  opt.join_server = join_host;
  opt.join_port = join_port;
  if (!opt.join_server.empty()) {
    sink("一键进服: " + opt.join_server + ":" + std::to_string(opt.join_port));
  }

  if (opt.java_exe.empty()) {
    sink("[x] 找不到 Java 运行时");
    xycef_push_log("__XYL_LAUNCH_FAILED__");
    return;
  }
  sink("Java: " + opt.java_exe +
       (java_source.empty() ? std::string() : "（来源 " + java_source + "）"));

  if (!xyl::EnsureGameFiles(opt, ver, sink, error)) {
    if (error == "已取消下载" || xyl::IsDownloadCancelled()) {
      // R3-N2：取消不是失败；EnsureGameFiles 的 DownloadIdleGuard 已发 active:false。
      sink("[x] 已取消启动");
      return;
    }
    sink("[x] 依赖准备失败: " + error);
    xycef_push_log("__XYL_LAUNCH_FAILED__");
    return;
  }

  // R3-N2：依赖刚好准备完时收到取消，也不再拉起游戏。
  if (xyl::IsDownloadCancelled()) {
    sink("[x] 已取消启动");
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

  // 插件管理命令（/xyl/plugin/list、/xyl/plugin/job、/xyl/plugin/job/result）：
  // 不匹配的路径返回 0，继续下方的启动器命令分发；匹配时由该模块直接 respond。
  if (xyl_plugin_command(path, body, user, respond, respond_ctx) != 0) {
    return 1;
  }

  // ---- 服务端地址配置（设置页用）----
  if (p == "/xyl/config/get") {
    // 回显前必须过 JsonEscape：server.txt 是用户手填文件，
    // 里面若含 " 或 \ 会直接拼出非法 JSON，页面 JSON.parse 失败后
    // loadServerConfig 只能走"读取失败"分支（res.json 为 null）。
    const std::string base = XY::OS::ServerBase();
    const std::string json =
        "{\"ok\":true,\"data\":{\"serverBase\":\"" + JsonEscape(base) + "\"}}";
    respond(respond_ctx, 1, json.c_str());
    return 1;
  }
  if (p == "/xyl/config/set") {
    const std::string req = (body != nullptr) ? body : "";
    const std::string base = ExtractStringField(req, "serverBase");
    // 旧值取规范化后的服务端根地址（环境变量/文件里的 "/api/yggdrasil" 后缀都已被剥离）。
    const std::string old_base = ServerBaseCompareKey(XY::OS::ServerBase());
    // 两处失败一律走 RespondSettingsError（status 位 1 + ok:false + error.code）。
    // 原因见该函数上方的注释：respond 的第二参数是"通道成功"，
    // 传 0 会让页面 rpc() 的 onFailure 收到一句 Error 字符串，
    // 这里精心写的 code/message 全部丢失，saveServerConfig 只剩"RPC 失败(0)"。
    if (base.empty()) {
      RespondSettingsError(respond, respond_ctx, "BAD_REQUEST",
                           "缺少 serverBase 字段");
      return 1;
    }
    if (!XY::OS::SetServerBase(base)) {
      RespondSettingsError(respond, respond_ctx, "SAVE_FAILED",
                           "保存失败：仅支持 http:// 或 https:// 地址");
      return 1;
    }
    // 成功回显的同样是被用户写入的值，转义不能漏
    const std::string saved = XY::OS::ServerBase();
    // R2-A10：规范化后地址发生变化时，清空 RPC 层缓存的服务端 token / epoch，
    // 后续 RPC 请求不再携带旧服务端的 bearer（页面会话由 UI 自行清理并提示重登）。
    if (ServerBaseCompareKey(saved) != old_base) {
      xycef_clear_rpc_token();
    }
    const std::string json =
        "{\"ok\":true,\"data\":{\"serverBase\":\"" + JsonEscape(saved) + "\"}}";
    respond(respond_ctx, 1, json.c_str());
    return 1;
  }

  // ---- 版本设置（client.json）：页面读写 + 启动注入的数据源 ----
  if (p == "/xyl/settings/get") {
    ClientSettings settings;
    bool corrupt = false;
    const bool loaded = LoadClientSettings(settings, &corrupt);
    if (!loaded) {
      // 文件缺失（首次运行，正常）或损坏：都用默认值，页面照常渲染。
      XY::Log::Write(XY::Log::kDebug, "settings",
                     corrupt ? "client.json 已损坏，返回默认设置"
                             : "client.json 不存在，返回默认设置",
                     false);
    }
    // 自动模式下把探测到的 java 路径回填给页面展示（**不落盘**），
    // 否则页面上的"Java 路径"是一格空白，用户没法判断当前用的是哪个 JDK。
    if (settings.java_auto && settings.java_exe.empty()) {
      std::string source;
      const std::string found = ResolveJavaExe(&source);
      if (!found.empty()) {
        settings.java_exe = found;
      }
    }
    RespondSettingsOk(respond, respond_ctx, settings);
    return 1;
  }

  if (p == "/xyl/settings/set") {
    // 以磁盘上的现有设置为基准做增量合并（字段全部可选）
    ClientSettings settings;
    LoadClientSettings(settings);
    std::string message;
    const std::string req = (body != nullptr) ? body : "";
    if (!ApplySettingsPatch(req, settings, message)) {
      RespondSettingsError(respond, respond_ctx, "BAD_REQUEST", message);
      return 1;
    }
    if (!SaveClientSettings(settings)) {
      RespondSettingsError(respond, respond_ctx, "SAVE_FAILED",
                           "写入 client.json 失败");
      return 1;
    }
    // 回读落盘结果再回给页面：确保页面看到的就是下次启动真正会用的值
    // （例如 3000 会被夹到 3072、width 会被夹到 640 等）。
    ClientSettings saved;
    if (!LoadClientSettings(saved)) {
      saved = settings;
    }
    XY::Log::Write(XY::Log::kInfo, "settings",
                   ("已保存版本设置: memoryMb=" + std::to_string(saved.memory_mb) +
                    " jvmArgs=" + std::to_string(saved.jvm_args.size()) + " 条 " +
                    std::to_string(saved.width) + "x" +
                    std::to_string(saved.height) +
                    (saved.java_auto ? " java=auto" : " java=manual"))
                       .c_str(),
                   false);
    RespondSettingsOk(respond, respond_ctx, saved);
    return 1;
  }

  // ---- Java 运行时候选链（只读，供页面"环境自检"展示）----
  // 全量返回按优先级排好的候选与实际存在性，便于用户排查"为什么启动不了"。
  if (p == "/xyl/java/candidates") {
    const std::string json = BuildJavaCandidatesJson();
    respond(respond_ctx, 1, json.c_str());
    return 1;
  }

  // ---- 第一版：安装核心文件（下载页用；不启动 Java、不拉起游戏） ----
  if (p == "/xyl/install") {
    // 与 /xyl/launch 共用互斥闸门；抢闸在解析请求体之前（与 launch 一致）。
    if (g_launching.exchange(true)) {
      const long long started = g_launch_started_ms.load();
      if (started > 0) {
        XY::Log::Write(XY::Log::kWarn, "install",
                       ("拒绝重复安装请求：上一轮已进行 " +
                        std::to_string((MonotonicMs() - started) / 1000) + " 秒")
                           .c_str(),
                       false);
      }
      RespondCommandError(respond, respond_ctx, "BUSY",
                          "正在准备/安装/启动中，请等待当前流程结束");
      return 1;
    }
    g_active_kind.store(kTaskInstall);
    // 新一轮安装开始前清掉上一轮残留的取消标志。
    xyl::ResetDownloadCancel();

    const std::string req = (body != nullptr) ? body : "";
    const std::string version = ExtractStringField(req, "version");
    if (version.empty()) {
      ReleaseLaunchGate();
      XY::Log::Write(XY::Log::kWarn, "install", "安装请求缺少 version", false);
      RespondCommandError(respond, respond_ctx, "BAD_REQUEST",
                          "缺少 version 字段（应为字符串且非空）");
      return 1;
    }
    if (!IsSafeVersionId(version)) {
      ReleaseLaunchGate();
      XY::Log::Write(XY::Log::kWarn, "install",
                     ("安装请求 version 非法: " + version).c_str(), false);
      RespondCommandError(respond, respond_ctx, "BAD_REQUEST",
                          "version 非法（仅允许 1-64 位字母、数字与 . _ + -，不能含路径穿越）");
      return 1;
    }

    g_launch_started_ms.store(MonotonicMs());
    const std::string accepted =
        "{\"ok\":true,\"data\":{\"accepted\":true,\"version\":\"" +
        JsonEscape(version) + "\"}}";
    respond(respond_ctx, 1, accepted.c_str());

    // 与 launch 相同的"先回响应、再起后台线程"模型；线程创建失败要手动复位闸门并通知页面。
    try {
      std::thread worker(RunInstallWorker, version);
      worker.detach();
    } catch (const std::exception& e) {
      ReleaseLaunchGate();
      const std::string msg = "无法启动安装线程: " + std::string(e.what());
      XY::Log::Write(XY::Log::kError, "install", msg.c_str(), true);
      xycef_push_log(("[x] " + msg).c_str());
      EmitInstallDone(version, false, false, msg);
    }
    return 1;
  }

  // ---- 第一版：取消安装（只影响安装任务；launch 进行中时不误取消） ----
  if (p == "/xyl/install/cancel") {
    const bool active = (g_active_kind.load() == kTaskInstall);
    if (active) {
      xyl::RequestDownloadCancel();
    }
    XY::Log::Write(XY::Log::kInfo, "install",
                   active ? "收到安装取消请求（安装流程进行中，将尽快中止）"
                          : "收到安装取消请求（当前无安装流程）",
                   true);
    RespondCommandOk(respond, respond_ctx,
                     std::string("{\"active\":") + (active ? "true" : "false") + "}");
    return 1;
  }

  // ---- 第一版：本地已安装版本（核心文件语义：<id>/<id>.json 与 <id>/client.jar 都存在） ----
  if (p == "/xyl/versions/local") {
    const std::vector<std::string> versions = ListInstalledVersions();
    std::string arr = "[";
    for (size_t i = 0; i < versions.size(); ++i) {
      if (i > 0) arr += ",";
      arr += "\"" + JsonEscape(versions[i]) + "\"";
    }
    arr += "]";
    RespondCommandOk(respond, respond_ctx, "{\"versions\":" + arr + "}");
    return 1;
  }

  // ---- 第一版：服务器列表（数据由 xyl_servers 模块读写） ----
  if (p == "/xyl/servers/get") {
    std::vector<xyl::ServerEntry> servers;
    std::string error;
    if (!xyl::LoadServers(servers, error)) {
      XY::Log::Write(XY::Log::kWarn, "servers",
                     ("读取服务器列表失败: " + error).c_str(), false);
      RespondCommandError(respond, respond_ctx, "LOAD_FAILED",
                          error.empty() ? "读取服务器列表失败" : error);
      return 1;
    }
    RespondCommandOk(respond, respond_ctx, BuildServersDataJson(servers));
    return 1;
  }

  if (p == "/xyl/servers/set") {
    const std::string req = (body != nullptr) ? body : "";
    std::vector<xyl::ServerEntry> servers;
    std::string error;
    if (!ParseServersPayload(req, servers, error)) {
      XY::Log::Write(XY::Log::kWarn, "servers",
                     ("服务器列表校验失败: " + error).c_str(), false);
      RespondCommandError(respond, respond_ctx, "BAD_REQUEST", error);
      return 1;
    }
    // 保存前先读取现有文件：损坏/读取失败时不得静默覆盖（保留现场，交给用户处理/备份）。
    {
      std::vector<xyl::ServerEntry> existing;
      std::string load_error;
      if (!xyl::LoadServers(existing, load_error)) {
        XY::Log::Write(XY::Log::kError, "servers",
                       ("现有服务器列表损坏，拒绝覆盖: " + load_error).c_str(), false);
        RespondCommandError(respond, respond_ctx, "LOAD_FAILED",
                            load_error.empty() ? "现有服务器列表损坏，拒绝覆盖" : load_error);
        return 1;
      }
    }
    if (!xyl::SaveServers(servers, error)) {
      XY::Log::Write(XY::Log::kError, "servers",
                     ("保存服务器列表失败: " + error).c_str(), false);
      RespondCommandError(respond, respond_ctx, "SAVE_FAILED",
                          error.empty() ? "保存服务器列表失败" : error);
      return 1;
    }
    std::vector<xyl::ServerEntry> saved;
    if (!xyl::LoadServers(saved, error)) {
      XY::Log::Write(XY::Log::kError, "servers",
                     ("保存后回读服务器列表失败: " + error).c_str(), false);
      RespondCommandError(respond, respond_ctx, "LOAD_FAILED",
                          error.empty() ? "保存后回读服务器列表失败" : error);
      return 1;
    }
    RespondCommandOk(respond, respond_ctx, BuildServersDataJson(saved));
    return 1;
  }

  // ---- 第一版：服务器状态 Ping（立即回 accepted；后台线程 2s 探活后回调页面） ----
  if (p == "/xyl/servers/ping") {
    const std::string req = (body != nullptr) ? body : "";
    std::string host;
    int port = 25565;
    std::string error;
    bool input_ok = false;
    char parse_err[256] = {};
    void* root = xyjson_parse(req.c_str(), parse_err, sizeof(parse_err));
    if (root == nullptr) {
      error = "请求体不是合法 JSON: " + std::string(parse_err);
    } else if (xyjson_type(root) != 5) {
      xyjson_free(root);
      error = "请求体必须是 JSON 对象";
    } else {
      bool host_found = false;
      const std::string raw_host = GetStringField(root, "host", host_found);
      if (!host_found) {
        error = "host 必须是字符串";
      } else if (!NormalizeHostField(raw_host, host, error)) {
        // error 已写入
      } else if (xyjson_has(root, "port")) {
        std::string perr;
        if (!ParsePortFromObject(root, "port", true, port, perr)) {
          error = perr;
        } else {
          input_ok = true;
        }
      } else {
        input_ok = true;  // 缺省 25565
      }
      xyjson_free(root);
    }
    if (!input_ok) {
      XY::Log::Write(XY::Log::kWarn, "servers",
                     ("ping 请求被拒绝: " + error).c_str(), false);
      RespondCommandError(respond, respond_ctx, "BAD_REQUEST", error);
      return 1;
    }
    RespondCommandOk(respond, respond_ctx,
                     "{\"accepted\":true,\"host\":\"" + JsonEscape(host) +
                         "\",\"port\":" + std::to_string(port) + "}");
    // 探活在独立后台线程执行；该线程不持有/不调用 respond 回调。
    try {
      std::thread worker(RunServerPingWorker, host, port);
      worker.detach();
    } catch (const std::exception& e) {
      xyl::ServerPingResult failed;
      failed.online = false;
      failed.error = "无法启动服务器探活线程: " + std::string(e.what());
      XY::Log::Write(XY::Log::kError, "servers", failed.error.c_str(), false);
      EmitServerStatus(host, port, failed);
    }
    return 1;
  }

  // ---- R3-N2：取消当前下载/准备（POST，幂等；没有启动流程时也返回 ok）----
  if (p == "/xyl/launch/cancel") {
    // 只取消 launch 任务；安装进行中时不误取消安装（g_launching 互斥保证只有一个任务）。
    const bool active = (g_active_kind.load() == kTaskLaunch);
    if (active) {
      xyl::RequestDownloadCancel();
    }
    XY::Log::Write(XY::Log::kInfo, "launch",
                   active ? "收到下载取消请求（启动流程进行中，将尽快中止）"
                          : "收到下载取消请求（当前无启动流程）",
                   true);
    const std::string json =
        active
            ? "{\"ok\":true,\"data\":{\"cancelRequested\":true,\"active\":true}}"
            : "{\"ok\":true,\"data\":{\"cancelRequested\":true,\"active\":false}}";
    respond(respond_ctx, 1, json.c_str());
    return 1;
  }

  // ---- R3-N3：诊断信息（GET）与打开日志目录（POST）----
  if (p == "/xyl/diag/info") {
    std::string cef_version = ReadLibCefVersion();
    if (cef_version.empty()) {
      cef_version = "unknown";
    }
    const std::string json =
        "{\"ok\":true,\"data\":{\"clientVersion\":\"" +
        JsonEscape(ClientVersionString()) + "\",\"cefVersion\":\"" +
        JsonEscape(cef_version) + "\",\"logPath\":\"" +
        JsonEscape(LogFilePath()) + "\",\"cefLogPath\":\"" +
        JsonEscape(CefLogFilePath()) + "\",\"configDir\":\"" +
        JsonEscape(ConfigDirPath()) + "\",\"gameDir\":\"" +
        JsonEscape(GameDirPath()) + "\"}}";
    respond(respond_ctx, 1, json.c_str());
    return 1;
  }
  if (p == "/xyl/open-log-dir") {
    const std::string dir = LogsDirPath();
    if (dir.empty()) {
      respond(respond_ctx, 1,
              "{\"ok\":false,\"error\":{\"code\":\"OPEN_FAILED\","
              "\"message\":\"无法确定日志目录\"}}");
      return 1;
    }
    // 日志目录由 XingYu.Logger 启动时创建；这里再确保一次（缺失时 Explorer 会打开父目录）。
    XY::OS::EnsureDir(dir);
    const std::wstring wdir = xyl::Utf8ToWide(dir);
    // 用 explorer.exe 打开目录：不引入 shell32.lib 链接依赖，且不打开控制台窗口。
    std::wstring cmd = L"explorer.exe \"" + wdir + L"\"";
    STARTUPINFOW si{};
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi{};
    const BOOL started = ::CreateProcessW(nullptr, &cmd[0], nullptr, nullptr,
                                         FALSE, 0, nullptr, nullptr, &si, &pi);
    if (started != FALSE) {
      ::CloseHandle(pi.hThread);
      ::CloseHandle(pi.hProcess);
      const std::string json = "{\"ok\":true,\"data\":{\"opened\":true,\"path\":\"" +
                               JsonEscape(dir) + "\"}}";
      respond(respond_ctx, 1, json.c_str());
    } else {
      const std::string json =
          "{\"ok\":false,\"error\":{\"code\":\"OPEN_FAILED\",\"message\":"
          "\"打开日志目录失败（explorer.exe 启动失败）\"}}";
      respond(respond_ctx, 1, json.c_str());
    }
    return 1;
  }

  // ---- 第一版：打开固定目录（不接受任何路径参数；配置目录 / 游戏根 .minecraft） ----
  if (p == "/xyl/open-config-dir" || p == "/xyl/open-game-dir") {
    const bool is_config = (p == "/xyl/open-config-dir");
    const std::string dir = is_config ? ConfigDirPath() : GameDirPath();
    const char* label = is_config ? "配置目录" : "游戏目录";
    if (dir.empty()) {
      RespondCommandError(respond, respond_ctx, "OPEN_FAILED",
                          std::string("无法确定") + label);
      return 1;
    }
    XY::OS::EnsureDir(dir);
    if (!StartExplorerForDir(dir)) {
      RespondCommandError(respond, respond_ctx, "OPEN_FAILED",
                          std::string("打开") + label +
                              "失败（explorer.exe 启动失败）");
      return 1;
    }
    RespondCommandOk(respond, respond_ctx,
                     "{\"opened\":true,\"path\":\"" + JsonEscape(dir) + "\"}");
    return 1;
  }

  if (p != "/xyl/launch") {
    return 0;  // 不是本处理器负责的命令
  }

  // 互斥闸门：必须在解析请求体之前抢，抢不到就直接拒。
  // exchange 是原子的"测试并置位"，两个并发请求只有一个能拿到 false。
  // 错误信封与 /xyl/settings/* 保持同一契约（status=1 + ok:false + error.code），
  // 页面 doLaunch 只读 json.ok，status=0 会把它变成 onFailure 的 Error 字符串。
  if (g_launching.exchange(true)) {
    const long long started = g_launch_started_ms.load();
    if (started > 0) {
      XY::Log::Write(XY::Log::kWarn, "launch",
                     ("拒绝重复启动请求：上一轮已进行 " +
                      std::to_string((MonotonicMs() - started) / 1000) + " 秒")
                         .c_str(),
                     false);
    }
    respond(respond_ctx, 1,
            "{\"ok\":false,\"error\":{\"code\":\"BUSY\",\"message\":\"正在准备/"
            "启动中，请等待当前流程结束\"}}");
    return 1;
  }

  // 标记本轮为 launch 任务（取消端点据此只影响 launch）；并清掉上一轮残留的取消标志。
  g_active_kind.store(kTaskLaunch);
  xyl::ResetDownloadCancel();

  const std::string req = (body != nullptr) ? body : "";
  std::string version = ExtractStringField(req, "version");
  std::string username = ExtractStringField(req, "username");
  std::string uuid = ExtractStringField(req, "uuid");
  std::string token = ExtractStringField(req, "accessToken");
  if (version.empty()) {
    version = "1.20.1";
  }
  // 安全：version 会用于拼版本缓存/落盘路径（LoadVersionJson），与 /xyl/install 一样
  // 拒绝路径穿越/非法字符；非法时释放共享闸门并回 BAD_REQUEST（不进入 accepted/后台线程）。
  if (!IsSafeVersionId(version)) {
    ReleaseLaunchGate();
    XY::Log::Write(XY::Log::kWarn, "launch",
                   ("启动请求 version 非法: " + version).c_str(), false);
    RespondCommandError(respond, respond_ctx, "BAD_REQUEST",
                        "version 非法（仅允许 1-64 位字母、数字与 . _ + -，不能含路径穿越）");
    return 1;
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

  // 一键进服可选参数：joinServer 非空时校验 host，joinPort 兼容数字/字符串（默认 25565）；
  // 参数非法回 BAD_REQUEST 并释放共享闸门，不进入启动流程。
  std::string join_host;
  int join_port = 25565;
  std::string join_error;
  if (!TryParseJoinRequest(req, join_host, join_port, join_error)) {
    ReleaseLaunchGate();
    XY::Log::Write(XY::Log::kWarn, "launch",
                   ("拒绝启动请求: " + join_error).c_str(), false);
    RespondCommandError(respond, respond_ctx, "BAD_REQUEST", join_error);
    return 1;
  }

  // 记下起点：只给 BUSY 分支的日志和排障用，不参与任何判定
  g_launch_started_ms.store(MonotonicMs());

  // 先回响应（页面不 await），再起后台线程做繁重工作。
  // version 来自请求体，是页面可控字符串，进 JSON 前同样过 JsonEscape。
  const std::string response =
      "{\"ok\":true,\"data\":{\"accepted\":true,\"version\":\"" +
      JsonEscape(version) + "\"}}";
  respond(respond_ctx, 1, response.c_str());

  // 线程起不来时（std::system_error：句柄/内存耗尽）worker 根本没执行，
  // ~LaunchGuard 不会被触发，必须在这里手动放闸，否则进程内再也启动不了。
  try {
    std::thread worker(RunLaunchWorker, version, username, uuid, token, join_host,
                       join_port);
    worker.detach();
  } catch (const std::exception& e) {
    ReleaseLaunchGate();
    XY::Log::Write(XY::Log::kError, "launch",
                   ("创建工作线程失败: " + std::string(e.what())).c_str(), true);
    xycef_push_log("__XYL_LAUNCH_FAILED__");
    return 1;
  }
  return 1;
}
