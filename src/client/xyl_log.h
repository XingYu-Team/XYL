// XYL 客户端 · 日志转发层
//
// 目的：把原先散落的 std::printf 统一收拢到 XY.Logger，
// 同时保留 stdout 镜像（端到端验证依赖 stdout 里这些行）。
// 调用点只需把 std::printf 换成 xyl::LogFormat，格式串保持不变。
#pragma once

namespace xyl {

// printf 风格，写入日志并镜像到 stdout。内部已 flush。
void LogFormat(const char* fmt, ...);

}  // namespace xyl
