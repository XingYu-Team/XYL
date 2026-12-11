// XYL 客户端 · 主窗口宿主（Win32 窗口 + CEF 子浏览器）。
#pragma once

namespace xyl {

// 创建主窗口并在其中挂载浏览器。必须在 CEF UI 线程调用。
bool HostCreateMainWindow();

// 请求关闭浏览器（走 CEF 的正常关闭流程）。
void HostRequestClose();

// ---- 无边框窗口控制（供页面自绘标题栏调用）----

// 开始拖动窗口。实现上借用系统的 HTCAPTION 拖动循环，
// 因此会阻塞到用户松开鼠标为止，调用方不要在 UI 线程同步等待。
void HostBeginDrag();

void HostMinimize();

// 在最大化与还原之间切换。
void HostToggleMaximize();

// 当前是否已最大化。
bool HostIsMaximized();

}  // namespace xyl
