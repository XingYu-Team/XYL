/* PluginKit - pk::Value implementation.
 *
 * Plain struct-of-members container; tolerant conversions, never throws on
 * read, and a JSON-ish dump for debugging (not a wire format).
 */

#include "pk_value.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <math.h>

#include <string>
#include <vector>
#include <map>

namespace pk {

namespace {

/* Shared immutable null returned by out-of-range at(); a function-local
 * static in C++11 is initialised exactly once and is thread safe. */
const Value& NullValue() {
  static const Value kNull;
  return kNull;
}

Value& NullValueMutable() {
  static Value kNull;
  return kNull;
}

bool ParseBoolText(const std::string& s, bool* out) {
  std::string t;
  t.reserve(s.size());
  for (size_t i = 0; i < s.size(); ++i) {
    char c = s[i];
    if (c >= 'A' && c <= 'Z') c = (char)(c - 'A' + 'a');
    t.push_back(c);
  }
  if (t == "1" || t == "true" || t == "yes" || t == "on" || t == "y" || t == "t") {
    *out = true;
    return true;
  }
  if (t == "0" || t == "false" || t == "no" || t == "off" || t == "n" || t == "f") {
    *out = false;
    return true;
  }
  return false;
}

std::string NumToString(int64_t v) {
  char buf[32];
  _snprintf_s(buf, sizeof(buf), _TRUNCATE, "%lld", (long long)v);
  return std::string(buf);
}

std::string DblToString(double v) {
  if (v != v) return std::string("nan"); /* NaN */
  char buf[64];
  _snprintf_s(buf, sizeof(buf), _TRUNCATE, "%.17g", v);
  return std::string(buf);
}

void DumpString(const std::string& s, std::string* out) {
  out->push_back('"');
  for (size_t i = 0; i < s.size(); ++i) {
    unsigned char c = (unsigned char)s[i];
    switch (c) {
      case '"':  out->append("\\\""); break;
      case '\\': out->append("\\\\"); break;
      case '\b': out->append("\\b"); break;
      case '\f': out->append("\\f"); break;
      case '\n': out->append("\\n"); break;
      case '\r': out->append("\\r"); break;
      case '\t': out->append("\\t"); break;
      default:
        if (c < 0x20) {
          char esc[8];
          _snprintf_s(esc, sizeof(esc), _TRUNCATE, "\\u%04x", (unsigned)c);
          out->append(esc);
        } else {
          out->push_back((char)c);
        }
        break;
    }
  }
  out->push_back('"');
}

void DumpValue(const Value& v, std::string* out);

void DumpValue(const Value& v, std::string* out) {
  switch (v.type()) {
    case VT_NULL:
      out->append("null");
      break;
    case VT_BOOL:
      out->append(v.asBool() ? "true" : "false");
      break;
    case VT_INT:
      out->append(NumToString(v.asInt()));
      break;
    case VT_DOUBLE:
      out->append(DblToString(v.asDouble()));
      break;
    case VT_STRING:
      DumpString(v.asString(), out);
      break;
    case VT_BINARY: {
      const std::vector<uint8_t>& b = v.asBinary();
      char head[48];
      _snprintf_s(head, sizeof(head), _TRUNCATE, "<bin len=%u>",
                  (unsigned)b.size());
      out->append(head);
      break;
    }
    case VT_ARRAY: {
      out->push_back('[');
      const size_t n = v.size();
      for (size_t i = 0; i < n; ++i) {
        if (i != 0) out->push_back(',');
        DumpValue(v.at(i), out);
      }
      out->push_back(']');
      break;
    }
    case VT_MAP: {
      out->push_back('{');
      const std::vector<std::string> ks = v.keys();
      for (size_t i = 0; i < ks.size(); ++i) {
        if (i != 0) out->push_back(',');
        DumpString(ks[i], out);
        out->push_back(':');
        const Value* child = v.find(ks[i].c_str());
        if (child != NULL) {
          DumpValue(*child, out);
        } else {
          out->append("null");
        }
      }
      out->push_back('}');
      break;
    }
    default:
      out->append("null");
      break;
  }
}

} /* namespace */

/* --------------------------------------------------------------- ctor/dtor */

Value::Value() : type_(VT_NULL), b_(false), i_(0), d_(0.0) {}

Value::Value(bool v) : type_(VT_BOOL), b_(v), i_(0), d_(0.0) {}

Value::Value(int32_t v) : type_(VT_INT), b_(false), i_(v), d_(0.0) {}

Value::Value(int64_t v) : type_(VT_INT), b_(false), i_(v), d_(0.0) {}

Value::Value(uint32_t v) : type_(VT_INT), b_(false), i_((int64_t)v), d_(0.0) {}

Value::Value(double v) : type_(VT_DOUBLE), b_(false), i_(0), d_(v) {}

Value::Value(const char* v) : type_(VT_STRING), b_(false), i_(0), d_(0.0) {
  if (v != NULL) s_.assign(v);
}

Value::Value(const std::string& v) : type_(VT_STRING), b_(false), i_(0), d_(0.0), s_(v) {}

Value Value::Array() {
  Value v;
  v.type_ = VT_ARRAY;
  return v;
}

Value Value::Map() {
  Value v;
  v.type_ = VT_MAP;
  return v;
}

Value Value::Binary(const void* data, size_t len) {
  Value v;
  v.type_ = VT_BINARY;
  if (data != NULL && len != 0) {
    const uint8_t* p = (const uint8_t*)data;
    v.bin_.assign(p, p + len);
  }
  return v;
}

Value Value::BinaryRef(const std::vector<uint8_t>& v) {
  Value out;
  out.type_ = VT_BINARY;
  out.bin_ = v;
  return out;
}

/* Resets the storage for a new type. Contents of other members are released so
 * a re-purposed Value never carries stale payloads. */
void Value::touch(int t) {
  if (type_ == t) return;
  type_ = t;
  b_ = false;
  i_ = 0;
  d_ = 0.0;
  s_.clear();
  bin_.clear();
  arr_.clear();
  map_.clear();
}

/* ---------------------------------------------------------------- conversion */

bool Value::asBool(bool def) const {
  switch (type_) {
    case VT_BOOL:
      return b_;
    case VT_INT:
      return i_ != 0;
    case VT_DOUBLE:
      return d_ != 0.0;
    case VT_STRING: {
      bool parsed = false;
      if (ParseBoolText(s_, &parsed)) return parsed;
      return def;
    }
    default:
      return def;
  }
}

int64_t Value::asInt(int64_t def) const {
  switch (type_) {
    case VT_INT:
      return i_;
    case VT_BOOL:
      return b_ ? 1 : 0;
    case VT_DOUBLE:
      if (d_ != d_) return def;                     /* NaN */
      if (d_ >= 9.2233720368547758e18) return def;  /* overflow guard */
      if (d_ <= -9.2233720368547758e18) return def;
      return (int64_t)d_;
    case VT_STRING: {
      if (s_.empty()) return def;
      const char* p = s_.c_str();
      char* end = NULL;
      long long v = _strtoi64(p, &end, 10);
      if (end == p) {
        /* Not an integer at all; maybe a float-looking string such as "1.5". */
        double d = strtod(p, &end);
        if (end == p) return def;
        while (*end == ' ' || *end == '\t' || *end == '\r' || *end == '\n') ++end;
        if (*end != '\0') return def;
        if (d != d) return def;
        return (int64_t)d;
      }
      const char* rest = end;
      while (*rest == ' ' || *rest == '\t' || *rest == '\r' || *rest == '\n') ++rest;
      if (*rest != '\0') {
        /* "3.5" and friends: accept when the whole string parses as a double. */
        double d = strtod(p, &end);
        if (end == p) return def;
        while (*end == ' ' || *end == '\t' || *end == '\r' || *end == '\n') ++end;
        if (*end != '\0') return def;
        if (d != d) return def;
        if (d >= 9.2233720368547758e18) return def;
        if (d <= -9.2233720368547758e18) return def;
        return (int64_t)d;
      }
      return (int64_t)v;
    }
    default:
      return def;
  }
}

double Value::asDouble(double def) const {
  switch (type_) {
    case VT_DOUBLE:
      return d_;
    case VT_INT:
      return (double)i_;
    case VT_BOOL:
      return b_ ? 1.0 : 0.0;
    case VT_STRING: {
      if (s_.empty()) return def;
      const char* p = s_.c_str();
      char* end = NULL;
      double d = strtod(p, &end);
      if (end == p) return def;
      while (*end == ' ' || *end == '\t' || *end == '\r' || *end == '\n') ++end;
      if (*end != '\0') return def;
      return d;
    }
    default:
      return def;
  }
}

std::string Value::asString(const std::string& def) const {
  switch (type_) {
    case VT_STRING:
      return s_;
    case VT_INT:
      return NumToString(i_);
    case VT_BOOL:
      return b_ ? std::string("true") : std::string("false");
    case VT_DOUBLE:
      return DblToString(d_);
    default:
      return def;
  }
}

const std::vector<uint8_t>& Value::asBinary() const {
  static const std::vector<uint8_t> kEmpty;
  if (type_ == VT_BINARY) return bin_;
  return kEmpty;
}

/* --------------------------------------------------------------------- array */

size_t Value::size() const {
  switch (type_) {
    case VT_ARRAY:
      return arr_.size();
    case VT_MAP:
      return map_.size();
    case VT_BINARY:
      return bin_.size();
    default:
      return 0;
  }
}

Value& Value::at(size_t i) {
  if (type_ != VT_ARRAY || i >= arr_.size()) return NullValueMutable();
  return arr_[i];
}

const Value& Value::at(size_t i) const {
  if (type_ != VT_ARRAY || i >= arr_.size()) return NullValue();
  return arr_[i];
}

void Value::push(const Value& v) {
  if (type_ != VT_ARRAY) touch(VT_ARRAY);
  arr_.push_back(v);
}

/* ----------------------------------------------------------------------- map */

bool Value::has(const char* key) const { return find(key) != NULL; }

const Value* Value::find(const char* key) const {
  if (type_ != VT_MAP || key == NULL) return NULL;
  std::map<std::string, Value>::const_iterator it = map_.find(std::string(key));
  if (it == map_.end()) return NULL;
  return &it->second;
}

Value& Value::operator[](const char* key) {
  if (type_ != VT_MAP) touch(VT_MAP);
  const char* k = (key != NULL) ? key : "";
  return map_[std::string(k)];
}

void Value::set(const char* key, const Value& v) { (*this)[key] = v; }

std::vector<std::string> Value::keys() const {
  std::vector<std::string> out;
  if (type_ != VT_MAP) return out;
  out.reserve(map_.size());
  std::map<std::string, Value>::const_iterator it = map_.begin();
  for (; it != map_.end(); ++it) out.push_back(it->first);
  return out;
}

/* ----------------------------------------------------------------- shortcuts */

std::string Value::getStr(const char* key, const char* def) const {
  const Value* v = find(key);
  if (v == NULL) return std::string(def != NULL ? def : "");
  return v->asString(std::string(def != NULL ? def : ""));
}

int64_t Value::getInt(const char* key, int64_t def) const {
  const Value* v = find(key);
  if (v == NULL) return def;
  return v->asInt(def);
}

bool Value::getBool(const char* key, bool def) const {
  const Value* v = find(key);
  if (v == NULL) return def;
  return v->asBool(def);
}

const std::vector<uint8_t>* Value::getBinary(const char* key) const {
  const Value* v = find(key);
  if (v == NULL || !v->isBinary()) return NULL;
  return &v->asBinary();
}

/* ---------------------------------------------------------------------- dump */

std::string Value::dump() const {
  std::string out;
  DumpValue(*this, &out);
  return out;
}

} /* namespace pk */
