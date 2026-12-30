// xyl_resource_inject.cpp -- build helper: embed rc.zip into XYL.exe as RCDATA 101.
//
// Why: the runtime payload (~105 MB deflate zip) is too large to pass through rc.exe +
// link.exe comfortably; UpdateResourceW adds/replaces the resource in the linked exe
// directly. The resource is a real PE RCDATA resource (type 10, id 101), found by
// FindResourceW(MAKEINTRESOURCEW(101), MAKEINTRESOURCEW(10)) in bin_extractor.cpp.
//
// Usage:
//   xyl_resource_inject.exe <exe> <zip> [id] [type]    inject (defaults id=101, type=10)
//   xyl_resource_inject.exe --check <exe> [id] [type]  verify resource + print size
//
// Exit codes: 0 ok, 1 usage, 2 open/map failed, 3 BeginUpdateResource failed,
//             4 UpdateResource failed, 5 EndUpdateResource failed, 6 check failed.
// ASCII-only; ANSI Win32 APIs + main() (paths are the build tree, ASCII).
#include <windows.h>

#include <cstdio>
#include <cstdlib>
#include <cstring>

namespace {

int ParseInt(const char* s, int defv) {
  if (s == nullptr || *s == '\0') return defv;
  char* end = nullptr;
  long v = std::strtol(s, &end, 0);
  if (end == s || v <= 0 || v > 0xFFFF) return defv;
  return static_cast<int>(v);
}

void Usage() {
  std::fprintf(stderr,
               "usage: xyl_resource_inject <exe> <zip> [id] [type]\n"
               "       xyl_resource_inject --check <exe> [id] [type]\n");
}

int Check(const char* exe, int id, int type) {
  HMODULE mod = ::LoadLibraryExA(exe, nullptr, LOAD_LIBRARY_AS_DATAFILE);
  if (mod == nullptr) {
    std::fprintf(stderr, "[x] check: LoadLibraryEx(datafile) failed: %s (err=%lu)\n", exe, GetLastError());
    return 6;
  }
  HRSRC res = ::FindResourceA(mod, MAKEINTRESOURCEA(id), MAKEINTRESOURCEA(type));
  if (res == nullptr) {
    std::fprintf(stderr, "[x] check: RCDATA %d (type %d) not found in %s (err=%lu)\n", id, type, exe, GetLastError());
    ::FreeLibrary(mod);
    return 6;
  }
  DWORD size = ::SizeofResource(mod, res);
  HGLOBAL h = ::LoadResource(mod, res);
  const unsigned char* p = h != nullptr ? static_cast<const unsigned char*>(::LockResource(h)) : nullptr;
  const unsigned char b0 = (p != nullptr && size > 0) ? p[0] : 0;
  const unsigned char b1 = (p != nullptr && size > 1) ? p[1] : 0;
  const bool is_zip = (b0 == 'P' && b1 == 'K');
  std::printf("[%s] RCDATA %d (type %d) size=%lu first2=%02X%02X zip=%s\n",
              is_zip ? "+" : "x", id, type, static_cast<unsigned long>(size), b0, b1, is_zip ? "yes" : "no");
  ::FreeLibrary(mod);
  return is_zip ? 0 : 6;
}

}  // namespace

int main(int argc, char** argv) {
  if (argc >= 2 && std::strcmp(argv[1], "--check") == 0) {
    if (argc < 3) { Usage(); return 1; }
    const int id = ParseInt(argc > 3 ? argv[3] : nullptr, 101);
    const int type = ParseInt(argc > 4 ? argv[4] : nullptr, 10);
    return Check(argv[2], id, type);
  }
  if (argc < 3) { Usage(); return 1; }

  const char* exe = argv[1];
  const char* zip = argv[2];
  const int id = ParseInt(argc > 3 ? argv[3] : nullptr, 101);
  const int type = ParseInt(argc > 4 ? argv[4] : nullptr, 10);

  HANDLE hf = ::CreateFileA(zip, GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
  if (hf == INVALID_HANDLE_VALUE) {
    std::fprintf(stderr, "[x] inject: open %s failed (err=%lu)\n", zip, GetLastError());
    return 2;
  }
  LARGE_INTEGER size;
  if (!::GetFileSizeEx(hf, &size) || size.QuadPart <= 0 || size.QuadPart > 0x7FFFFFFFLL) {
    std::fprintf(stderr, "[x] inject: bad zip size: %s\n", zip);
    ::CloseHandle(hf);
    return 2;
  }
  HANDLE hm = ::CreateFileMappingA(hf, nullptr, PAGE_READONLY, 0, 0, nullptr);
  if (hm == nullptr) {
    std::fprintf(stderr, "[x] inject: CreateFileMapping failed (err=%lu)\n", GetLastError());
    ::CloseHandle(hf);
    return 2;
  }
  void* view = ::MapViewOfFile(hm, FILE_MAP_READ, 0, 0, 0);
  if (view == nullptr) {
    std::fprintf(stderr, "[x] inject: MapViewOfFile failed (err=%lu)\n", GetLastError());
    ::CloseHandle(hm);
    ::CloseHandle(hf);
    return 2;
  }

  HANDLE hupd = ::BeginUpdateResourceA(exe, FALSE);
  if (hupd == nullptr) {
    std::fprintf(stderr, "[x] inject: BeginUpdateResource failed: %s (err=%lu)\n", exe, GetLastError());
    ::UnmapViewOfFile(view);
    ::CloseHandle(hm);
    ::CloseHandle(hf);
    return 3;
  }
  BOOL ok = ::UpdateResourceA(hupd, MAKEINTRESOURCEA(type), MAKEINTRESOURCEA(id), 0, view, static_cast<DWORD>(size.QuadPart));
  if (!ok) {
    const DWORD err = ::GetLastError();
    std::fprintf(stderr, "[x] inject: UpdateResource failed (err=%lu)\n", err);
    ::EndUpdateResourceA(hupd, TRUE);
    ::UnmapViewOfFile(view);
    ::CloseHandle(hm);
    ::CloseHandle(hf);
    return 4;
  }
  if (!::EndUpdateResourceA(hupd, FALSE)) {
    const DWORD err = ::GetLastError();
    std::fprintf(stderr, "[x] inject: EndUpdateResource failed (err=%lu)\n", err);
    ::UnmapViewOfFile(view);
    ::CloseHandle(hm);
    ::CloseHandle(hf);
    return 5;
  }
  ::UnmapViewOfFile(view);
  ::CloseHandle(hm);
  ::CloseHandle(hf);
  std::printf("[+] injected RCDATA %d (type %d, %lld bytes) into %s\n", id, type, static_cast<long long>(size.QuadPart), exe);
  return 0;
}
