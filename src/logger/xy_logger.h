// XYL · XY.Logger.dll —— 分级日志
//
// 跨 DLL 只用 const char*，内部由本模块分配/释放。
#pragma once

#include "../shared/xyl_export.h"

namespace XY::Log {

enum Level {
  kDebug = 0,
  kInfo = 1,
  kWarn = 2,
  kError = 3,
};

// 初始化：日志写到 <exe>/XYLData/Config/logs/xyl.log（目录不存在会自动创建）
XYLOGGER_API bool Init();
XYLOGGER_API void Shutdown();

// flush: 立即落盘（错误路径建议 true）
XYLOGGER_API void Write(int level, const char* tag, const char* text,
                        bool flush);

XYLOGGER_API void SetMinLevel(int level);
XYLOGGER_API void SetConsoleMirror(bool on);

inline void Debug(const char* tag, const char* text) {
  Write(kDebug, tag, text, false);
}
inline void Info(const char* tag, const char* text) {
  Write(kInfo, tag, text, false);
}
inline void Warn(const char* tag, const char* text) {
  Write(kWarn, tag, text, true);
}
inline void Error(const char* tag, const char* text) {
  Write(kError, tag, text, true);
}

}  // namespace XY::Log
