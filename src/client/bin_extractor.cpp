// bin_extractor.cpp —— XYL.exe 内嵌运行时（RCDATA 101 = rc.zip）安全解包到 XYLData\bin。
//
// 行为契约（见 bin_extractor.h）：
//   · <exe>\XYLData\bin 已存在（目录）→ 直接成功，不检查/不覆盖/不删除；
//   · 不存在 → 读取 XYL.exe 内嵌 rc.zip（标准 ZIP32，deflate 方法 8 / store 方法 0），
//     完整校验后流式解压到唯一临时目录 <XYLData>\.bin-extract-<pid>[-n]，
//     全部成功后原子改名为 bin；任何失败清理临时目录并保持原状（不出现半成品 bin）。
//   · 安全：校验 EOCD/中央目录/本地头偏移、条目数/单文件/总解压上限、CRC32 与解压大小；
//     拒绝路径穿越（..、绝对路径、盘符、':'、NUL、控制字符；反斜杠按分隔符规范化）、
//     Windows 保留设备名与尾随点/空格；只写目标根内；不修改 .minecraft/Config/WebUI 等。
//   · 并发：临时目录唯一；改名时若 bin 已被其他实例创建，则采用已存在的 bin 并清理自己的临时目录。
//   · 流式解压：固定 64KB 输出缓冲，不一次性分配整个解压结果（最大条目 libcef.dll ~195MB）。
#include "bin_extractor.h"
#include "bin_resource.h"

#include <windows.h>

#include <stdint.h>

#include <cstring>
#include <cwchar>
#include <exception>
#include <string>
#include <vector>

#if defined(__has_include)
#  if __has_include("zlib.h")
#    include "zlib.h"
#  else
#    include "../../third_party/zlib/zlib.h"
#  endif
#else
#  include "../../third_party/zlib/zlib.h"
#endif

namespace {

// ------------------------------ 限制常量 ------------------------------
const size_t kIoBuffer = 64 * 1024;                                // 流式读写块大小
const size_t kMaxEntryNameLen = 1024;                              // 单条目路径字面上限（字节）
const uint32_t kMaxEntries = 1024;                                 // 文件+目录条目数上限
const uint64_t kMaxSingleFile = 512ULL * 1024 * 1024;              // 单文件解压上限 512MiB
const uint64_t kMaxTotalUncompressed = 1024ULL * 1024 * 1024;      // 总解压体积上限 1GiB
const uint64_t kMaxZipSize = 1024ULL * 1024 * 1024;                // 内嵌 ZIP 资源体积上限 1GiB（防御异常资源）

const uint32_t kSigLocal = 0x04034b50u;
const uint32_t kSigCentral = 0x02014b50u;
const uint32_t kSigEocd = 0x06054b50u;

// ------------------------------ 基础工具 ------------------------------
uint16_t ReadU16(const unsigned char* p) {
  return static_cast<uint16_t>(static_cast<uint16_t>(p[0]) |
                               (static_cast<uint16_t>(p[1]) << 8));
}

uint32_t ReadU32(const unsigned char* p) {
  return static_cast<uint32_t>(p[0]) | (static_cast<uint32_t>(p[1]) << 8) |
         (static_cast<uint32_t>(p[2]) << 16) | (static_cast<uint32_t>(p[3]) << 24);
}

std::wstring JoinPathW(const std::wstring& dir, const std::wstring& name) {
  if (dir.empty()) return name;
  if (dir.back() == L'\\' || dir.back() == L'/') return dir + name;
  return dir + L"\\" + name;
}

std::wstring FormatWin32Error(DWORD code) {
  wchar_t* buf = nullptr;
  const DWORD n = ::FormatMessageW(
      FORMAT_MESSAGE_ALLOCATE_BUFFER | FORMAT_MESSAGE_FROM_SYSTEM |
          FORMAT_MESSAGE_IGNORE_INSERTS,
      nullptr, code, 0, reinterpret_cast<LPWSTR>(&buf), 0, nullptr);
  std::wstring out;
  if (n > 0 && buf != nullptr) {
    out.assign(buf, n);
    while (!out.empty() &&
           (out.back() == L'\n' || out.back() == L'\r' || out.back() == L' ')) {
      out.pop_back();
    }
    ::LocalFree(buf);
  }
  if (out.empty()) out = L"Win32 错误 " + std::to_wstring(static_cast<unsigned long>(code));
  return out;
}

bool IsReservedDeviceName(const std::string& part) {
  std::string base = part;
  const size_t dot = base.find('.');
  if (dot != std::string::npos) base = base.substr(0, dot);
  while (!base.empty() && base.back() == ' ') base.pop_back();
  for (char& c : base) {
    if (c >= 'a' && c <= 'z') c = static_cast<char>(c - 'a' + 'A');
  }
  if (base == "CON" || base == "PRN" || base == "AUX" || base == "NUL") return true;
  if (base.size() == 4 && (base.compare(0, 3, "COM") == 0 || base.compare(0, 3, "LPT") == 0)) {
    const char d = base[3];
    if (d >= '1' && d <= '9') return true;
  }
  return false;
}

// ZIP 条目名安全校验：拒绝穿越/绝对路径/盘符/冒号/NUL/控制字符；反斜杠规范化为分隔符。
// 成功时 rel 为相对目标根的宽字符路径（以 '\\' 分隔的已验证路径段），is_dir 表示目录条目。
bool NormalizeZipName(const std::string& raw, bool& is_dir, std::wstring& rel,
                      std::wstring& error) {
  is_dir = false;
  rel.clear();
  if (raw.empty()) {
    error = L"ZIP 条目名为空";
    return false;
  }
  if (raw.size() > kMaxEntryNameLen) {
    error = L"ZIP 条目名过长（超过 1024 字节）";
    return false;
  }

  std::string norm;
  norm.reserve(raw.size());
  for (size_t i = 0; i < raw.size(); ++i) {
    const unsigned char c = static_cast<unsigned char>(raw[i]);
    if (c == 0) {
      error = L"ZIP 条目名含 NUL 字符";
      return false;
    }
    if (c < 0x20 || c == 0x7F) {
      error = L"ZIP 条目名含控制字符";
      return false;
    }
    if (c == ':') {
      error = L"ZIP 条目名含 ':'（禁止盘符/ADS）";
      return false;
    }
    norm.push_back(c == '\\' ? '/' : static_cast<char>(c));
  }
  if (!norm.empty() && norm.back() == '/') {
    is_dir = true;
    while (!norm.empty() && norm.back() == '/') norm.pop_back();
  }
  if (norm.empty()) {
    error = L"ZIP 条目名为空";
    return false;
  }
  if (norm[0] == '/') {
    error = L"ZIP 条目为绝对路径";
    return false;
  }

  std::vector<std::string> parts;
  size_t start = 0;
  while (start <= norm.size()) {
    const size_t slash = norm.find('/', start);
    const std::string part =
        slash == std::string::npos ? norm.substr(start) : norm.substr(start, slash - start);
    if (part.empty()) {
      error = L"ZIP 条目路径含空路径段";
      return false;
    }
    if (part == "." || part == "..") {
      error = L"ZIP 条目含 . 或 .. 路径穿越";
      return false;
    }
    if (part.size() > 255) {
      error = L"ZIP 条目路径段过长";
      return false;
    }
    if (part.back() == '.' || part.back() == ' ') {
      error = L"ZIP 条目路径段以点或空格结尾（Windows 会裁剪，拒绝）";
      return false;
    }
    if (IsReservedDeviceName(part)) {
      error = L"ZIP 条目路径含 Windows 保留设备名";
      return false;
    }
    parts.push_back(part);
    if (slash == std::string::npos) break;
    start = slash + 1;
  }

  std::wstring wrel;
  wrel.reserve(norm.size());
  for (size_t i = 0; i < parts.size(); ++i) {
    const int need = ::MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS,
                                           parts[i].c_str(),
                                           static_cast<int>(parts[i].size()), nullptr, 0);
    if (need <= 0) {
      error = L"ZIP 条目名不是合法 UTF-8";
      return false;
    }
    std::wstring wp(static_cast<size_t>(need), L'\0');
    ::MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, parts[i].c_str(),
                          static_cast<int>(parts[i].size()), &wp[0], need);
    if (i > 0) wrel += L"\\";
    wrel += wp;
  }
  if (wrel.size() > 1024) {
    error = L"ZIP 条目相对路径过长";
    return false;
  }
  rel = wrel;
  return true;
}

// 递归创建目录（父目录不存在时逐级创建）；已存在且为目录视为成功。
bool EnsureDirW(const std::wstring& path, std::wstring& error) {
  if (path.empty()) {
    error = L"目录路径为空";
    return false;
  }
  DWORD attr = ::GetFileAttributesW(path.c_str());
  if (attr != INVALID_FILE_ATTRIBUTES) {
    if ((attr & FILE_ATTRIBUTE_DIRECTORY) != 0) return true;
    error = L"路径已存在但不是目录: " + path;
    return false;
  }
  const size_t pos = path.find_last_of(L"\\/");
  if (pos != std::wstring::npos && pos > 0) {
    const std::wstring parent = path.substr(0, pos);
    if (!(parent.size() == 2 && parent[1] == L':')) {
      if (!EnsureDirW(parent, error)) return false;
    }
  }
  if (::CreateDirectoryW(path.c_str(), nullptr)) return true;
  const DWORD err = ::GetLastError();
  if (err == ERROR_ALREADY_EXISTS) {
    attr = ::GetFileAttributesW(path.c_str());
    if (attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_DIRECTORY) != 0) {
      return true;
    }
  }
  error = L"无法创建目录: " + path + L"（" + FormatWin32Error(err) + L"）";
  return false;
}

// 只用于清理本进程创建的临时目录（不在其上跟随重解析点）。
void RemoveTreeW(const std::wstring& dir) {
  if (dir.empty()) return;
  WIN32_FIND_DATAW fd = {};
  const std::wstring pattern = JoinPathW(dir, L"*");
  HANDLE h = ::FindFirstFileW(pattern.c_str(), &fd);
  if (h != INVALID_HANDLE_VALUE) {
    do {
      if (::wcscmp(fd.cFileName, L".") == 0 || ::wcscmp(fd.cFileName, L"..") == 0) {
        continue;
      }
      const std::wstring child = JoinPathW(dir, fd.cFileName);
      if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0) {
        if ((fd.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0) {
          ::RemoveDirectoryW(child.c_str());
        } else {
          RemoveTreeW(child);
        }
      } else {
        ::SetFileAttributesW(child.c_str(), FILE_ATTRIBUTE_NORMAL);
        ::DeleteFileW(child.c_str());
      }
    } while (::FindNextFileW(h, &fd));
    ::FindClose(h);
  }
  ::RemoveDirectoryW(dir.c_str());
}

struct TempDirGuard {
  std::wstring path;
  ~TempDirGuard() {
    if (!path.empty()) RemoveTreeW(path);
  }
};

// 仅当 XYLData 是本次新建的，失败清理后若仍为空则一并移除（恢复原状）；非空时 RemoveDirectoryW 会安全失败。
struct EmptyOnlyDirGuard {
  std::wstring path;
  ~EmptyOnlyDirGuard() {
    if (!path.empty()) ::RemoveDirectoryW(path.c_str());
  }
};

bool WriteAll(HANDLE file, const unsigned char* p, size_t n, std::wstring& error) {
  size_t done = 0;
  while (done < n) {
    const size_t left = n - done;
    const DWORD chunk = static_cast<DWORD>(left > 0x100000u ? 0x100000u : left);
    DWORD written = 0;
    if (!::WriteFile(file, p + done, chunk, &written, nullptr) || written == 0) {
      error = L"写入文件失败（" + FormatWin32Error(::GetLastError()) + L"）";
      return false;
    }
    done += static_cast<size_t>(written);
  }
  return true;
}

// ------------------------------ ZIP 解析 ------------------------------
struct ZipEntry {
  std::wstring rel_path;          // 已校验的相对路径（'\\' 分隔）
  bool is_dir = false;
  uint16_t method = 0;
  uint32_t crc = 0;
  uint64_t comp_size = 0;
  uint64_t uncomp_size = 0;
  uint64_t data_offset = 0;       // 数据起点（相对 ZIP 数据开头）
};

// 校验 EOCD / 中央目录 / 本地头并收集条目；任何结构非法/超限/路径不安全都返回 false。
bool ParseZip(const unsigned char* data, size_t size, std::vector<ZipEntry>& entries,
              std::wstring& error) {
  entries.clear();
  if (data == nullptr || size < 22) {
    error = L"内嵌 ZIP 过小/无效（缺少 EOCD）";
    return false;
  }
  if (size > kMaxZipSize) {
    error = L"内嵌 ZIP 资源体积超过上限（1GiB）";
    return false;
  }

  // 1) 定位 EOCD（从末尾向前最多扫描 22 + 65535 字节；要求注释长度与文件末尾严格吻合）。
  const size_t max_comment = 65535;
  const size_t scan_len = size < (22 + max_comment) ? size : (22 + max_comment);
  const size_t scan_start = size - scan_len;
  size_t eocd_pos = 0;
  bool found = false;
  for (size_t p = size - 22;; --p) {
    if (ReadU32(data + p) == kSigEocd) {
      const uint16_t comment_len = ReadU16(data + p + 20);
      if (p + 22 + static_cast<size_t>(comment_len) == size) {
        eocd_pos = p;
        found = true;
        break;
      }
    }
    if (p == scan_start) break;
  }
  if (!found) {
    error = L"内嵌 ZIP 缺少有效的 EOCD（文件损坏或被截断）";
    return false;
  }

  const uint16_t disk = ReadU16(data + eocd_pos + 4);
  const uint16_t cd_disk = ReadU16(data + eocd_pos + 6);
  const uint16_t entries_disk = ReadU16(data + eocd_pos + 8);
  const uint16_t entries_total = ReadU16(data + eocd_pos + 10);
  const uint32_t cd_size32 = ReadU32(data + eocd_pos + 12);
  const uint32_t cd_offset32 = ReadU32(data + eocd_pos + 16);
  if (disk != 0 || cd_disk != 0 || entries_disk != entries_total) {
    error = L"不支持分卷 ZIP";
    return false;
  }
  if (entries_total == 0) {
    error = L"内嵌 ZIP 不含任何条目";
    return false;
  }
  if (entries_total == 0xFFFF || cd_size32 == 0xFFFFFFFFu || cd_offset32 == 0xFFFFFFFFu) {
    error = L"不支持 ZIP64（请由构建脚本生成标准 ZIP32）";
    return false;
  }
  if (entries_total > kMaxEntries) {
    error = L"ZIP 条目数超过上限（" + std::to_wstring(entries_total) + L" > " +
            std::to_wstring(kMaxEntries) + L"）";
    return false;
  }
  const uint64_t cd_offset = cd_offset32;
  const uint64_t cd_size = cd_size32;
  if (cd_offset > eocd_pos || cd_size > eocd_pos - cd_offset) {
    error = L"ZIP 中央目录越界";
    return false;
  }
  const size_t cd_end = static_cast<size_t>(cd_offset + cd_size);
  size_t pos = static_cast<size_t>(cd_offset);
  uint64_t total_uncompressed = 0;

  for (uint32_t index = 0; index < entries_total; ++index) {
    if (pos + 46 > cd_end) {
      error = L"ZIP 中央目录条目越界";
      return false;
    }
    const unsigned char* c = data + pos;
    if (ReadU32(c) != kSigCentral) {
      error = L"ZIP 中央目录签名非法";
      return false;
    }
    const uint16_t flags = ReadU16(c + 8);
    const uint16_t method = ReadU16(c + 10);
    const uint32_t crc = ReadU32(c + 16);
    const uint32_t comp32 = ReadU32(c + 20);
    const uint32_t uncomp32 = ReadU32(c + 24);
    const uint16_t name_len = ReadU16(c + 28);
    const uint16_t extra_len = ReadU16(c + 30);
    const uint16_t comment_len = ReadU16(c + 32);
    const uint16_t disk_start = ReadU16(c + 34);
    const uint32_t local_off32 = ReadU32(c + 42);

    const uint64_t entry_span = static_cast<uint64_t>(46) + name_len + extra_len + comment_len;
    if (entry_span > cd_end - pos) {
      error = L"ZIP 中央目录条目超界";
      return false;
    }
    if (disk_start != 0) {
      error = L"不支持分卷 ZIP 条目";
      return false;
    }
    if ((flags & 0x0001u) != 0) {
      error = L"不支持加密 ZIP 条目";
      return false;
    }
    if (method != 0 && method != 8) {
      error = L"不支持的 ZIP 压缩方法: " + std::to_wstring(method);
      return false;
    }
    if (comp32 == 0xFFFFFFFFu || uncomp32 == 0xFFFFFFFFu || local_off32 == 0xFFFFFFFFu) {
      error = L"不支持 ZIP64 条目";
      return false;
    }
    if (name_len == 0) {
      error = L"ZIP 条目名为空";
      return false;
    }

    const std::string raw_name(reinterpret_cast<const char*>(c + 46), name_len);
    bool is_dir = false;
    std::wstring rel;
    if (!NormalizeZipName(raw_name, is_dir, rel, error)) {
      error = L"ZIP 条目名非法: " + error;
      return false;
    }

    const uint64_t comp_size = comp32;
    const uint64_t uncomp_size = uncomp32;
    if (is_dir) {
      if (comp_size != 0 || uncomp_size != 0) {
        error = L"ZIP 目录条目带数据: " + rel;
        return false;
      }
    } else {
      if (uncomp_size > kMaxSingleFile) {
        error = L"ZIP 单文件解压体积超过上限（512MiB）: " + rel;
        return false;
      }
      if (uncomp_size > kMaxTotalUncompressed - total_uncompressed) {
        error = L"ZIP 总解压体积超过上限（1GiB）";
        return false;
      }
      total_uncompressed += uncomp_size;
      if (method == 0 && comp_size != uncomp_size) {
        error = L"store 条目压缩/解压大小不一致: " + rel;
        return false;
      }
    }

    // 2) 本地头：签名、方法、文件名与中央目录一致，数据区不越过中央目录。
    const uint64_t local_off = local_off32;
    if (local_off > cd_offset || 30 > cd_offset - local_off) {
      error = L"ZIP 本地头偏移越界";
      return false;
    }
    const unsigned char* l = data + static_cast<size_t>(local_off);
    if (ReadU32(l) != kSigLocal) {
      error = L"ZIP 本地头签名非法: " + rel;
      return false;
    }
    const uint16_t l_flags = ReadU16(l + 6);
    const uint16_t l_method = ReadU16(l + 8);
    const uint16_t l_name_len = ReadU16(l + 26);
    const uint16_t l_extra_len = ReadU16(l + 28);
    if ((l_flags & 0x0001u) != 0) {
      error = L"不支持加密 ZIP 条目";
      return false;
    }
    if (l_method != method) {
      error = L"ZIP 本地头与中央目录压缩方法不一致: " + rel;
      return false;
    }
    if (l_name_len != name_len) {
      error = L"ZIP 本地头与中央目录文件名长度不一致: " + rel;
      return false;
    }
    const uint64_t data_off = local_off + 30 + l_name_len + l_extra_len;
    if (data_off > cd_offset || comp_size > cd_offset - data_off) {
      error = L"ZIP 条目数据越界: " + rel;
      return false;
    }
    if (std::memcmp(l + 30, raw_name.data(), name_len) != 0) {
      error = L"ZIP 本地头与中央目录文件名不一致: " + rel;
      return false;
    }

    ZipEntry e;
    e.rel_path = rel;
    e.is_dir = is_dir;
    e.method = method;
    e.crc = crc;
    e.comp_size = comp_size;
    e.uncomp_size = uncomp_size;
    e.data_offset = data_off;
    entries.push_back(e);

    pos += static_cast<size_t>(entry_span);
  }
  if (pos != cd_end) {
    error = L"ZIP 中央目录末尾存在多余数据";
    return false;
  }
  return true;
}

// ------------------------------ 单条目解压 ------------------------------
bool ExtractEntry(const unsigned char* data, const ZipEntry& e, const std::wstring& temp_root,
                  std::wstring& error) {
  const std::wstring full = JoinPathW(temp_root, e.rel_path);
  if (e.is_dir) {
    return EnsureDirW(full, error);
  }
  const size_t slash = full.find_last_of(L"\\");
  if (slash != std::wstring::npos) {
    const std::wstring parent = full.substr(0, slash);
    if (!EnsureDirW(parent, error)) return false;
  }

  HANDLE file = ::CreateFileW(full.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW,
                              FILE_ATTRIBUTE_NORMAL, nullptr);
  if (file == INVALID_HANDLE_VALUE) {
    error = L"无法创建运行时文件: " + full + L"（" + FormatWin32Error(::GetLastError()) + L"）";
    return false;
  }

  bool ok = false;
  std::wstring inner;
  if (e.method == 0) {
    // store：压缩数据即原始字节；按 64KB 流式写出并累计 CRC32。
    uLong crc = crc32(0L, Z_NULL, 0);
    size_t remain = static_cast<size_t>(e.uncomp_size);
    const unsigned char* p = data + static_cast<size_t>(e.data_offset);
    ok = true;
    while (remain > 0) {
      const size_t chunk = remain > kIoBuffer ? kIoBuffer : remain;
      if (!WriteAll(file, p, chunk, inner)) {
        ok = false;
        break;
      }
      crc = crc32(crc, p, static_cast<uInt>(chunk));
      p += chunk;
      remain -= chunk;
    }
    if (ok && static_cast<uint32_t>(crc) != e.crc) {
      inner = L"CRC32 校验失败";
      ok = false;
    }
  } else {
    // deflate：raw inflate（inflateInit2(-MAX_WBITS)），固定缓冲流式写盘，不整块分配解压结果。
    if (e.comp_size == 0) {
      inner = L"deflate 条目压缩数据为空";
    } else {
      z_stream zs = {};
      const int init = inflateInit2(&zs, -MAX_WBITS);
      if (init != Z_OK) {
        inner = L"zlib inflateInit2 失败（code=" + std::to_wstring(init) + L"）";
      } else {
        zs.next_in = const_cast<Bytef*>(data + static_cast<size_t>(e.data_offset));
        zs.avail_in = static_cast<uInt>(e.comp_size);
        std::vector<unsigned char> out(kIoBuffer);
        uLong crc = crc32(0L, Z_NULL, 0);
        uint64_t total = 0;
        bool stream_end = false;
        bool failed = false;
        for (;;) {
          zs.next_out = out.data();
          zs.avail_out = static_cast<uInt>(out.size());
          const int ret = inflate(&zs, Z_NO_FLUSH);
          if (ret != Z_OK && ret != Z_STREAM_END) {
            inner = L"zlib inflate 失败（code=" + std::to_wstring(ret) + L"）";
            failed = true;
            break;
          }
          const size_t have = out.size() - static_cast<size_t>(zs.avail_out);
          if (have > 0) {
            if (total + have > e.uncomp_size) {
              inner = L"解压数据超过声明大小";
              failed = true;
              break;
            }
            if (!WriteAll(file, out.data(), have, inner)) {
              failed = true;
              break;
            }
            crc = crc32(crc, out.data(), static_cast<uInt>(have));
            total += have;
          }
          if (ret == Z_STREAM_END) {
            stream_end = true;
            break;
          }
          if (have == 0 && zs.avail_in == 0) {
            inner = L"deflate 压缩数据不完整";
            failed = true;
            break;
          }
        }
        const uInt leftover = zs.avail_in;
        inflateEnd(&zs);
        if (!failed && stream_end) {
          if (total != e.uncomp_size) {
            inner = L"解压大小与声明不一致（" + std::to_wstring(total) + L" != " +
                    std::to_wstring(e.uncomp_size) + L"）";
          } else if (leftover != 0) {
            inner = L"deflate 压缩数据末尾有多余字节";
          } else if (static_cast<uint32_t>(crc) != e.crc) {
            inner = L"CRC32 校验失败";
          } else {
            ok = true;
          }
        }
      }
    }
  }

  ::CloseHandle(file);
  if (!ok) {
    error = L"解压文件失败（" + e.rel_path + L"）：" +
            (inner.empty() ? std::wstring(L"未知错误") : inner);
    return false;
  }
  return true;
}

}  // namespace

bool EnsureEmbeddedBin(const std::wstring& exe_dir, std::wstring& error) {
  error.clear();
  try {
    if (exe_dir.empty()) {
      error = L"无法确定 XYL.exe 所在目录";
      return false;
    }
    std::wstring base = exe_dir;
    while (base.size() > 3 && (base.back() == L'\\' || base.back() == L'/')) {
      base.pop_back();
    }
    const std::wstring xyl_data = JoinPathW(base, L"XYLData");
    const std::wstring bin_path = JoinPathW(xyl_data, L"bin");

    // 已存在 bin 目录 → 直接继续（不检查内容、不覆盖、不删除）。
    const DWORD bin_attr = ::GetFileAttributesW(bin_path.c_str());
    if (bin_attr != INVALID_FILE_ATTRIBUTES) {
      if ((bin_attr & FILE_ATTRIBUTE_DIRECTORY) != 0) return true;
      error = L"XYLData\\bin 已存在但不是目录：" + bin_path;
      return false;
    }

    // 读取 XYL.exe 内嵌资源（RCDATA 101）。
    HMODULE self = ::GetModuleHandleW(nullptr);
    if (self == nullptr) {
      error = L"无法获取当前进程模块句柄";
      return false;
    }
    HRSRC res = ::FindResourceW(self, MAKEINTRESOURCEW(XYL_BIN_RESOURCE_ID),
                                MAKEINTRESOURCEW(XYL_BIN_RESOURCE_TYPE));
    if (res == nullptr) {
      error = L"XYL.exe 缺少内嵌运行时资源（RCDATA " +
              std::to_wstring(XYL_BIN_RESOURCE_ID) + L"）；请使用完整的发布包。";
      return false;
    }
    const DWORD res_size = ::SizeofResource(self, res);
    HGLOBAL res_handle = ::LoadResource(self, res);
    const void* res_ptr = res_handle != nullptr ? ::LockResource(res_handle) : nullptr;
    if (res_ptr == nullptr || res_size == 0) {
      error = L"无法读取内嵌运行时资源（RCDATA " +
              std::to_wstring(XYL_BIN_RESOURCE_ID) + L"）。";
      return false;
    }
    const unsigned char* zip = static_cast<const unsigned char*>(res_ptr);
    const size_t zip_size = static_cast<size_t>(res_size);

    // 完整解析与校验（路径/头/大小上限/本地头）；通过后才创建临时目录。
    std::vector<ZipEntry> entries;
    if (!ParseZip(zip, zip_size, entries, error)) {
      error = L"内嵌运行时 ZIP 校验失败：" + error;
      return false;
    }

    const bool xyl_data_existed =
        ::GetFileAttributesW(xyl_data.c_str()) != INVALID_FILE_ATTRIBUTES;
    if (!EnsureDirW(xyl_data, error)) return false;
    EmptyOnlyDirGuard data_dir_guard;
    if (!xyl_data_existed) data_dir_guard.path = xyl_data;

    // 唯一临时目录：<XYLData>\.bin-extract-<pid>[-n]；已存在则换后缀，绝不复用/删除别人的目录。
    const DWORD pid = ::GetCurrentProcessId();
    std::wstring temp_root;
    std::wstring create_error;
    for (int attempt = 0; attempt < 8; ++attempt) {
      std::wstring name = L".bin-extract-" + std::to_wstring(pid);
      if (attempt > 0) name += L"-" + std::to_wstring(attempt);
      const std::wstring cand = JoinPathW(xyl_data, name);
      if (::CreateDirectoryW(cand.c_str(), nullptr)) {
        temp_root = cand;
        break;
      }
      const DWORD err = ::GetLastError();
      if (err == ERROR_ALREADY_EXISTS) continue;
      create_error = FormatWin32Error(err);
      break;
    }
    if (temp_root.empty()) {
      error = L"无法创建临时解包目录（" +
              (create_error.empty() ? std::wstring(L"目录名冲突") : create_error) + L"）";
      return false;
    }
    TempDirGuard temp_guard;
    temp_guard.path = temp_root;

    // 创建临时目录后再次检查：若 bin 已被其他实例建好，直接采用它（guard 清理临时目录）。
    {
      const DWORD now = ::GetFileAttributesW(bin_path.c_str());
      if (now != INVALID_FILE_ATTRIBUTES && (now & FILE_ATTRIBUTE_DIRECTORY) != 0) {
        return true;
      }
    }

    // 流式解压全部条目。
    for (size_t i = 0; i < entries.size(); ++i) {
      if (!ExtractEntry(zip, entries[i], temp_root, error)) {
        error = L"解包内嵌运行时失败：" + error;
        return false;
      }
    }

    // 原子改名：绝不覆盖已存在的 bin。若失败且 bin 刚被别的实例创建 → 采用已存在的 bin。
    if (!::MoveFileExW(temp_root.c_str(), bin_path.c_str(), 0)) {
      const DWORD move_err = ::GetLastError();
      const DWORD now = ::GetFileAttributesW(bin_path.c_str());
      if (now != INVALID_FILE_ATTRIBUTES && (now & FILE_ATTRIBUTE_DIRECTORY) != 0) {
        // 采用其他实例创建的 bin；临时目录由 TempDirGuard 清理。
        return true;
      }
      error = L"解包成功但无法改名为 XYLData\\bin（" + FormatWin32Error(move_err) +
              L"）：" + temp_root + L" -> " + bin_path;
      return false;
    }
    temp_guard.path.clear();  // 已改名为 bin，无需清理
    return true;
  } catch (const std::exception&) {
    error = L"运行时解包发生异常（fail-closed）";
    return false;
  } catch (...) {
    error = L"运行时解包发生未知异常（fail-closed）";
    return false;
  }
}
