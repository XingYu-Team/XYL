// XYL · API.OS.dll —— 摘要（CryptoAPI，Win7 原生可用）
#define XY_MODULE_OS
#define XYL_SHARED_BUILD

#include <string>
#include <vector>

#include <windows.h>
#include <wincrypt.h>

#include "xy_os.h"

namespace {

void ToHexLower(const BYTE* data, DWORD len, char* buf, size_t cap) {
  static const char kHex[] = "0123456789abcdef";
  const size_t need = static_cast<size_t>(len) * 2 + 1;
  if (buf == nullptr || cap < need) {
    if (buf != nullptr && cap > 0) {
      buf[0] = '\0';
    }
    return;
  }
  for (DWORD i = 0; i < len; ++i) {
    buf[i * 2] = kHex[data[i] >> 4];
    buf[i * 2 + 1] = kHex[data[i] & 0x0F];
  }
  buf[len * 2] = '\0';
}

bool HashMemory(ALG_ID algo, const void* data, size_t len, char* buf,
                size_t cap) {
  HCRYPTPROV prov = 0;
  if (!CryptAcquireContextW(&prov, nullptr, nullptr, PROV_RSA_FULL,
                            CRYPT_VERIFYCONTEXT)) {
    return false;
  }
  HCRYPTHASH hash = 0;
  if (!CryptCreateHash(prov, algo, 0, 0, &hash)) {
    CryptReleaseContext(prov, 0);
    return false;
  }
  bool ok = true;
  if (len > 0) {
    const BYTE* p = static_cast<const BYTE*>(data);
    size_t remain = len;
    while (remain > 0) {
      const DWORD chunk =
          static_cast<DWORD>(remain > 0x100000u ? 0x100000u : remain);
      if (!CryptHashData(hash, p, chunk, 0)) {
        ok = false;
        break;
      }
      p += chunk;
      remain -= chunk;
    }
  }
  if (ok) {
    BYTE digest[64] = {};
    DWORD digest_len = sizeof(digest);
    if (CryptGetHashParam(hash, HP_HASHVAL, digest, &digest_len, 0)) {
      ToHexLower(digest, digest_len, buf, cap);
    } else {
      ok = false;
    }
  }
  CryptDestroyHash(hash);
  CryptReleaseContext(prov, 0);
  return ok;
}

bool Utf8ToWidePath(const char* path, std::wstring& out) {
  if (path == nullptr) {
    return false;
  }
  const int need = MultiByteToWideChar(CP_UTF8, 0, path, -1, nullptr, 0);
  if (need <= 0) {
    return false;
  }
  out.assign(static_cast<size_t>(need - 1), L'\0');
  MultiByteToWideChar(CP_UTF8, 0, path, -1, &out[0], need);
  return true;
}

}  // namespace

extern "C" {

bool xyos_sha1_hex(const void* data, size_t len, char* buf, size_t cap) {
  return HashMemory(CALG_SHA1, data, len, buf, cap);
}

bool xyos_sha256_hex(const void* data, size_t len, char* buf, size_t cap) {
  return HashMemory(CALG_SHA_256, data, len, buf, cap);
}

bool xyos_sha1_file_hex(const char* path, char* buf, size_t cap) {
  std::wstring wide;
  if (!Utf8ToWidePath(path, wide)) {
    return false;
  }
  HANDLE file = CreateFileW(wide.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr,
                            OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
  if (file == INVALID_HANDLE_VALUE) {
    return false;
  }
  HCRYPTPROV prov = 0;
  if (!CryptAcquireContextW(&prov, nullptr, nullptr, PROV_RSA_FULL,
                            CRYPT_VERIFYCONTEXT)) {
    CloseHandle(file);
    return false;
  }
  HCRYPTHASH hash = 0;
  if (!CryptCreateHash(prov, CALG_SHA1, 0, 0, &hash)) {
    CryptReleaseContext(prov, 0);
    CloseHandle(file);
    return false;
  }
  std::vector<BYTE> buffer(65536);
  bool ok = true;
  for (;;) {
    DWORD read = 0;
    if (!ReadFile(file, buffer.data(), static_cast<DWORD>(buffer.size()), &read,
                  nullptr)) {
      ok = false;
      break;
    }
    if (read == 0) {
      break;
    }
    if (!CryptHashData(hash, buffer.data(), read, 0)) {
      ok = false;
      break;
    }
  }
  if (ok) {
    BYTE digest[64] = {};
    DWORD digest_len = sizeof(digest);
    if (CryptGetHashParam(hash, HP_HASHVAL, digest, &digest_len, 0)) {
      ToHexLower(digest, digest_len, buf, cap);
    } else {
      ok = false;
    }
  }
  CryptDestroyHash(hash);
  CryptReleaseContext(prov, 0);
  CloseHandle(file);
  return ok;
}

}  // extern "C"
