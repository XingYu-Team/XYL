// XYL · API.OS.dll —— 路径、编码、文件、MIME
#define XY_MODULE_OS
#define XYL_SHARED_BUILD

#include <cstdlib>
#include <cstring>
#include <string>
#include <vector>

#include <windows.h>

#include "xy_os.h"

namespace {

const wchar_t kXylData[] = L"XYLData";
const wchar_t kConfig[] = L"Config";
const wchar_t kBin[] = L"bin";
const wchar_t kWebUI[] = L"WebUI";
const wchar_t kTools[] = L"Tools";
const wchar_t kChromium[] = L"Chromium";
const wchar_t kChromiumLegacy[] = L"ChromiumData";  // 旧布局名：命中时 best-effort 改名为 Chromium

bool CopyUtf8To(const std::string& s, char* buf, size_t cap, size_t* out_len) {
  if (buf == nullptr || cap == 0) {
    return false;
  }
  if (s.size() + 1 > cap) {
    return false;
  }
  if (!s.empty()) {
    memcpy(buf, s.data(), s.size());
  }
  buf[s.size()] = '\0';
  if (out_len != nullptr) {
    *out_len = s.size();
  }
  return true;
}

bool EnsureDirWide(const std::wstring& path) {
  if (path.empty()) {
    return false;
  }
  const DWORD attr = GetFileAttributesW(path.c_str());
  if (attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_DIRECTORY) != 0) {
    return true;
  }
  const size_t pos = path.find_last_of(L"\\/");
  if (pos != std::wstring::npos && pos > 1) {
    EnsureDirWide(path.substr(0, pos));
  }
  if (CreateDirectoryW(path.c_str(), nullptr)) {
    return true;
  }
  return GetLastError() == ERROR_ALREADY_EXISTS;
}

std::wstring ExeDirWide() {
  std::vector<wchar_t> buf(4096, L'\0');
  const DWORD n = GetModuleFileNameW(nullptr, buf.data(),
                                     static_cast<DWORD>(buf.size()));
  if (n == 0 || static_cast<size_t>(n) >= buf.size()) {
    return L".";
  }
  std::wstring path(buf.data(), n);
  const size_t pos = path.find_last_of(L"\\/");
  if (pos == std::wstring::npos) {
    return L".";
  }
  return path.substr(0, pos);
}

std::wstring DataSubDirWide(const wchar_t* sub, bool create) {
  std::wstring path = ExeDirWide();
  path += L"\\";
  path += kXylData;
  path += L"\\";
  path += sub;
  if (create) {
    EnsureDirWide(path);
  }
  return path;
}

bool WideToUtf8Buf(const wchar_t* w, char* buf, size_t cap, size_t* out_len) {
  if (w == nullptr) {
    return false;
  }
  const int need = WideCharToMultiByte(CP_UTF8, 0, w, -1, nullptr, 0, nullptr,
                                      nullptr);
  if (need <= 1) {
    // 空串
    return CopyUtf8To(std::string(), buf, cap, out_len);
  }
  std::string tmp(static_cast<size_t>(need - 1), '\0');
  WideCharToMultiByte(CP_UTF8, 0, w, -1, &tmp[0], need, nullptr, nullptr);
  return CopyUtf8To(tmp, buf, cap, out_len);
}

}  // namespace

extern "C" {

bool xyos_init() { return true; }

void xyos_shutdown() {}

void xyos_free(void* p) { std::free(p); }

bool xyos_wide_to_utf8(const wchar_t* w, char* buf, size_t cap,
                       size_t* out_len) {
  return WideToUtf8Buf(w, buf, cap, out_len);
}

bool xyos_utf8_to_wide(const char* s, wchar_t* buf, size_t cap,
                       size_t* out_len) {
  if (s == nullptr || buf == nullptr || cap == 0) {
    return false;
  }
  const int need =
      MultiByteToWideChar(CP_UTF8, 0, s, -1, nullptr, 0);
  if (need <= 1) {
    buf[0] = L'\0';
    if (out_len != nullptr) {
      *out_len = 0;
    }
    return true;
  }
  if (static_cast<size_t>(need) > cap) {
    return false;
  }
  const int written = MultiByteToWideChar(CP_UTF8, 0, s, -1, buf,
                                          static_cast<int>(cap));
  if (written <= 0) {
    return false;
  }
  if (out_len != nullptr) {
    *out_len = static_cast<size_t>(written - 1);
  }
  return true;
}

bool xyos_exe_dir(char* buf, size_t cap, size_t* out_len) {
  return WideToUtf8Buf(ExeDirWide().c_str(), buf, cap, out_len);
}

bool xyos_config_dir(char* buf, size_t cap, size_t* out_len) {
  return WideToUtf8Buf(DataSubDirWide(kConfig, true).c_str(), buf, cap,
                       out_len);
}

bool xyos_chromium_data_dir(char* buf, size_t cap, size_t* out_len) {
  // 新布局：<exe>\XYLData\Chromium（CEF user-data-dir）。
  // best-effort 迁移：Chromium 不存在而旧的 ChromiumData 存在时，整体改名一次；
  // 改名失败（被占用/权限/跨卷等）不影响继续创建新目录，走"旧数据不迁移"的降级。
  const std::wstring new_path = DataSubDirWide(kChromium, false);
  const std::wstring old_path = DataSubDirWide(kChromiumLegacy, false);
  if (GetFileAttributesW(new_path.c_str()) == INVALID_FILE_ATTRIBUTES &&
      GetFileAttributesW(old_path.c_str()) != INVALID_FILE_ATTRIBUTES) {
    MoveFileExW(old_path.c_str(), new_path.c_str(), 0);
  }
  EnsureDirWide(new_path);
  return WideToUtf8Buf(new_path.c_str(), buf, cap, out_len);
}

bool xyos_bin_dir(char* buf, size_t cap, size_t* out_len) {
  return WideToUtf8Buf(DataSubDirWide(kBin, true).c_str(), buf, cap, out_len);
}

bool xyos_webui_dir(char* buf, size_t cap, size_t* out_len) {
  return WideToUtf8Buf(DataSubDirWide(kWebUI, true).c_str(), buf, cap, out_len);
}

bool xyos_tools_dir(char* buf, size_t cap, size_t* out_len) {
  return WideToUtf8Buf(DataSubDirWide(kTools, true).c_str(), buf, cap, out_len);
}

bool xyos_join(const char* a, const char* b, char* buf, size_t cap,
               size_t* out_len) {
  if (a == nullptr) {
    return false;
  }
  std::string out(a);
  if (!out.empty() && out.back() != '/' && out.back() != '\\') {
    out += '/';
  }
  if (b != nullptr) {
    size_t start = 0;
    const size_t n = strlen(b);
    if (n > 0 && (b[0] == '/' || b[0] == '\\')) {
      start = 1;
    }
    out.append(b + start, n - start);
  }
  return CopyUtf8To(out, buf, cap, out_len);
}

bool xyos_ensure_dir(const char* path) {
  if (path == nullptr) {
    return false;
  }
  const int need = MultiByteToWideChar(CP_UTF8, 0, path, -1, nullptr, 0);
  if (need <= 0) {
    return false;
  }
  std::wstring wide(static_cast<size_t>(need - 1), L'\0');
  MultiByteToWideChar(CP_UTF8, 0, path, -1, &wide[0], need);
  return EnsureDirWide(wide);
}

const char* xyos_mime_for_ext(const char* ext_lower) {
  if (ext_lower == nullptr) {
    return "application/octet-stream";
  }
  const std::string ext(ext_lower);
  if (ext == "html" || ext == "htm") return "text/html";
  if (ext == "css") return "text/css";
  if (ext == "js" || ext == "mjs") return "text/javascript";
  if (ext == "json") return "application/json";
  if (ext == "svg") return "image/svg+xml";
  if (ext == "png") return "image/png";
  if (ext == "jpg" || ext == "jpeg") return "image/jpeg";
  if (ext == "gif") return "image/gif";
  if (ext == "webp") return "image/webp";
  if (ext == "ico") return "image/x-icon";
  if (ext == "woff") return "font/woff";
  if (ext == "woff2") return "font/woff2";
  if (ext == "ttf") return "font/ttf";
  if (ext == "txt") return "text/plain";
  if (ext == "jar") return "application/java-archive";
  return "application/octet-stream";
}

bool xyos_read_file(const char* path, unsigned char** out_data,
                    size_t* out_len) {
  if (out_data == nullptr || out_len == nullptr) {
    return false;
  }
  *out_data = nullptr;
  *out_len = 0;
  if (path == nullptr) {
    return false;
  }
  const int need = MultiByteToWideChar(CP_UTF8, 0, path, -1, nullptr, 0);
  if (need <= 0) {
    return false;
  }
  std::wstring wide(static_cast<size_t>(need - 1), L'\0');
  MultiByteToWideChar(CP_UTF8, 0, path, -1, &wide[0], need);

  HANDLE h = CreateFileW(wide.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr,
                         OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
  if (h == INVALID_HANDLE_VALUE) {
    return false;
  }
  LARGE_INTEGER size = {};
  if (!GetFileSizeEx(h, &size) || size.QuadPart < 0) {
    CloseHandle(h);
    return false;
  }
  const size_t total = static_cast<size_t>(size.QuadPart);
  unsigned char* data =
      static_cast<unsigned char*>(std::malloc(total > 0 ? total : 1));
  if (data == nullptr) {
    CloseHandle(h);
    return false;
  }
  size_t done = 0;
  while (done < total) {
    DWORD chunk = 0;
    const DWORD want = static_cast<DWORD>(
        (total - done) > 0x100000u ? 0x100000u : (total - done));
    if (!ReadFile(h, data + done, want, &chunk, nullptr) || chunk == 0) {
      std::free(data);
      CloseHandle(h);
      return false;
    }
    done += static_cast<size_t>(chunk);
  }
  CloseHandle(h);
  *out_data = data;
  *out_len = total;
  return true;
}

bool xyos_write_file(const char* path, const void* data, size_t len) {
  if (path == nullptr || (data == nullptr && len > 0)) {
    return false;
  }
  const int need = MultiByteToWideChar(CP_UTF8, 0, path, -1, nullptr, 0);
  if (need <= 0) {
    return false;
  }
  std::wstring wide(static_cast<size_t>(need - 1), L'\0');
  MultiByteToWideChar(CP_UTF8, 0, path, -1, &wide[0], need);

  HANDLE h = CreateFileW(wide.c_str(), GENERIC_WRITE, 0, nullptr,
                         CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
  if (h == INVALID_HANDLE_VALUE) {
    return false;
  }
  bool ok = true;
  const unsigned char* p = static_cast<const unsigned char*>(data);
  size_t remain = len;
  while (remain > 0) {
    const DWORD chunk =
        static_cast<DWORD>(remain > 0x100000u ? 0x100000u : remain);
    DWORD written = 0;
    if (!WriteFile(h, p, chunk, &written, nullptr) || written != chunk) {
      ok = false;
      break;
    }
    p += chunk;
    remain -= chunk;
  }
  CloseHandle(h);
  return ok;
}

bool xyos_file_exists(const char* path) {
  if (path == nullptr) {
    return false;
  }
  const int need = MultiByteToWideChar(CP_UTF8, 0, path, -1, nullptr, 0);
  if (need <= 0) {
    return false;
  }
  std::wstring wide(static_cast<size_t>(need - 1), L'\0');
  MultiByteToWideChar(CP_UTF8, 0, path, -1, &wide[0], need);
  const DWORD attr = GetFileAttributesW(wide.c_str());
  return attr != INVALID_FILE_ATTRIBUTES &&
         (attr & FILE_ATTRIBUTE_DIRECTORY) == 0;
}

}  // extern "C"
