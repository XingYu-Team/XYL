// xyl_plugin_command.cpp —— 当前 UI 插件管理页后端：列表 + 异步 job（load/unload/restart/call）。
// 契约（顶层信封）：
//   GET  /xyl/plugin/list
//        {"ok":true,"data":{"runtime":"started|stopped","plugins":[{"id","state","pid","version","restarts","uptimeMs"}]}}
//   POST /xyl/plugin/job {"op":"load|unload|restart|call","id","method","args"}
//        {"ok":true,"data":{"jobId":"..."}}；非法输入/未启动 → {"ok":false,"error":{"code","message"}}
//   POST /xyl/plugin/job/result {"jobId"}
//        pending {"ok":true,"data":{"done":false}}
//        done    {"ok":true,"data":{"done":true,"ok":true,"op","id","output"}}
//        failed  {"ok":true,"data":{"done":true,"ok":false,"op","id","error":{"code","message"}}}
//        未知/过期 job → 顶层 {"ok":false,"error":{"code":"NOT_FOUND","message"}}
// 线程模型：job 表由 g_jobs_mutex 保护；提交后启动 detached worker 执行 PkEmbed 操作（不阻塞 UI 线程）；
// job 完成后留在表内供轮询，finished 超过 TTL 后在下次 submit/result 时清理；表容量与并发数有上限。
#include "xyl_plugin_command.h"

#include <algorithm>
#include <cerrno>
#include <chrono>
#include <cstdint>
#include <cstdlib>
#include <map>
#include <mutex>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#include "../core/xy_core.h"
#include "../logger/xy_logger.h"
#include "xyl_plugin_host.h"

namespace {

const size_t kMaxStringField = 64 * 1024;
const size_t kMaxIdLength = 128;
const size_t kMaxMethodLength = 256;
const size_t kMaxArgsLength = 64 * 1024;
const size_t kMaxStoredJobs = 64;   // 含已完成未过期的 job
const int kMaxActiveJobs = 16;      // 同时执行中的 worker 上限
const auto kJobTtl = std::chrono::minutes(10);

std::string JsonEscape(const std::string& in) {
  static const char kHex[] = "0123456789abcdef";
  std::string out;
  out.reserve(in.size() + 8);
  for (size_t i = 0; i < in.size(); ++i) {
    const unsigned char c = static_cast<unsigned char>(in[i]);
    switch (c) {
      case '\\': out += "\\\\"; break;
      case '"': out += "\\\""; break;
      case '\b': out += "\\b"; break;
      case '\f': out += "\\f"; break;
      case '\n': out += "\\n"; break;
      case '\r': out += "\\r"; break;
      case '\t': out += "\\t"; break;
      default:
        if (c < 0x20) {
          out += "\\u00";
          out.push_back(kHex[(c >> 4) & 0x0F]);
          out.push_back(kHex[c & 0x0F]);
        } else {
          out.push_back(static_cast<char>(c));
        }
    }
  }
  return out;
}

void RespondOkData(XyCefRespondFn respond, void* ctx, const std::string& data_json) {
  const std::string json = "{\"ok\":true,\"data\":" + data_json + "}";
  respond(ctx, 1, json.c_str());
}

void RespondError(XyCefRespondFn respond, void* ctx, const char* code, const std::string& message) {
  const std::string json = "{\"ok\":false,\"error\":{\"code\":\"" + JsonEscape(code) +
                           "\",\"message\":\"" + JsonEscape(message) + "\"}}";
  respond(ctx, 1, json.c_str());
  const std::string log = std::string("插件命令失败: ") + code + " " + message;
  XY::Log::Warn("plugin", log.c_str());
}

struct JsonRootGuard {
  void* root = nullptr;
  ~JsonRootGuard() {
    if (root != nullptr) {
      xyjson_free(root);
    }
  }
};

bool ParseJsonObject(const std::string& body, JsonRootGuard& doc, std::string& error) {
  char err[256] = {};
  void* root = xyjson_parse(body.c_str(), err, sizeof(err));
  if (root == nullptr) {
    error = std::string("请求体不是合法 JSON：") + err;
    return false;
  }
  if (xyjson_type(root) != 5) {
    xyjson_free(root);
    error = "请求体必须是 JSON 对象";
    return false;
  }
  doc.root = root;
  return true;
}

// 读取字符串字段：required=true 时缺失即失败；present 表示字段确实存在。
bool ReadStringField(void* object, const char* key, bool required, std::string& out,
                     bool& present, std::string& error) {
  out.clear();
  present = false;
  void* node = xyjson_find(object, key);
  if (node == nullptr) {
    if (required) {
      error = std::string("缺少字段 ") + key;
      return false;
    }
    return true;
  }
  if (xyjson_type(node) != 3) {
    error = std::string("字段 ") + key + " 必须是字符串";
    return false;
  }
  std::vector<char> buf(kMaxStringField + 1, '\0');
  size_t len = 0;
  if (!xyjson_get_string(object, key, buf.data(), buf.size(), &len)) {
    error = std::string("字段 ") + key + " 过长或无法读取";
    return false;
  }
  if (len > kMaxStringField) {
    error = std::string("字段 ") + key + " 过长";
    return false;
  }
  out.assign(buf.data(), len);
  present = true;
  return true;
}

bool IsSafeToken(const std::string& s, size_t max_len) {
  if (s.empty() || s.size() > max_len) {
    return false;
  }
  for (size_t i = 0; i < s.size(); ++i) {
    const unsigned char c = static_cast<unsigned char>(s[i]);
    if (c < 0x20 || c == 0x7F) {
      return false;
    }
  }
  return true;
}

std::string TrimAscii(const std::string& s) {
  size_t b = 0;
  size_t e = s.size();
  while (b < e && (s[b] == ' ' || s[b] == '\t' || s[b] == '\r' || s[b] == '\n')) ++b;
  while (e > b && (s[e - 1] == ' ' || s[e - 1] == '\t' || s[e - 1] == '\r' || s[e - 1] == '\n')) --e;
  return s.substr(b, e - b);
}

long long ParseNonNegIntOrZero(const std::string& s) {
  if (s.empty()) {
    return 0;
  }
  errno = 0;
  char* end = nullptr;
  const long long v = std::strtoll(s.c_str(), &end, 10);
  if (errno != 0 || end == s.c_str() || *end != '\0' || v < 0) {
    return 0;
  }
  return v;
}

// 把 PkEmbedList 的扁平文本（每行 id=...;state=...;pid=...;version=...;restarts=...;uptimeMs=...）
// 转成 API 约定的插件对象数组。缺失/非法数值字段按 0 处理；无 id 的行跳过。
std::string BuildPluginListData(const std::string& flat, bool started) {
  std::string plugins = "[";
  if (started) {
    size_t pos = 0;
    while (pos <= flat.size()) {
      size_t nl = flat.find('\n', pos);
      std::string line = (nl == std::string::npos) ? flat.substr(pos) : flat.substr(pos, nl - pos);
      pos = (nl == std::string::npos) ? flat.size() + 1 : nl + 1;
      line = TrimAscii(line);
      if (line.empty()) {
        continue;
      }
      std::map<std::string, std::string> fields;
      size_t start = 0;
      while (start <= line.size()) {
        size_t semi = line.find(';', start);
        std::string part = (semi == std::string::npos) ? line.substr(start) : line.substr(start, semi - start);
        start = (semi == std::string::npos) ? line.size() + 1 : semi + 1;
        size_t eq = part.find('=');
        if (eq != std::string::npos) {
          fields[TrimAscii(part.substr(0, eq))] = part.substr(eq + 1);
        }
      }
      const auto get = [&fields](const char* key) -> std::string {
        std::map<std::string, std::string>::const_iterator it = fields.find(key);
        return it == fields.end() ? std::string() : it->second;
      };
      const std::string id = get("id");
      if (id.empty()) {
        continue;
      }
      const long long pid = ParseNonNegIntOrZero(get("pid"));
      const long long restarts = ParseNonNegIntOrZero(get("restarts"));
      const long long uptime_ms = ParseNonNegIntOrZero(get("uptimeMs"));
      if (plugins.size() > 1) {
        plugins += ",";
      }
      plugins += "{\"id\":\"" + JsonEscape(id) + "\",\"state\":\"" + JsonEscape(get("state")) +
                 "\",\"pid\":" + std::to_string(pid) + ",\"version\":\"" +
                 JsonEscape(get("version")) + "\",\"restarts\":" + std::to_string(restarts) +
                 ",\"uptimeMs\":" + std::to_string(uptime_ms) + "}";
    }
  }
  plugins += "]";
  return std::string("{\"runtime\":\"") + (started ? "started" : "stopped") +
         "\",\"plugins\":" + plugins + "}";
}

// ============================ 异步 job 表 ============================

struct Job {
  std::string op;
  std::string id;
  std::string method;
  std::string args;
  bool done = false;
  bool ok = false;
  std::string output;
  std::string error_code;
  std::string error_message;
  std::chrono::steady_clock::time_point finished;
};

std::mutex g_jobs_mutex;
std::map<std::string, Job> g_jobs;
uint64_t g_job_seq = 0;
int g_jobs_active = 0;

void PurgeExpiredJobsLocked(std::chrono::steady_clock::time_point now) {
  for (std::map<std::string, Job>::iterator it = g_jobs.begin(); it != g_jobs.end();) {
    if (it->second.done && now - it->second.finished >= kJobTtl) {
      it = g_jobs.erase(it);
    } else {
      ++it;
    }
  }
}

// 返回 false 时 *error 为可读原因（容量/并发上限）。
bool MakeRoomLocked(std::chrono::steady_clock::time_point now, std::string* error) {
  PurgeExpiredJobsLocked(now);
  if (g_jobs_active >= kMaxActiveJobs) {
    *error = "并发插件任务过多，请稍后重试";
    return false;
  }
  if (g_jobs.size() >= kMaxStoredJobs) {
    std::map<std::string, Job>::iterator oldest = g_jobs.end();
    for (std::map<std::string, Job>::iterator it = g_jobs.begin(); it != g_jobs.end(); ++it) {
      if (!it->second.done) {
        continue;
      }
      if (oldest == g_jobs.end() || it->second.finished < oldest->second.finished) {
        oldest = it;
      }
    }
    if (oldest == g_jobs.end()) {
      *error = "插件任务表已满，请等待现有任务完成";
      return false;
    }
    g_jobs.erase(oldest);
  }
  return true;
}

std::string ClassifyJobError(const std::string& err) {
  if (err.find("未启动") != std::string::npos) {
    return "PLUGIN_NOT_STARTED";
  }
  if (err.find("正在停止") != std::string::npos) {
    return "PLUGIN_STOPPING";
  }
  return "PLUGIN_ERROR";
}

void RunJob(const std::string& job_id) {
  std::string op;
  std::string id;
  std::string method;
  std::string args;
  {
    std::lock_guard<std::mutex> lock(g_jobs_mutex);
    std::map<std::string, Job>::iterator it = g_jobs.find(job_id);
    if (it == g_jobs.end()) {
      return;  // 不应发生：active job 不会被清理/淘汰
    }
    op = it->second.op;
    id = it->second.id;
    method = it->second.method;
    args = it->second.args;
  }

  bool ok = false;
  std::string output;
  std::string err;
  if (op == "load") {
    ok = xyl::plugin_host_load(id, &err);
  } else if (op == "unload") {
    ok = xyl::plugin_host_unload(id, &err);
  } else if (op == "restart") {
    ok = xyl::plugin_host_restart(id, &err);
  } else if (op == "call") {
    ok = xyl::plugin_host_call(id, method, args, &output, &err);
  } else {
    err = "未知操作: " + op;
  }

  std::string error_code;
  if (!ok) {
    error_code = ClassifyJobError(err);
    if (err.empty()) {
      err = "插件操作失败";
    }
  }

  {
    std::lock_guard<std::mutex> lock(g_jobs_mutex);
    std::map<std::string, Job>::iterator it = g_jobs.find(job_id);
    if (it != g_jobs.end()) {
      Job& job = it->second;
      job.done = true;
      job.ok = ok;
      job.output = output;
      job.error_code = error_code;
      job.error_message = err;
      job.finished = std::chrono::steady_clock::now();
    }
    if (g_jobs_active > 0) {
      --g_jobs_active;
    }
  }
  XY::Log::Writef("[plugin] job %s op=%s id=%s %s\n", job_id.c_str(), op.c_str(),
                  id.c_str(), ok ? "ok" : "failed");
}

void HandlePluginList(XyCefRespondFn respond, void* respond_ctx) {
  if (!xyl::plugin_host_is_started()) {
    RespondOkData(respond, respond_ctx, BuildPluginListData(std::string(), false));
    return;
  }
  std::string flat;
  std::string err;
  if (!xyl::plugin_host_list(&flat, &err)) {
    if (!xyl::plugin_host_is_started()) {
      RespondOkData(respond, respond_ctx, BuildPluginListData(std::string(), false));
      return;
    }
    RespondError(respond, respond_ctx, "PLUGIN_ERROR",
                 err.empty() ? "读取插件列表失败" : err);
    return;
  }
  RespondOkData(respond, respond_ctx, BuildPluginListData(flat, true));
}

void HandlePluginJobSubmit(const std::string& body, XyCefRespondFn respond, void* respond_ctx) {
  JsonRootGuard doc;
  std::string error;
  if (!ParseJsonObject(body, doc, error)) {
    RespondError(respond, respond_ctx, "BAD_REQUEST", error);
    return;
  }
  std::string op;
  std::string id;
  std::string method;
  std::string args;
  bool present = false;
  if (!ReadStringField(doc.root, "op", true, op, present, error) ||
      !ReadStringField(doc.root, "id", true, id, present, error) ||
      !ReadStringField(doc.root, "method", false, method, present, error) ||
      !ReadStringField(doc.root, "args", false, args, present, error)) {
    RespondError(respond, respond_ctx, "BAD_REQUEST", error);
    return;
  }
  if (op != "load" && op != "unload" && op != "restart" && op != "call") {
    RespondError(respond, respond_ctx, "BAD_REQUEST", "op 必须是 load|unload|restart|call");
    return;
  }
  if (!IsSafeToken(id, kMaxIdLength)) {
    RespondError(respond, respond_ctx, "BAD_REQUEST", "字段 id 为空、过长或含控制字符");
    return;
  }
  if (op == "call") {
    if (!IsSafeToken(method, kMaxMethodLength)) {
      RespondError(respond, respond_ctx, "BAD_REQUEST", "call 需要非空 method（且不含控制字符）");
      return;
    }
    if (args.size() > kMaxArgsLength || args.find('\0') != std::string::npos) {
      RespondError(respond, respond_ctx, "BAD_REQUEST", "字段 args 过长或含 NUL");
      return;
    }
  } else {
    // load/unload/restart 不使用 method/args；即使请求里带了也不传给运行时。
    method.clear();
    args.clear();
  }

  if (!xyl::plugin_host_is_started()) {
    RespondError(respond, respond_ctx, "PLUGIN_NOT_STARTED", "插件运行时未启动");
    return;
  }

  std::string job_id;
  std::string table_error;
  {
    std::lock_guard<std::mutex> lock(g_jobs_mutex);
    if (!MakeRoomLocked(std::chrono::steady_clock::now(), &table_error)) {
      job_id.clear();
    } else {
      job_id = "job-" + std::to_string(++g_job_seq);
      Job job;
      job.op = op;
      job.id = id;
      job.method = method;
      job.args = args;
      g_jobs.emplace(job_id, std::move(job));
      ++g_jobs_active;
    }
  }
  if (job_id.empty()) {
    RespondError(respond, respond_ctx, "TOO_MANY_JOBS",
                 table_error.empty() ? "插件任务过多，请稍后重试" : table_error);
    return;
  }

  try {
    std::thread([job_id]() { RunJob(job_id); }).detach();
  } catch (...) {
    {
      std::lock_guard<std::mutex> lock(g_jobs_mutex);
      g_jobs.erase(job_id);
      if (g_jobs_active > 0) {
        --g_jobs_active;
      }
    }
    RespondError(respond, respond_ctx, "INTERNAL", "无法创建插件任务工作线程");
    return;
  }
  RespondOkData(respond, respond_ctx, "{\"jobId\":\"" + JsonEscape(job_id) + "\"}");
}

void HandlePluginJobResult(const std::string& body, XyCefRespondFn respond, void* respond_ctx) {
  JsonRootGuard doc;
  std::string error;
  if (!ParseJsonObject(body, doc, error)) {
    RespondError(respond, respond_ctx, "BAD_REQUEST", error);
    return;
  }
  std::string job_id;
  bool present = false;
  if (!ReadStringField(doc.root, "jobId", true, job_id, present, error)) {
    RespondError(respond, respond_ctx, "BAD_REQUEST", error);
    return;
  }
  if (!IsSafeToken(job_id, kMaxIdLength)) {
    RespondError(respond, respond_ctx, "BAD_REQUEST", "字段 jobId 为空、过长或含控制字符");
    return;
  }

  enum class State { kNotFound, kPending, kDoneOk, kDoneFail };
  State state = State::kNotFound;
  Job snapshot;
  {
    std::lock_guard<std::mutex> lock(g_jobs_mutex);
    PurgeExpiredJobsLocked(std::chrono::steady_clock::now());
    std::map<std::string, Job>::const_iterator it = g_jobs.find(job_id);
    if (it != g_jobs.end()) {
      if (!it->second.done) {
        state = State::kPending;
      } else {
        snapshot = it->second;
        state = snapshot.ok ? State::kDoneOk : State::kDoneFail;
      }
    }
  }

  if (state == State::kNotFound) {
    RespondError(respond, respond_ctx, "NOT_FOUND", "插件任务不存在或已过期");
    return;
  }
  if (state == State::kPending) {
    RespondOkData(respond, respond_ctx, "{\"done\":false}");
    return;
  }

  std::string data = "{\"done\":true,\"ok\":";
  data += (state == State::kDoneOk) ? "true" : "false";
  data += ",\"op\":\"" + JsonEscape(snapshot.op) + "\",\"id\":\"" + JsonEscape(snapshot.id) + "\"";
  if (state == State::kDoneOk) {
    data += ",\"output\":\"" + JsonEscape(snapshot.output) + "\"";
  } else {
    data += ",\"error\":{\"code\":\"" +
            JsonEscape(snapshot.error_code.empty() ? "PLUGIN_ERROR" : snapshot.error_code) +
            "\",\"message\":\"" +
            JsonEscape(snapshot.error_message.empty() ? "插件操作失败" : snapshot.error_message) +
            "\"}";
  }
  data += "}";
  RespondOkData(respond, respond_ctx, data);
}

}  // namespace

extern "C" int xyl_plugin_command(const char* path, const char* body, void* user,
                                  XyCefRespondFn respond, void* respond_ctx) {
  (void)user;
  if (path == nullptr || respond == nullptr) {
    return 0;
  }
  const std::string p(path);
  if (p == "/xyl/plugin/list") {
    HandlePluginList(respond, respond_ctx);
    return 1;
  }
  if (p == "/xyl/plugin/job") {
    HandlePluginJobSubmit(body != nullptr ? body : "", respond, respond_ctx);
    return 1;
  }
  if (p == "/xyl/plugin/job/result") {
    HandlePluginJobResult(body != nullptr ? body : "", respond, respond_ctx);
    return 1;
  }
  return 0;  // 不是本模块负责的命令
}
