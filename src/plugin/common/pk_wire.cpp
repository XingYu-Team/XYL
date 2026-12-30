/* PluginKit - pk::Writer / pk::Reader implementation.
 *
 * Wire format (see pk_wire.h): every scalar is written explicitly little
 * endian, byte by byte, so the format does not depend on host endianness.
 * The reader never trusts a length it receives: it validates against the
 * remaining buffer and marks itself !ok() instead of throwing or overrunning.
 */

#include "pk_wire.h"

#include <string.h>

#include <string>
#include <vector>

namespace pk {

namespace {

/* Upper bounds that keep a corrupt/hostile length from triggering a huge
 * allocation.  kMaxPayload (64 MiB) is the hard frame limit; strings and
 * blobs are capped lower because a control plane never needs more. */
const uint32_t kMaxValueString = 16u * 1024u * 1024u;  /* 16 MiB */
const uint32_t kMaxValueBinary = 16u * 1024u * 1024u;  /* 16 MiB */
const uint32_t kMaxMapKeyLen   = 1u * 1024u * 1024u;   /* 1 MiB */
const uint32_t kMaxArrayCount  = 16u * 1024u * 1024u;
const uint32_t kMaxMapCount    = 8u * 1024u * 1024u;

} /* namespace */

/* ------------------------------------------------------------------- Writer */

Writer::Writer() {}

void Writer::u8(uint8_t v) { buf_.push_back((unsigned char)v); }

void Writer::u16(uint16_t v) {
  buf_.push_back((unsigned char)(v & 0xFFu));
  buf_.push_back((unsigned char)((v >> 8) & 0xFFu));
}

void Writer::u32(uint32_t v) {
  buf_.push_back((unsigned char)(v & 0xFFu));
  buf_.push_back((unsigned char)((v >> 8) & 0xFFu));
  buf_.push_back((unsigned char)((v >> 16) & 0xFFu));
  buf_.push_back((unsigned char)((v >> 24) & 0xFFu));
}

void Writer::u64(uint64_t v) {
  for (int i = 0; i < 8; ++i) {
    buf_.push_back((unsigned char)((v >> (8 * i)) & 0xFFULL));
  }
}

void Writer::i32(int32_t v) { u32((uint32_t)v); }

void Writer::i64(int64_t v) { u64((uint64_t)v); }

void Writer::f64(double v) {
  uint64_t bits = 0;
  memcpy(&bits, &v, sizeof(bits));
  u64(bits);
}

void Writer::bytes(const void* data, size_t len) {
  if (len == 0 || data == NULL) return;
  const unsigned char* p = (const unsigned char*)data;
  buf_.insert(buf_.end(), p, p + len);
}

void Writer::str(const std::string& s) {
  u32((uint32_t)s.size());
  bytes(s.data(), s.size());
}

void Writer::value(const Value& v) {
  u8((uint8_t)v.type());
  switch (v.type()) {
    case VT_NULL:
      break;
    case VT_BOOL:
      u8(v.asBool() ? 1u : 0u);
      break;
    case VT_INT:
      i64(v.asInt());
      break;
    case VT_DOUBLE:
      f64(v.asDouble());
      break;
    case VT_STRING: {
      const std::string s = v.asString();
      str(s);
      break;
    }
    case VT_BINARY: {
      const std::vector<uint8_t>& b = v.asBinary();
      u32((uint32_t)b.size());
      if (!b.empty()) bytes(&b[0], b.size());
      break;
    }
    case VT_ARRAY: {
      const size_t n = v.size();
      u32((uint32_t)n);
      for (size_t i = 0; i < n; ++i) value(v.at(i));
      break;
    }
    case VT_MAP: {
      const std::vector<std::string> ks = v.keys();
      u32((uint32_t)ks.size());
      for (size_t i = 0; i < ks.size(); ++i) {
        u32((uint32_t)ks[i].size());
        bytes(ks[i].data(), ks[i].size());
        const Value* child = v.find(ks[i].c_str());
        if (child != NULL) {
          value(*child);
        } else {
          u8((uint8_t)VT_NULL);
        }
      }
      break;
    }
    default:
      /* Unknown type tag: emit null so the stream stays parseable. */
      break;
  }
}

/* ------------------------------------------------------------------- Reader */

Reader::Reader(const void* data, size_t len)
    : p_((const uint8_t*)data), len_(data != NULL ? len : 0), pos_(0), ok_(true) {
  if (data == NULL && len != 0) ok_ = false;
}

Reader::Reader(const std::vector<uint8_t>& v)
    : p_(v.empty() ? NULL : &v[0]), len_(v.size()), pos_(0), ok_(true) {}

bool Reader::need(size_t n) {
  if (!ok_) return false;
  if (n > len_ - pos_) { /* pos_ <= len_ always holds while ok_ */
    ok_ = false;
    return false;
  }
  return true;
}

uint8_t Reader::u8() {
  if (!need(1)) return 0;
  uint8_t v = p_[pos_];
  pos_ += 1;
  return v;
}

uint16_t Reader::u16() {
  if (!need(2)) return 0;
  uint16_t v = (uint16_t)((uint16_t)p_[pos_] | ((uint16_t)p_[pos_ + 1] << 8));
  pos_ += 2;
  return v;
}

uint32_t Reader::u32() {
  if (!need(4)) return 0;
  const uint8_t* q = p_ + pos_;
  uint32_t v = (uint32_t)q[0] | ((uint32_t)q[1] << 8) | ((uint32_t)q[2] << 16) |
               ((uint32_t)q[3] << 24);
  pos_ += 4;
  return v;
}

uint64_t Reader::u64() {
  if (!need(8)) return 0;
  const uint8_t* q = p_ + pos_;
  uint64_t v = 0;
  for (int i = 0; i < 8; ++i) v |= ((uint64_t)q[i]) << (8 * i);
  pos_ += 8;
  return v;
}

int32_t Reader::i32() { return (int32_t)u32(); }

int64_t Reader::i64() { return (int64_t)u64(); }

double Reader::f64() {
  uint64_t bits = u64();
  if (!ok_) return 0.0;
  double d = 0.0;
  memcpy(&d, &bits, sizeof(d));
  return d;
}

bool Reader::bytes(void* dst, size_t len) {
  if (dst == NULL && len != 0) {
    ok_ = false;
    return false;
  }
  if (len == 0) return ok_;
  if (!need(len)) return false;
  memcpy(dst, p_ + pos_, len);
  pos_ += len;
  return true;
}

bool Reader::skip(size_t len) {
  if (len == 0) return ok_;
  if (!need(len)) return false;
  pos_ += len;
  return true;
}

bool Reader::str(std::string* out) {
  if (out == NULL) {
    ok_ = false;
    return false;
  }
  uint32_t n = u32();
  if (!ok_) return false;
  if (n > kMaxValueString) {
    ok_ = false;
    return false;
  }
  if (n == 0) {
    out->clear();
    return true;
  }
  if (!need((size_t)n)) return false;
  out->assign((const char*)(p_ + pos_), (size_t)n);
  pos_ += (size_t)n;
  return true;
}

bool Reader::value(Value* out) {
  if (out == NULL) return false;
  if (!ok_) return false;

  const uint8_t tag = u8();
  if (!ok_) return false;

  Value tmp; /* built here; *out is only assigned on success */

  switch (tag) {
    case VT_NULL:
      break;

    case VT_BOOL: {
      uint8_t b = u8();
      if (!ok_) return false;
      tmp = Value(b != 0);
      break;
    }

    case VT_INT: {
      int64_t v = i64();
      if (!ok_) return false;
      tmp = Value(v);
      break;
    }

    case VT_DOUBLE: {
      double d = f64();
      if (!ok_) return false;
      tmp = Value(d);
      break;
    }

    case VT_STRING: {
      std::string s;
      if (!str(&s)) return false;
      tmp = Value(s);
      break;
    }

    case VT_BINARY: {
      uint32_t n = u32();
      if (!ok_) return false;
      if (n > kMaxValueBinary) {
        ok_ = false;
        return false;
      }
      if (n != 0) {
        if (!need((size_t)n)) return false;
        std::vector<uint8_t> bin;
        try {
          bin.assign(p_ + pos_, p_ + pos_ + (size_t)n);
        } catch (...) {
          ok_ = false;
          return false;
        }
        pos_ += (size_t)n;
        tmp = Value::BinaryRef(bin);
      } else {
        tmp = Value::Binary(NULL, 0);
      }
      break;
    }

    case VT_ARRAY: {
      uint32_t n = u32();
      if (!ok_) return false;
      if (n > kMaxArrayCount) {
        ok_ = false;
        return false;
      }
      /* Every element costs at least its 1-byte type tag. */
      if ((size_t)n > remaining()) {
        ok_ = false;
        return false;
      }
      tmp = Value::Array();
      for (uint32_t i = 0; i < n; ++i) {
        if (!ok_) return false;
        Value child;
        if (!value(&child)) return false;
        tmp.push(child);
      }
      break;
    }

    case VT_MAP: {
      uint32_t n = u32();
      if (!ok_) return false;
      if (n > kMaxMapCount) {
        ok_ = false;
        return false;
      }
      /* Every entry costs at least 4 (key length) + 1 (value tag) bytes. */
      if ((size_t)n > remaining()) {
        ok_ = false;
        return false;
      }
      tmp = Value::Map();
      for (uint32_t i = 0; i < n; ++i) {
        if (!ok_) return false;
        uint32_t klen = u32();
        if (!ok_) return false;
        if (klen > kMaxMapKeyLen) {
          ok_ = false;
          return false;
        }
        if (!need((size_t)klen)) return false;
        std::string key;
        if (klen != 0) {
          key.assign((const char*)(p_ + pos_), (size_t)klen);
          pos_ += (size_t)klen;
        }
        Value child;
        if (!value(&child)) return false;
        tmp.set(key.c_str(), child);
      }
      break;
    }

    default:
      ok_ = false;
      return false;
  }

  if (!ok_) return false;
  *out = tmp;
  return true;
}

} /* namespace pk */
