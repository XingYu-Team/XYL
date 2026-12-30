/* PluginKit - dynamic value container used by the wire protocol.
 * Frozen contract: do not modify.
 *
 * Deliberately a plain, copyable struct-of-members type: no templates, no
 * shared_ptr, no C++11-only tricks that MSVC might disagree on.  Copying is
 * a bit heavy but this runs on a control plane, not a data path.
 */
#ifndef PK_VALUE_H
#define PK_VALUE_H

#include <stdint.h>
#include <stddef.h>
#include <string>
#include <vector>
#include <map>

namespace pk {

enum ValueType {
  VT_NULL   = 0,
  VT_BOOL   = 1,
  VT_INT    = 2,
  VT_DOUBLE = 3,
  VT_STRING = 4,
  VT_BINARY = 5,
  VT_ARRAY  = 6,
  VT_MAP    = 7
};

class Value {
 public:
  Value();                                  /* null */
  Value(bool v);                            /* implicit ok */
  Value(int32_t v);
  Value(int64_t v);
  Value(uint32_t v);
  Value(double v);
  Value(const char* v);                     /* implicit ok */
  Value(const std::string& v);

  static Value Array();
  static Value Map();
  static Value Binary(const void* data, size_t len);
  static Value BinaryRef(const std::vector<uint8_t>& v);

  int type() const { return type_; }
  bool isNull() const { return type_ == VT_NULL; }
  bool isMap() const { return type_ == VT_MAP; }
  bool isArray() const { return type_ == VT_ARRAY; }
  bool isString() const { return type_ == VT_STRING; }
  bool isBinary() const { return type_ == VT_BINARY; }
  bool isInt() const { return type_ == VT_INT; }
  bool isBool() const { return type_ == VT_BOOL; }

  /* Typed read with fallback; never throws. */
  bool asBool(bool def = false) const;
  int64_t asInt(int64_t def = 0) const;
  double asDouble(double def = 0.0) const;
  std::string asString(const std::string& def = std::string()) const;
  const std::vector<uint8_t>& asBinary() const;

  /* array access */
  size_t size() const;                      /* array/map/binary size, else 0 */
  Value& at(size_t i);                      /* array only, grows nothing; i must be < size() */
  const Value& at(size_t i) const;
  void push(const Value& v);                /* turns null into array */

  /* map access */
  bool has(const char* key) const;
  const Value* find(const char* key) const;
  Value& operator[](const char* key);       /* creates if missing; turns null into map */
  void set(const char* key, const Value& v);
  std::vector<std::string> keys() const;

  /* shortcuts for map payloads: value[key] with fallback */
  std::string  getStr(const char* key, const char* def = "") const;
  int64_t      getInt(const char* key, int64_t def = 0) const;
  bool         getBool(const char* key, bool def = false) const;
  const std::vector<uint8_t>* getBinary(const char* key) const;

  /* debug dump; not a wire format */
  std::string dump() const;

 private:
  void touch(int t);
  int type_;
  bool b_;
  int64_t i_;
  double d_;
  std::string s_;
  std::vector<uint8_t> bin_;
  std::vector<Value> arr_;
  std::map<std::string, Value> map_;
};

} /* namespace pk */

#endif /* PK_VALUE_H */
