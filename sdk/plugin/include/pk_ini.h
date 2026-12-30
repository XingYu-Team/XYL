/* PluginKit - tiny INI reader (plugin.ini manifests, config files).
 * Frozen contract: do not modify.
 *
 * Format: key=value lines, optional [section] headers, '#' or ';' starts a
 * comment, values are trimmed. Section-qualified lookup uses "section/key".
 */
#ifndef PK_INI_H
#define PK_INI_H

#include <stdint.h>
#include <string>
#include <vector>
#include <utility>

namespace pk {

class Ini {
 public:
  Ini();

  bool parse(const std::string& text);
  bool parseFile(const std::string& utf8Path);

  bool has(const std::string& key) const;                  /* "key" or "section/key" */
  std::string get(const std::string& key, const std::string& def = std::string()) const;
  int64_t getInt(const std::string& key, int64_t def = 0) const;
  bool getBool(const std::string& key, bool def = false) const;

  void set(const std::string& key, const std::string& value);
  std::vector<std::string> keys() const;                   /* insertion order */
  std::string serialize() const;

 private:
  struct Entry {
    std::string section;
    std::string key;
    std::string value;
  };
  const Entry* findEntry(const std::string& qualifiedKey) const;

  std::string section_;
  std::vector<Entry> entries_;
};

} /* namespace pk */

#endif /* PK_INI_H */
