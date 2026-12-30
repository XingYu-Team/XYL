/* PluginKit - binary encoder/decoder for pk::Value.
 * Frozen contract: do not modify.
 *
 * Wire format (all little-endian):
 *   u8   type tag       (see pk::ValueType)
 *   null   : (nothing)
 *   bool   : u8 0|1
 *   int    : i64 zigzag-free plain 8 bytes
 *   double : 8 bytes IEEE754
 *   string : u32 length + bytes (UTF-8)
 *   binary : u32 length + bytes
 *   array  : u32 count + N values
 *   map    : u32 count + N * (u32 keylen + key bytes + value)
 */
#ifndef PK_WIRE_H
#define PK_WIRE_H

#include <stdint.h>
#include <stddef.h>
#include <string>
#include <vector>
#include "pk_value.h"

namespace pk {

class Writer {
 public:
  Writer();
  void u8(uint8_t v);
  void u16(uint16_t v);
  void u32(uint32_t v);
  void u64(uint64_t v);
  void i32(int32_t v);
  void i64(int64_t v);
  void f64(double v);
  void bytes(const void* data, size_t len);
  void str(const std::string& s);
  void value(const Value& v);

  const std::vector<uint8_t>& data() const { return buf_; }
  size_t size() const { return buf_.size(); }
  void clear() { buf_.clear(); }

 private:
  std::vector<uint8_t> buf_;
};

class Reader {
 public:
  Reader(const void* data, size_t len);
  explicit Reader(const std::vector<uint8_t>& v);

  bool ok() const { return ok_; }
  size_t remaining() const { return ok_ ? (len_ - pos_) : 0; }

  uint8_t  u8();
  uint16_t u16();
  uint32_t u32();
  uint64_t u64();
  int32_t  i32();
  int64_t  i64();
  double   f64();
  bool     bytes(void* dst, size_t len);
  bool     skip(size_t len);
  bool     str(std::string* out);
  bool     value(Value* out);   /* false on malformed input; out untouched on failure */

 private:
  bool need(size_t n);

  const uint8_t* p_;
  size_t len_;
  size_t pos_;
  bool ok_;
};

} /* namespace pk */

#endif /* PK_WIRE_H */
