// XYL 客户端 · Minecraft 版本描述解析与依赖规划
//
// 解析器已从 CefParseJSON 换成 XingYu.Core 的自实现 JSON（xyjson_*），
// 这样业务层完全不依赖 CEF，exe/XingYu.Main 都不必链接 libcef_dll_wrapper。
#include "xyl_mc.h"

#include <cstring>
#include <string>
#include <utility>
#include <vector>

#include "../core/xy_core.h"

namespace xyl {
namespace {

const size_t kBufSize = 4096;

// 取对象里的字符串成员到 std::string
bool GetStr(void* obj, const char* key, std::string& out) {
  if (obj == nullptr) {
    return false;
  }
  std::vector<char> buf(kBufSize, '\0');
  size_t len = 0;
  if (!xyjson_get_string(obj, key, buf.data(), buf.size(), &len)) {
    return false;
  }
  out.assign(buf.data(), len);
  return true;
}

// 取节点自身的字符串值（节点必须已是字符串）
bool GetNodeStr(void* node, std::string& out) {
  if (node == nullptr) {
    return false;
  }
  std::vector<char> buf(kBufSize, '\0');
  size_t len = 0;
  if (!xyjson_string_value(node, buf.data(), buf.size(), &len)) {
    return false;
  }
  out.assign(buf.data(), len);
  return true;
}

bool GetInt(void* obj, const char* key, long long& out) {
  int ok = 0;
  const long long v = xyjson_get_int(obj, key, &ok);
  if (ok == 0) {
    return false;
  }
  out = v;
  return true;
}

// 当前环境下某个 feature 是否启用。未列出的（包括未来新增的）一律 false。
bool FeatureEnabled(const std::string& name, const RuleFeatures& f) {
  if (name == "has_custom_resolution") return f.has_custom_resolution;
  if (name == "is_demo_user") return f.is_demo_user;
  if (name == "has_quick_plays_support") return f.has_quick_plays_support;
  if (name == "is_quick_play_singleplayer") return f.is_quick_play_singleplayer;
  if (name == "is_quick_play_multiplayer") return f.is_quick_play_multiplayer;
  if (name == "is_quick_play_realms") return f.is_quick_play_realms;
  return false;
}

// 判断某条 library / 参数项的 rules 是否允许在当前环境（Windows x64 + 上述 features）使用。
// 官方语义：没有 rules 视为允许；有 rules 时默认拒绝，最后一条匹配的 rule 决定。
bool RulesAllow(void* rules, const RuleFeatures& features) {
  if (rules == nullptr) {
    return true;
  }
  const int count = xyjson_size(rules);
  if (count <= 0) {
    return true;
  }
  bool allowed = false;
  for (int i = 0; i < count; ++i) {
    void* rule = xyjson_at(rules, i);
    if (rule == nullptr) {
      continue;
    }
    bool match = true;

    void* os = xyjson_find(rule, "os");
    if (os != nullptr) {
      std::string name;
      if (GetStr(os, "name", name) && name != "windows") {
        match = false;
      }
      if (match) {
        std::string arch;
        if (GetStr(os, "arch", arch)) {
          // 本项目只产出 x64 客户端
          if (arch != "x86_64" && arch != "x64" && arch != "amd64") {
            match = false;
          }
        }
      }
    }

    // features：逐项按当前环境求值（以前整体拒绝，导致 1.20.1 的
    // --width/--height 被丢）。官方 manifest 只会写「要求为 true」的 feature
    // 条件（未出现过 false 值），因此这里把 features 对象的每个 key 视为
    // 「该 feature 必须启用」；任一不满足或未知 feature 即不匹配。
    if (match) {
      void* feats = xyjson_find(rule, "features");
      if (feats != nullptr) {
        if (xyjson_type(feats) != 5) {
          match = false;
        } else {
          const int fcount = xyjson_size(feats);
          for (int k = 0; k < fcount && match; ++k) {
            char key[128] = {};
            size_t key_len = 0;
            if (!xyjson_key_at(feats, k, key, sizeof(key), &key_len)) {
              match = false;
              break;
            }
            if (!FeatureEnabled(std::string(key, key_len), features)) {
              match = false;
            }
          }
        }
      }
    }

    if (match) {
      std::string action;
      if (GetStr(rule, "action", action)) {
        allowed = (action == "allow");
      }
    }
  }
  return allowed;
}

// 展开 arguments.jvm / arguments.game（字符串或带 rules 的对象）
void ParseArgumentList(void* list, std::vector<std::string>& out,
                       const RuleFeatures& features) {
  if (list == nullptr) {
    return;
  }
  const int count = xyjson_size(list);
  for (int i = 0; i < count; ++i) {
    void* item = xyjson_at(list, i);
    if (item == nullptr) {
      continue;
    }
    const int type = xyjson_type(item);
    if (type == 3) {  // string
      std::string value;
      if (GetNodeStr(item, value)) {
        out.push_back(std::move(value));
      }
      continue;
    }
    if (type != 5) {  // 非对象
      continue;
    }
    if (!RulesAllow(xyjson_find(item, "rules"), features)) {
      continue;
    }
    void* value = xyjson_find(item, "value");
    if (value == nullptr) {
      continue;
    }
    const int vtype = xyjson_type(value);
    if (vtype == 3) {
      std::string s;
      if (GetNodeStr(value, s)) {
        out.push_back(std::move(s));
      }
    } else if (vtype == 4) {
      const int n = xyjson_size(value);
      for (int j = 0; j < n; ++j) {
        std::string s;
        if (GetNodeStr(xyjson_at(value, j), s)) {
          out.push_back(std::move(s));
        }
      }
    }
  }
}

}  // namespace

bool ParseVersionJson(const std::string& json,
                      McVersion& out,
                      std::string& error,
                      const RuleFeatures& features) {
  out = McVersion();
  error.clear();

  char parse_err[256] = {};
  void* root = xyjson_parse(json.c_str(), parse_err, sizeof(parse_err));
  if (root == nullptr) {
    error = std::string("version json 解析失败: ") + parse_err;
    return false;
  }

  auto fail = [&root, &error](const char* msg) {
    error = msg;
    xyjson_free(root);
    return false;
  };

  if (xyjson_type(root) != 5) {
    return fail("version json 根节点不是对象");
  }

  if (!GetStr(root, "id", out.id) || out.id.empty()) {
    return fail("version json 缺少 id");
  }
  if (!GetStr(root, "mainClass", out.main_class) || out.main_class.empty()) {
    return fail("version json 缺少 mainClass");
  }
  GetStr(root, "assets", out.assets_id);

  void* java = xyjson_find(root, "javaVersion");
  if (java != nullptr) {
    long long major = 0;
    if (GetInt(java, "majorVersion", major)) {
      out.java_major = static_cast<int>(major);
    }
  }

  void* downloads = xyjson_find(root, "downloads");
  if (downloads != nullptr) {
    void* client = xyjson_find(downloads, "client");
    if (client != nullptr) {
      GetStr(client, "url", out.client_url);
      GetStr(client, "sha1", out.client_sha1);
      long long size = 0;
      if (GetInt(client, "size", size)) {
        out.client_size = static_cast<int64_t>(size);
      }
    }
  }
  if (out.client_url.empty()) {
    return fail("version json 缺少 downloads.client.url");
  }

  void* asset_index = xyjson_find(root, "assetIndex");
  if (asset_index != nullptr) {
    GetStr(asset_index, "url", out.asset_index_url);
    long long size = 0;
    if (GetInt(asset_index, "size", size)) {
      out.asset_index_size = static_cast<int64_t>(size);
    }
    if (out.assets_id.empty()) {
      GetStr(asset_index, "id", out.assets_id);
    }
  }

  void* libs = xyjson_find(root, "libraries");
  if (libs != nullptr) {
    const int count = xyjson_size(libs);
    for (int i = 0; i < count; ++i) {
      void* lib = xyjson_at(libs, i);
      if (lib == nullptr) {
        continue;
      }
      if (!RulesAllow(xyjson_find(lib, "rules"), features)) {
        continue;
      }
      void* dls = xyjson_find(lib, "downloads");
      if (dls == nullptr) {
        continue;
      }
      void* artifact = xyjson_find(dls, "artifact");
      if (artifact == nullptr) {
        continue;
      }
      McLibraryEntry entry;
      GetStr(lib, "name", entry.name);
      GetStr(artifact, "path", entry.path);
      GetStr(artifact, "url", entry.url);
      GetStr(artifact, "sha1", entry.sha1);
      long long size = 0;
      if (GetInt(artifact, "size", size)) {
        entry.size = static_cast<int64_t>(size);
      }
      if (entry.url.empty() || entry.path.empty()) {
        continue;
      }
      out.libraries.push_back(std::move(entry));
    }
  }

  void* args = xyjson_find(root, "arguments");
  if (args != nullptr) {
    ParseArgumentList(xyjson_find(args, "jvm"), out.jvm_template, features);
    ParseArgumentList(xyjson_find(args, "game"), out.game_template, features);
  }
  if (out.game_template.empty()) {
    return fail("version json 缺少 arguments.game（旧版 minecraftArguments 暂不支持）");
  }

  xyjson_free(root);
  return true;
}

std::string SubstitutePlaceholders(
    const std::string& input,
    const std::vector<std::pair<std::string, std::string>>& vars) {
  std::string out = input;
  for (const auto& kv : vars) {
    const std::string token = "${" + kv.first + "}";
    size_t pos = 0;
    while ((pos = out.find(token, pos)) != std::string::npos) {
      out.replace(pos, token.size(), kv.second);
      pos += kv.second.size();
    }
  }
  return out;
}

}  // namespace xyl
