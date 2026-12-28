// XYL · XingYu.CEF.API.dll 内部接口（仅本 DLL 内使用）
#pragma once

namespace XyCefInternal {

// 设置/读取主窗口句柄（窗口控制命令需要）
void SetParentWindow(void* hwnd);
void* ParentWindow();

// 处理窗口控制命令（/xyl/window/*）。命中返回 true，并已调用 callback。
bool HandleWindowCommand(const char* path, void* callback);

// 转交外部注册的处理器。返回 1 表示已接管。
int DispatchExternalCommand(const char* path, const char* body, void* browser,
                            void* callback);

}  // namespace XyCefInternal
