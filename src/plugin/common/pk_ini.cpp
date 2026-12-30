/* PluginKit - tiny INI reader/writer implementation.
 *
 * Format: "key=value" lines, optional "[section]" headers, '#' or ';' starts a
 * comment (whole line, or trailing when preceded by whitespace - the SPEC
 * manifests use the trailing form), values trimmed, last duplicate wins.
 */

#include "pk_ini.h"
#include "pk_platform.h"

#include <string.h>
#include <stdlib.h>

#include <string>
#include <vector>
#include <utility>

namespace pk {

namespace {

inline bool IsSpaceChar(char c) {
  return c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '\v' || c == '\f';
}

inline char AsciiLower(char c) {
  return (c >= 'A' && c <= 'Z') ? (char)(c - 'A' + 'a') : c;
}

bool EqualsNoCase(const std::string& a, const std::string& b) {
  if (a.size() != b.size()) return false;
  for (size_t i = 0; i < a.size(); ++i) {
    if (AsciiLower(a[i]) != AsciiLower(b[i])) return false;
  }
  return true;
}

/* Strip a trailing comment: a '#'/';' that is the first char or follows a
 * blank.  This keeps values such as "KEY=VALUE" or "a;b" intact. */
std::string StripTrailingComment(const std::string& s) {
  for (size_t i = 0; i < s.size(); ++i) {
    const char c = s[i];
    if (c != '#' && c != ';') continue;
    if (i == 0 || IsSpaceChar(s[i - 1])) return s.substr(0, i);
  }
  return s;
}

void StripBom(std::string* s) {
  if (s->size() >= 3 && (unsigned char)(*s)[0] == 0xEF &&
      (unsigned char)(*s)[1] == 0xBB && (unsigned char)(*s)[2] == 0xBF) {
    s->erase(0, 3);
  }
}

std::string TrimLocal(const std::string& s) {
  size_t b = 0;
  size_t e = s.size();
  while (b < e && IsSpaceChar(s[b])) ++b;
  while (e > b && IsSpaceChar(s[e - 1])) --e;
  if (b == 0 && e == s.size()) return s;
  return s.substr(b, e - b);
}

} /* namespace */

Ini::Ini() {}

bool Ini::parse(const std::string& text) {
  entries_.clear();
  section_.clear();

  std::string body = text;
  StripBom(&body);

  size_t pos = 0;
  while (pos < body.size()) {
    const size_t eol = body.find('\n', pos);
    std::string line;
    if (eol == std::string::npos) {
      line = body.substr(pos);
      pos = body.size();
    } else {
      line = body.substr(pos, eol - pos);
      pos = eol + 1;
    }

    line = TrimLocal(line); /* also drops the '\r' of CRLF */
    if (line.empty()) continue;

    const char first = line[0];
    if (first == '#' || first == ';') continue;

    if (first == '[') {
      const size_t close = line.rfind(']');
      if (close != std::string::npos && close > 0) {
        section_ = TrimLocal(line.substr(1, close - 1));
      } else {
        section_ = TrimLocal(line.substr(1));
      }
      continue;
    }

    const size_t eq = line.find('=');
    if (eq == std::string::npos) continue; /* not a key=value line */

    const std::string key = TrimLocal(line.substr(0, eq));
    if (key.empty()) continue;
    const std::string value = TrimLocal(StripTrailingComment(line.substr(eq + 1)));

    /* "last duplicate wins": update in place so lookup order stays stable. */
    bool replaced = false;
    for (size_t i = 0; i < entries_.size(); ++i) {
      if (EqualsNoCase(entries_[i].section, section_) &&
          EqualsNoCase(entries_[i].key, key)) {
        entries_[i].value = value;
        replaced = true;
        break;
      }
    }
    if (replaced) continue;

    Entry e;
    e.section = section_;
    e.key = key;
    e.value = value;
    entries_.push_back(e);
  }
  return true;
}

bool Ini::parseFile(const std::string& utf8Path) {
  std::string text;
  if (!ReadFileAll(utf8Path, &text)) return false;
  return parse(text);
}

/* Lookup rules (see header):
 *   "section/key" -> that exact section + key (case insensitive)
 *   "key"         -> an entry in no section first, then the first match in any
 *                    section. */
const Ini::Entry* Ini::findEntry(const std::string& qualifiedKey) const {
  const size_t slash = qualifiedKey.find('/');
  if (slash != std::string::npos) {
    const std::string wantSection = TrimLocal(qualifiedKey.substr(0, slash));
    const std::string wantKey = TrimLocal(qualifiedKey.substr(slash + 1));
    if (wantKey.empty()) return NULL;
    for (size_t i = 0; i < entries_.size(); ++i) {
      if (EqualsNoCase(entries_[i].section, wantSection) &&
          EqualsNoCase(entries_[i].key, wantKey)) {
        return &entries_[i];
      }
    }
    return NULL;
  }

  const std::string wantKey = TrimLocal(qualifiedKey);
  if (wantKey.empty()) return NULL;

  for (size_t i = 0; i < entries_.size(); ++i) {
    if (entries_[i].section.empty() && EqualsNoCase(entries_[i].key, wantKey)) {
      return &entries_[i];
    }
  }
  for (size_t i = 0; i < entries_.size(); ++i) {
    if (EqualsNoCase(entries_[i].key, wantKey)) return &entries_[i];
  }
  return NULL;
}

bool Ini::has(const std::string& key) const { return findEntry(key) != NULL; }

std::string Ini::get(const std::string& key, const std::string& def) const {
  const Entry* e = findEntry(key);
  if (e == NULL) return def;
  return e->value;
}

int64_t Ini::getInt(const std::string& key, int64_t def) const {
  const Entry* e = findEntry(key);
  if (e == NULL) return def;
  const std::string v = TrimLocal(e->value);
  if (v.empty()) return def;
  char* end = NULL;
  const long long out = _strtoi64(v.c_str(), &end, 10);
  if (end == v.c_str()) return def;
  while (*end != '\0' && IsSpaceChar(*end)) ++end;
  if (*end != '\0') return def;
  return (int64_t)out;
}

bool Ini::getBool(const std::string& key, bool def) const {
  const Entry* e = findEntry(key);
  if (e == NULL) return def;
  std::string v = TrimLocal(e->value);
  for (size_t i = 0; i < v.size(); ++i) v[i] = AsciiLower(v[i]);
  if (v.empty()) return def;
  if (v == "1" || v == "true" || v == "yes" || v == "on") return true;
  if (v == "0" || v == "false" || v == "no" || v == "off") return false;
  return def;
}

void Ini::set(const std::string& key, const std::string& value) {
  std::string section;
  std::string bare;
  const size_t slash = key.find('/');
  if (slash != std::string::npos) {
    section = TrimLocal(key.substr(0, slash));
    bare = TrimLocal(key.substr(slash + 1));
  } else {
    bare = TrimLocal(key);
  }
  if (bare.empty()) return;

  for (size_t i = 0; i < entries_.size(); ++i) {
    if (EqualsNoCase(entries_[i].section, section) &&
        EqualsNoCase(entries_[i].key, bare)) {
      entries_[i].value = value;
      return;
    }
  }

  Entry e;
  e.section = section;
  e.key = bare;
  e.value = value;
  entries_.push_back(e);
}

std::vector<std::string> Ini::keys() const {
  std::vector<std::string> out;
  for (size_t i = 0; i < entries_.size(); ++i) {
    const std::string qualified = entries_[i].section.empty()
                                      ? entries_[i].key
                                      : (entries_[i].section + "/" + entries_[i].key);
    bool seen = false;
    for (size_t k = 0; k < out.size(); ++k) {
      if (EqualsNoCase(out[k], qualified)) {
        seen = true;
        break;
      }
    }
    if (!seen) out.push_back(qualified);
  }
  return out;
}

std::string Ini::serialize() const {
  /* Collapse duplicates with "last wins" (first appearance keeps the slot). */
  std::vector<Entry> unique;
  for (size_t i = 0; i < entries_.size(); ++i) {
    size_t found = unique.size();
    for (size_t k = 0; k < unique.size(); ++k) {
      if (EqualsNoCase(unique[k].section, entries_[i].section) &&
          EqualsNoCase(unique[k].key, entries_[i].key)) {
        found = k;
        break;
      }
    }
    if (found < unique.size()) {
      unique[found].value = entries_[i].value;
    } else {
      unique.push_back(entries_[i]);
    }
  }

  std::string out;

  /* Un-sectioned keys first. */
  for (size_t i = 0; i < unique.size(); ++i) {
    if (!unique[i].section.empty()) continue;
    out.append(unique[i].key);
    out.push_back('=');
    out.append(unique[i].value);
    out.push_back('\n');
  }

  /* Then one block per section, in first-appearance order. */
  std::vector<std::string> sectionOrder;
  for (size_t i = 0; i < unique.size(); ++i) {
    if (unique[i].section.empty()) continue;
    bool seen = false;
    for (size_t k = 0; k < sectionOrder.size(); ++k) {
      if (EqualsNoCase(sectionOrder[k], unique[i].section)) {
        seen = true;
        break;
      }
    }
    if (!seen) sectionOrder.push_back(unique[i].section);
  }

  for (size_t s = 0; s < sectionOrder.size(); ++s) {
    if (!out.empty()) out.push_back('\n');
    out.push_back('[');
    out.append(sectionOrder[s]);
    out.append("]\n");
    for (size_t i = 0; i < unique.size(); ++i) {
      if (!EqualsNoCase(unique[i].section, sectionOrder[s])) continue;
      out.append(unique[i].key);
      out.push_back('=');
      out.append(unique[i].value);
      out.push_back('\n');
    }
  }

  /* Drop the trailing newline for a tidy string. */
  while (!out.empty() && out[out.size() - 1] == '\n') out.erase(out.size() - 1);
  return out;
}

} /* namespace pk */
