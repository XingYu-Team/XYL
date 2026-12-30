// bin_extractor.h —— XYL.exe 内嵌运行时（RCDATA 101 = rc.zip）的一次性解包入口。
#pragma once

#include <string>

// 确保 <exe_dir>\XYLData\bin 存在：
//   · 已存在 bin 目录 → 直接返回 true（不检查/不覆盖/不删除）；
//   · 不存在 → 读取 XYL.exe 内嵌 RCDATA 101（rc.zip），校验 ZIP 结构与路径安全后流式解压到
//     唯一临时目录 <XYLData>\.bin-extract-<pid>[-n]，全部成功后原子改名为 bin；
//     失败清理临时目录并保持原状（绝不留下半成品 bin）。
//   · 并发：若改名时 bin 已被其他实例/进程创建，则采用已存在的 bin 并清理自己的临时目录。
// 成功返回 true 且 error 为空；失败返回 false 并把中文可读原因写入 error（调用方 MessageBoxW 展示）。
bool EnsureEmbeddedBin(const std::wstring& exe_dir, std::wstring& error);
