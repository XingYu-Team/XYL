#include "plugin_loader.h"

#include <windows.h>

#include <sstream>

#include "pk_log.h"
#include "pk_platform.h"
#include "pk_status.h"

namespace pkhost {

namespace {

std::string NumToText(int64_t v) {
  std::ostringstream os;
  os << v;
  return os.str();
}

std::string Win32Error(const char* what, uint32_t code) {
  std::string s = what;
  s += " failed: ";
  s += pk::LastErrorText(code);
  return s;
}

std::string ExportedAs(HMODULE mod, const char* name) {
  std::string s = "missing export '";
  s += name;
  s += "' in ";
  s += mod ? "module" : "NULL module";
  return s;
}

} /* namespace */

bool ParsePluginDescriptor(const std::string& text, std::map<std::string, std::string>* out) {
  if (!out) return false;
  out->clear();
  if (text.empty()) return false;
  const std::vector<std::string> parts = pk::SplitString(text, ';');
  for (size_t i = 0; i < parts.size(); ++i) {
    const std::string& part = parts[i];
    if (part.empty()) continue;
    const size_t eq = part.find('=');
    if (eq == std::string::npos) {
      (*out)[pk::LowerAscii(pk::Trim(part))] = std::string();
      continue;
    }
    (*out)[pk::LowerAscii(pk::Trim(part.substr(0, eq)))] = pk::Trim(part.substr(eq + 1));
  }
  return !out->empty();
}

PluginLoader::PluginLoader()
    : module_(NULL),
      apiVersion_(NULL),
      query_(NULL),
      load_(NULL),
      start_(NULL),
      stop_(NULL),
      unload_(NULL),
      rpc_(NULL),
      task_(NULL),
      event_(NULL) {}

PluginLoader::~PluginLoader() {
  std::string err;
  ReleaseModule(&err);
}

void PluginLoader::Reset() {
  apiVersion_ = NULL;
  query_ = NULL;
  load_ = NULL;
  start_ = NULL;
  stop_ = NULL;
  unload_ = NULL;
  rpc_ = NULL;
  task_ = NULL;
  event_ = NULL;
}

bool PluginLoader::Load(const std::string& dllPath, std::string* err) {
  if (module_) {
    if (err) *err = "module already loaded";
    return false;
  }
  path_ = dllPath;
  if (!pk::FileExists(dllPath)) {
    if (err) *err = "plugin dll not found: " + dllPath;
    return false;
  }

  const std::wstring wide = pk::WideFromUtf8(dllPath);

  /* A plugin DLL may depend on runtime DLLs that live NEXT TO pkhost.exe
   * (typically <host_exe_dir>\libcef.dll for the CEF plugin — but the host
   * itself stays CEF-agnostic, it only knows "plugin deps live beside me").
   * LOAD_WITH_ALTERED_SEARCH_PATH searches the *plugin's* directory first, so
   * without this the dependency resolution fails with ERROR_MOD_NOT_FOUND(126).
   * SetDllDirectoryW inserts <host_exe_dir> into the standard search path used
   * for the dependencies of every module loaded afterwards; it works on
   * Win7 SP1 without any hotfix (unlike LOAD_LIBRARY_SEARCH_* flags). */
  wchar_t hostExe[MAX_PATH * 4] = {0};
  DWORD hostLen = ::GetModuleFileNameW(NULL, hostExe, (DWORD)(sizeof(hostExe) / sizeof(hostExe[0])));
  if (hostLen > 0 && hostLen < sizeof(hostExe) / sizeof(hostExe[0])) {
    wchar_t* slash = wcsrchr(hostExe, L'\\');
    if (slash) {
      *slash = L'\0';
      if (::SetDllDirectoryW(hostExe)) {
        pk::LogD("依赖搜索路径已加入宿主目录: %ls", hostExe);
      }
    }
  }

  HMODULE mod = ::LoadLibraryExW(wide.c_str(), NULL, LOAD_WITH_ALTERED_SEARCH_PATH);
  if (!mod) {
    const uint32_t code = ::GetLastError();
    if (err) *err = Win32Error("LoadLibraryExW", code) + " [" + dllPath + "]";
    return false;
  }
  module_ = (void*)mod;
  pk::LogI("LoadLibraryExW 调用成功: %s (hmodule=0x%p)", dllPath.c_str(), (void*)mod);

  struct Entry {
    const char* name;
    FARPROC fn;
  };
  Entry required[6];
  required[0].name = "pkPluginApiVersion";
  required[1].name = "pkPluginQuery";
  required[2].name = "pkPluginLoad";
  required[3].name = "pkPluginStart";
  required[4].name = "pkPluginStop";
  required[5].name = "pkPluginUnload";
  for (size_t i = 0; i < 6; ++i) {
    required[i].fn = ::GetProcAddress(mod, required[i].name);
    if (!required[i].fn) {
      const uint32_t code = ::GetLastError();
      std::string msg = ExportedAs(mod, required[i].name);
      if (code) msg += " (" + pk::LastErrorText(code) + ")";
      pk::LogE("%s", msg.c_str());
      ReleaseModule(NULL);
      if (err) *err = msg;
      return false;
    }
  }
  apiVersion_ = (PkFnApiVersionV1)(void*)required[0].fn;
  query_ = (PkFnQueryV1)(void*)required[1].fn;
  load_ = (PkFnLifecycleV1)(void*)required[2].fn;
  start_ = (PkFnLifecycleV1)(void*)required[3].fn;
  stop_ = (PkFnLifecycleV1)(void*)required[4].fn;
  unload_ = (PkFnUnloadV1)(void*)required[5].fn;

  /* optional exports */
  rpc_ = (PkFnRpcDirectV1)(void*)::GetProcAddress(mod, "pkPluginRpc");
  task_ = (PkFnTaskV1)(void*)::GetProcAddress(mod, "pkPluginTask");
  event_ = (PkFnEventV1)(void*)::GetProcAddress(mod, "pkPluginEvent");
  pk::LogD("可选导出项: rpc=%s task=%s event=%s", rpc_ ? "yes" : "no",
           task_ ? "yes" : "no", event_ ? "yes" : "no");
  return true;
}

bool PluginLoader::CheckApiVersion(std::string* err) {
  if (!apiVersion_) {
    if (err) *err = "pkPluginApiVersion not resolved";
    return false;
  }
  const uint32_t v = apiVersion_();
  if (v != (uint32_t)PK_PLUGIN_API_VERSION) {
    if (err) {
      *err = "plugin api version mismatch: plugin=" + NumToText((int64_t)v) +
             " host=" + NumToText((int64_t)PK_PLUGIN_API_VERSION);
    }
    pk::LogE("插件 API 版本不匹配: 插件=%u 宿主=%u", (unsigned)v,
             (unsigned)PK_PLUGIN_API_VERSION);
    return false;
  }
  pk::LogI("插件 API 版本校验通过 (%u)", (unsigned)v);
  return true;
}

bool PluginLoader::Query(PkHostServicesV1* services, std::string* description,
                         std::string* err) {
  if (!query_) {
    if (err) *err = "pkPluginQuery not resolved";
    return false;
  }
  const char* desc = query_(services);
  if (!desc) {
    if (err) *err = "pkPluginQuery returned NULL";
    return false;
  }
  if (description) *description = desc;
  pk::LogI("插件描述串: %s", desc);
  return true;
}

bool PluginLoader::CallLoad(std::string* err) {
  if (!load_) {
    if (err) *err = "pkPluginLoad not resolved";
    return false;
  }
  const int32_t rc = load_();
  if (rc != PK_OK) {
    if (err) *err = "pkPluginLoad returned " + std::string(pk::StatusName(rc)) + " (" +
                    NumToText((int64_t)rc) + ")";
    pk::LogE("pkPluginLoad 调用失败 rc=%d", (int)rc);
    return false;
  }
  pk::LogI("pkPluginLoad 调用成功");
  return true;
}

bool PluginLoader::CallStart(std::string* err) {
  if (!start_) {
    if (err) *err = "pkPluginStart not resolved";
    return false;
  }
  const int32_t rc = start_();
  if (rc != PK_OK) {
    if (err) *err = "pkPluginStart returned " + std::string(pk::StatusName(rc)) + " (" +
                    NumToText((int64_t)rc) + ")";
    pk::LogE("pkPluginStart 调用失败 rc=%d", (int)rc);
    return false;
  }
  pk::LogI("pkPluginStart 调用成功");
  return true;
}

bool PluginLoader::CallStop(std::string* err) {
  if (!stop_) {
    if (err) *err = "pkPluginStop not resolved";
    return false;
  }
  const int32_t rc = stop_();
  if (rc != PK_OK) {
    if (err) *err = "pkPluginStop returned " + NumToText((int64_t)rc);
    pk::LogW("pkPluginStop 返回 rc=%d", (int)rc);
    return false;
  }
  pk::LogI("pkPluginStop 调用成功");
  return true;
}

bool PluginLoader::CallUnload(std::string* err) {
  if (!unload_) {
    if (err) *err = "pkPluginUnload not resolved";
    return false;
  }
  unload_();
  pk::LogI("pkPluginUnload 调用成功");
  return true;
}

void PluginLoader::ReleaseModule(std::string* err) {
  if (!module_) return;
  HMODULE mod = (HMODULE)module_;
  module_ = NULL;
  Reset();
  if (!::FreeLibrary(mod)) {
    const uint32_t code = ::GetLastError();
    if (err) *err = Win32Error("FreeLibrary", code);
    pk::LogW("FreeLibrary 调用失败: %s", pk::LastErrorText(code).c_str());
    return;
  }
  pk::LogI("FreeLibrary 调用成功");
}

int32_t PluginLoader::InvokeRpc(const char* method, const uint8_t* in, uint32_t inLen,
                               std::vector<uint8_t>* out) {
  if (out) out->clear();
  if (!rpc_) return PK_E_UNSUPPORTED;
  uint8_t* buf = NULL;
  uint32_t len = 0;
  const int32_t rc = rpc_(method, in, inLen, &buf, &len);
  if (buf) {
    if (out && len) out->assign(buf, buf + len);
    delete[] buf; /* host owns the buffer returned by pkPluginRpc */
  }
  return rc;
}

int32_t PluginLoader::InvokeTask(uint32_t taskId, const std::vector<uint8_t>& payload) {
  if (!task_) return PK_E_UNSUPPORTED;
  const uint8_t* p = payload.empty() ? NULL : &payload[0];
  return task_(taskId, p, (uint32_t)payload.size());
}

int32_t PluginLoader::InvokeEvent(const char* topic, const uint8_t* payload, uint32_t len) {
  if (!event_) return PK_E_UNSUPPORTED;
  return event_(topic, payload, len);
}

} /* namespace pkhost */
