// XYL 客户端 · Minecraft 版本描述解析与依赖规划。
//
// 直接使用 CEF 内建的 CefParseJSON 解析官方 version json，不引入第三方
// JSON 库。解析结果只描述「需要哪些文件、用什么参数启动」，不做任何网络
// 与磁盘写入，便于单元式自测。
#pragma once

#include <cstdint>
#include <string>
#include <vector>

namespace xyl {

struct McLibraryEntry {
  std::string name;   // group:artifact:version
  std::string path;   // 相对 libraries 根的路径
  std::string url;    // 下载地址
  std::string sha1;   // 期望 sha1（小写）
  int64_t size = 0;
};

struct McVersion {
  std::string id;
  std::string main_class;
  std::string assets_id;  // assetIndex.id
  int java_major = 8;

  std::string client_url;
  std::string client_sha1;
  int64_t client_size = 0;

  // 资源索引（assets/indexes/<id>.json）
  std::string asset_index_url;
  int64_t asset_index_size = 0;

  // 已按 rules 过滤（仅保留 Windows x64 可用项），顺序保持官方原序。
  std::vector<McLibraryEntry> libraries;

  // jvm / game 参数模板：已展开 rules，但 ${xxx} 占位符仍保留原样。
  std::vector<std::string> jvm_template;
  std::vector<std::string> game_template;
};

// 解析 version json。失败时返回 false 并写出 error。
bool ParseVersionJson(const std::string& json,
                      McVersion& out,
                      std::string& error);

// 把 ${key} 替换为 vars 中的值；未知占位符保持原样（利于暴露问题）。
std::string SubstitutePlaceholders(
    const std::string& input,
    const std::vector<std::pair<std::string, std::string>>& vars);

}  // namespace xyl
