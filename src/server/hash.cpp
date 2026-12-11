// hash.cpp —— MD5 / SHA-256 / 离线 UUID / 随机数实现
// 职责：纯算法，不含任何网络或文件逻辑。参考 RFC 1321 与 FIPS 180-4。
#include "hash.h"

#include <cstring>
#include <random>

#include "common.h"

namespace xyl {
namespace {

inline uint32_t Rotl32(uint32_t x, int c) { return (x << c) | (x >> (32 - c)); }
inline uint32_t Rotr32(uint32_t x, int c) { return (x >> c) | (x << (32 - c)); }

// --------------------------- MD5 ---------------------------
const uint32_t kMd5K[64] = {
    0xd76aa478, 0xe8c7b756, 0x242070db, 0xc1bdceee, 0xf57c0faf, 0x4787c62a, 0xa8304613, 0xfd469501,
    0x698098d8, 0x8b44f7af, 0xffff5bb1, 0x895cd7be, 0x6b901122, 0xfd987193, 0xa679438e, 0x49b40821,
    0xf61e2562, 0xc040b340, 0x265e5a51, 0xe9b6c7aa, 0xd62f105d, 0x02441453, 0xd8a1e681, 0xe7d3fbc8,
    0x21e1cde6, 0xc33707d6, 0xf4d50d87, 0x455a14ed, 0xa9e3e905, 0xfcefa3f8, 0x676f02d9, 0x8d2a4c8a,
    0xfffa3942, 0x8771f681, 0x6d9d6122, 0xfde5380c, 0xa4beea44, 0x4bdecfa9, 0xf6bb4b60, 0xbebfbc70,
    0x289b7ec6, 0xeaa127fa, 0xd4ef3085, 0x04881d05, 0xd9d4d039, 0xe6db99e5, 0x1fa27cf8, 0xc4ac5665,
    0xf4292244, 0x432aff97, 0xab9423a7, 0xfc93a039, 0x655b59c3, 0x8f0ccc92, 0xffeff47d, 0x85845dd1,
    0x6fa87e4f, 0xfe2ce6e0, 0xa3014314, 0x4e0811a1, 0xf7537e82, 0xbd3af235, 0x2ad7d2bb, 0xeb86d391};

const int kMd5Shift[64] = {7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22,
                           5, 9,  14, 20, 5, 9,  14, 20, 5, 9,  14, 20, 5, 9,  14, 20,
                           4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23,
                           6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21};

// --------------------------- SHA-256 ---------------------------
const uint32_t kSha256K[64] = {
    0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
    0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
    0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
    0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
    0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
    0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
    0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
    0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2};

inline uint32_t LoadLe32(const uint8_t* p) {
  return (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}
inline uint32_t LoadBe32(const uint8_t* p) {
  return ((uint32_t)p[0] << 24) | ((uint32_t)p[1] << 16) | ((uint32_t)p[2] << 8) | (uint32_t)p[3];
}
inline void StoreLe32(uint8_t* p, uint32_t v) {
  p[0] = (uint8_t)(v & 0xff);
  p[1] = (uint8_t)((v >> 8) & 0xff);
  p[2] = (uint8_t)((v >> 16) & 0xff);
  p[3] = (uint8_t)((v >> 24) & 0xff);
}
inline void StoreBe32(uint8_t* p, uint32_t v) {
  p[0] = (uint8_t)((v >> 24) & 0xff);
  p[1] = (uint8_t)((v >> 16) & 0xff);
  p[2] = (uint8_t)((v >> 8) & 0xff);
  p[3] = (uint8_t)(v & 0xff);
}

// 通用消息填充：把输入补到 (len + 1 + 8) 为 64 的整数倍。
std::vector<uint8_t> PadMessage(const void* data, size_t len, bool bigEndianLength) {
  const uint8_t* p = (const uint8_t*)data;
  std::vector<uint8_t> msg;
  msg.reserve(len + 72);
  msg.insert(msg.end(), p, p + len);
  msg.push_back(0x80);
  while (msg.size() % 64 != 56) msg.push_back(0x00);
  uint64_t bits = (uint64_t)len * 8ULL;
  uint8_t lenBytes[8];
  if (bigEndianLength) {
    StoreBe32(lenBytes, (uint32_t)(bits >> 32));
    StoreBe32(lenBytes + 4, (uint32_t)(bits & 0xffffffffULL));
  } else {
    StoreLe32(lenBytes, (uint32_t)(bits & 0xffffffffULL));
    StoreLe32(lenBytes + 4, (uint32_t)(bits >> 32));
  }
  msg.insert(msg.end(), lenBytes, lenBytes + 8);
  return msg;
}

}  // namespace

void Md5Raw(const void* data, size_t len, uint8_t out[16]) {
  std::vector<uint8_t> msg = PadMessage(data, len, false);
  uint32_t h0 = 0x67452301, h1 = 0xefcdab89, h2 = 0x98badcfe, h3 = 0x10325476;
  for (size_t off = 0; off < msg.size(); off += 64) {
    const uint8_t* blk = msg.data() + off;
    uint32_t m[16];
    for (int i = 0; i < 16; ++i) m[i] = LoadLe32(blk + i * 4);
    uint32_t a = h0, b = h1, c = h2, d = h3;
    for (int i = 0; i < 64; ++i) {
      uint32_t f;
      int g;
      if (i < 16) {
        f = (b & c) | (~b & d);
        g = i;
      } else if (i < 32) {
        f = (d & b) | (~d & c);
        g = (5 * i + 1) % 16;
      } else if (i < 48) {
        f = b ^ c ^ d;
        g = (3 * i + 5) % 16;
      } else {
        f = c ^ (b | ~d);
        g = (7 * i) % 16;
      }
      uint32_t tmp = d;
      d = c;
      c = b;
      b = b + Rotl32(a + f + kMd5K[i] + m[g], kMd5Shift[i]);
      a = tmp;
    }
    h0 += a;
    h1 += b;
    h2 += c;
    h3 += d;
  }
  StoreLe32(out, h0);
  StoreLe32(out + 4, h1);
  StoreLe32(out + 8, h2);
  StoreLe32(out + 12, h3);
}

std::string Md5Hex(const std::string& data) {
  uint8_t digest[16];
  Md5Raw(data.data(), data.size(), digest);
  return HexEncodeLower(digest, sizeof(digest));
}

void Sha256Raw(const void* data, size_t len, uint8_t out[32]) {
  std::vector<uint8_t> msg = PadMessage(data, len, true);
  uint32_t h[8] = {0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a,
                   0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19};
  uint32_t w[64];
  for (size_t off = 0; off < msg.size(); off += 64) {
    const uint8_t* blk = msg.data() + off;
    for (int i = 0; i < 16; ++i) w[i] = LoadBe32(blk + i * 4);
    for (int i = 16; i < 64; ++i) {
      uint32_t s0 = Rotr32(w[i - 15], 7) ^ Rotr32(w[i - 15], 18) ^ (w[i - 15] >> 3);
      uint32_t s1 = Rotr32(w[i - 2], 17) ^ Rotr32(w[i - 2], 19) ^ (w[i - 2] >> 10);
      w[i] = w[i - 16] + s0 + w[i - 7] + s1;
    }
    uint32_t a = h[0], b = h[1], c = h[2], d = h[3], e = h[4], f = h[5], g = h[6], hh = h[7];
    for (int i = 0; i < 64; ++i) {
      uint32_t s1 = Rotr32(e, 6) ^ Rotr32(e, 11) ^ Rotr32(e, 25);
      uint32_t ch = (e & f) ^ (~e & g);
      uint32_t t1 = hh + s1 + ch + kSha256K[i] + w[i];
      uint32_t s0 = Rotr32(a, 2) ^ Rotr32(a, 13) ^ Rotr32(a, 22);
      uint32_t maj = (a & b) ^ (a & c) ^ (b & c);
      uint32_t t2 = s0 + maj;
      hh = g;
      g = f;
      f = e;
      e = d + t1;
      d = c;
      c = b;
      b = a;
      a = t1 + t2;
    }
    h[0] += a;
    h[1] += b;
    h[2] += c;
    h[3] += d;
    h[4] += e;
    h[5] += f;
    h[6] += g;
    h[7] += hh;
  }
  for (int i = 0; i < 8; ++i) StoreBe32(out + i * 4, h[i]);
}

std::string Sha256Hex(const std::string& data) {
  uint8_t digest[32];
  Sha256Raw(data.data(), data.size(), digest);
  return HexEncodeLower(digest, sizeof(digest));
}

std::string OfflinePlayerUuid(const std::string& username) {
  std::string input = "OfflinePlayer:" + username;
  uint8_t b[16];
  Md5Raw(input.data(), input.size(), b);
  // 按 Java UUID.nameUUIDFromBytes 的置位规则
  b[6] = (uint8_t)((b[6] & 0x0f) | 0x30);
  b[8] = (uint8_t)((b[8] & 0x3f) | 0x80);
  std::string hex = HexEncodeLower(b, sizeof(b));
  std::string out;
  out.reserve(36);
  for (size_t i = 0; i < hex.size(); ++i) {
    if (i == 8 || i == 12 || i == 16 || i == 20) out.push_back('-');
    out.push_back(hex[i]);
  }
  return out;
}

std::string StripUuidDashes(const std::string& uuid) {
  std::string out;
  out.reserve(32);
  for (char c : uuid) {
    if (c == '-') continue;
    if (c >= 'A' && c <= 'Z') c = (char)(c - 'A' + 'a');
    out.push_back(c);
  }
  return out;
}

std::string PasswordHashHex(const std::string& saltHex, const std::string& password) {
  return Sha256Hex(saltHex + password);
}

std::vector<uint8_t> RandomBytes(size_t n) {
  std::vector<uint8_t> out(n, 0);
  // std::random_device 在 MSVC 上走系统熵源；再混入地址/时间戳做兜底。
  std::random_device rd;
  uint64_t seed = ((uint64_t)rd() << 32) ^ (uint64_t)rd() ^ (uint64_t)NowUnixSeconds();
  std::mt19937_64 rng(seed);
  for (size_t i = 0; i < n; ++i) {
    out[i] = (uint8_t)(rng() & 0xff);
  }
  return out;
}

std::string RandomHex(size_t bytes) {
  std::vector<uint8_t> b = RandomBytes(bytes);
  return HexEncodeLower(b.data(), b.size());
}

}  // namespace xyl
