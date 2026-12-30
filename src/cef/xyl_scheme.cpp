#include "xyl_scheme.h"

#include <cstdio>
#include <string>
#include <vector>

#include "include/cef_browser.h"
#include "include/cef_frame.h"
#include "include/cef_parser.h"
#include "include/cef_request.h"
#include "include/cef_resource_handler.h"
#include "include/cef_response.h"
#include "xyl_common.h"
#include "../logger/xy_logger.h"

namespace xyl {
namespace {

const char kSchemeName[] = "xyl-app";

// 内存中的响应处理器：内容在构造时一次读入，Read 时按块吐出。
//
// 注意：CefResponse::SetMimeType 只接受纯 MIME 类型（如 "text/html"）。
// 若把 "text/html; charset=utf-8" 塞进 SetMimeType，Chromium 会认为类型非法，
// HTML 不会被解析，页面表现为全黑且不会发起子资源（css/js）请求。
// charset 必须通过 Content-Type 响应头单独声明。
class MemoryResourceHandler : public CefResourceHandler {
 public:
  MemoryResourceHandler(int status,
                        const std::string& mime,
                        const std::string& content_type,
                        std::vector<char> data)
      : status_(status),
        mime_(mime),
        content_type_(content_type),
        data_(std::move(data)),
        offset_(0) {}

  bool Open(CefRefPtr<CefRequest> request,
            bool& handle_request,
            CefRefPtr<CefCallback> callback) override {
    (void)request;
    (void)callback;
    handle_request = true;
    return true;
  }

  void GetResponseHeaders(CefRefPtr<CefResponse> response,
                          int64& response_length,
                          CefString& redirectUrl) override {
    (void)redirectUrl;
    response->SetStatus(status_);
    response->SetMimeType(mime_);
    if (!content_type_.empty()) {
      response->SetHeaderByName("Content-Type", content_type_, true);
    }
    response->SetHeaderByName("Cache-Control", "no-store", false);
    response_length = static_cast<int64>(data_.size());
  }

  bool Read(void* data_out,
            int bytes_to_read,
            int& bytes_read,
            CefRefPtr<CefResourceReadCallback> callback) override {
    (void)callback;
    const size_t remain = data_.size() - offset_;
    if (remain == 0u) {
      bytes_read = 0;
      return false;
    }
    size_t n = static_cast<size_t>(bytes_to_read);
    if (n > remain) {
      n = remain;
    }
    memcpy(data_out, data_.data() + offset_, n);
    offset_ += n;
    bytes_read = static_cast<int>(n);
    return true;
  }

  void Cancel() override {}

 private:
  int status_;
  std::string mime_;
  std::string content_type_;
  std::vector<char> data_;
  size_t offset_;

  IMPLEMENT_REFCOUNTING(MemoryResourceHandler);
  DISALLOW_COPY_AND_ASSIGN(MemoryResourceHandler);
};

CefRefPtr<CefResourceHandler> MakeTextResponse(int status,
                                              const std::string& text) {
  std::vector<char> data(text.begin(), text.end());
  return new MemoryResourceHandler(status, "text/plain",
                                   "text/plain; charset=utf-8",
                                   std::move(data));
}

// 是否需要附加 charset 声明。
bool IsTextLike(const std::string& mime) {
  return mime == "text/html" || mime == "text/css" ||
         mime == "text/javascript" || mime == "application/json" ||
         mime == "text/plain" || mime == "image/svg+xml";
}

// 从路径里取小写扩展名（不含点）。
std::string LowerExtension(const std::string& path) {
  const size_t slash = path.find_last_of('/');
  const std::string name =
      (slash == std::string::npos) ? path : path.substr(slash + 1);
  const size_t dot = name.find_last_of('.');
  if (dot == std::string::npos || dot + 1 >= name.size()) {
    return std::string();
  }
  std::string ext = name.substr(dot + 1);
  for (char& c : ext) {
    if (c >= 'A' && c <= 'Z') {
      c = static_cast<char>(c - 'A' + 'a');
    }
  }
  return ext;
}

class AppSchemeFactory : public CefSchemeHandlerFactory {
 public:
  CefRefPtr<CefResourceHandler> Create(CefRefPtr<CefBrowser> browser,
                                       CefRefPtr<CefFrame> frame,
                                       const CefString& scheme_name,
                                       CefRefPtr<CefRequest> request) override {
    (void)browser;
    (void)frame;
    (void)scheme_name;

    const std::string url = request->GetURL().ToString();
    CefURLParts parts;
    if (!CefParseURL(CefString(url), parts)) {
      XY::Log::Writef("[dbg] scheme Create: %s -> bad url\n", url.c_str());
      return MakeTextResponse(400, "XYL: 无法解析 URL\n");
    }

    std::string path = CefString(&parts.path).ToString();
    if (path.empty() || path == "/") {
      path = "/index.html";
    }

    if (path.find("..") != std::string::npos) {
      XY::Log::Writef("[dbg] scheme Create: %s -> forbidden\n", url.c_str());
      return MakeTextResponse(403, "XYL: 非法路径\n");
    }

    // 新布局：前端静态资源根 = <exe>\\XYLData\\WebUI（URL 仍是 xyl-app://ui/...，host 仅作逻辑标记）
    const std::string webui_root = XY::OS::WebUIDir();
    if (webui_root.empty()) {
      XY::Log::Writef("[dbg] scheme Create: %s -> webui dir unavailable\n", url.c_str());
      return MakeTextResponse(500, "XYL: WebUI 目录不可用\n");
    }
    const std::string full = JoinPath(webui_root, path);
    std::vector<char> data;
    if (!ReadFileBytes(full, data)) {
      XY::Log::Writef("[dbg] scheme Create: %s -> 404 (%s)\n", url.c_str(),
                  full.c_str());
      return MakeTextResponse(404, "XYL: 找不到资源 " + path + "\n");
    }

    const std::string ext = LowerExtension(path);
    const std::string mime = MimeForExtension(ext);
    std::string content_type;
    if (IsTextLike(mime)) {
      content_type = mime + "; charset=utf-8";
    }

    XY::Log::Writef("[dbg] scheme Create: %s -> 200 mime=%s bytes=%zu\n",
                url.c_str(), mime.c_str(), data.size());

    return new MemoryResourceHandler(200, mime, content_type, std::move(data));
  }

  IMPLEMENT_REFCOUNTING(AppSchemeFactory);
};

}  // namespace

CefRefPtr<CefSchemeHandlerFactory> CreateAppSchemeFactory() {
  return new AppSchemeFactory();
}

bool InstallAppScheme() {
  // domain_name 传空表示匹配任意 host 段。
  const bool ok = CefRegisterSchemeHandlerFactory(
      kSchemeName, CefString(), CreateAppSchemeFactory());
  XY::Log::Writef("[dbg] CefRegisterSchemeHandlerFactory = %s\n",
              ok ? "TRUE" : "FALSE");
  return ok;
}

}  // namespace xyl
