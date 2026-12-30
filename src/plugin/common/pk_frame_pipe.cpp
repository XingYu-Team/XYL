/* PluginKit - named pipe lifecycle: instance creation (restricted per-user +
 * LocalSystem DACL; fail-closed), client connect, close/cleanup and connection
 * state.
 *
 * Split from the former single src/common/pk_frame.cpp.  The pipe DACL was
 * subsequently tightened: the former permissive all-users DACL was removed and
 * replaced with the current process user SID + SYSTEM; there is no permissive
 * default path.  The shared Impl definition lives in pk_frame_internal.h.
 */

#include "pk_frame_internal.h"

#include "pk_log.h"
#include "pk_platform.h"

#include <windows.h>
#include <sddl.h> /* ConvertStringSecurityDescriptorToSecurityDescriptorW (advapi32) */

#include <new>
#include <mutex>
#include <string>
#include <vector>

namespace pk {

/* ------------------------------------------------------------------- naming */

std::string PipeNameForPlugin(const std::string& session, const std::string& pluginId) {
  std::string out = "pluginkit.";
  out += session;
  out += ".";
  out += pluginId;
  return out;
}

std::string PipeNameForControl(const std::string& session) {
  std::string out = "pluginkit.";
  out += session;
  out += ".ctl";
  return out;
}

namespace {

const char kPipePrefix[] = "pluginkit.";
const char kControlLeaf[] = "ctl";
const size_t kPipePrefixLen = sizeof(kPipePrefix) - 1; /* 10 */

bool StartsWithNoCase(const std::string& s, const char* lit, size_t litLen) {
  if (s.size() < litLen) return false;
  for (size_t i = 0; i < litLen; ++i) {
    char a = s[i];
    char b = lit[i];
    if (a >= 'A' && a <= 'Z') a = (char)(a - 'A' + 'a');
    if (b >= 'A' && b <= 'Z') b = (char)(b - 'A' + 'a');
    if (a != b) return false;
  }
  return true;
}

std::wstring WidePipePath(const std::string& pipeName) {
  std::wstring out = L"\\\\.\\pipe\\";
  out += WideFromUtf8(pipeName);
  return out;
}

/* Build the pipe security descriptor from the current process token:
 *   D:P(A;;FA;;;SY)(A;;FA;;;<current-user-SID>)
 * LocalSystem and the current user get Full Access; there is no all-users or
 * Users ACE.  Every token/SID/SDDL step is fail-closed: false + err (and
 * *outSd == NULL) on any error; the default or a looser DACL is never used. */
bool BuildRestrictedPipeSd(PSECURITY_DESCRIPTOR* outSd, std::string* err) {
  if (outSd == NULL) return false;
  *outSd = NULL;
  if (err != NULL) err->clear();

  struct TokenHandle {
    HANDLE h;
    ~TokenHandle() {
      if (h != NULL) CloseHandle(h);
    }
  };
  struct SidStringHandle {
    LPWSTR p;
    ~SidStringHandle() {
      if (p != NULL) LocalFree(p);
    }
  };

  try {
    HANDLE token = NULL;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token) || token == NULL) {
      const DWORD e = GetLastError();
      if (err != NULL) *err = "OpenProcessToken failed: " + LastErrorText(e);
      return false;
    }
    TokenHandle tokenGuard;
    tokenGuard.h = token;

    DWORD needed = 0;
    const BOOL sizeOk = GetTokenInformation(token, TokenUser, NULL, 0, &needed);
    const DWORD sizeErr = sizeOk ? ERROR_SUCCESS : GetLastError();
    if (sizeOk || sizeErr != ERROR_INSUFFICIENT_BUFFER || needed == 0) {
      if (err != NULL) {
        *err = std::string("GetTokenInformation(TokenUser) size query failed: ") +
               (sizeOk ? std::string("unexpected success") : LastErrorText(sizeErr));
      }
      return false;
    }

    BYTE* buffer = new (std::nothrow) BYTE[needed];
    if (buffer == NULL) {
      if (err != NULL) *err = "out of memory while reading token user SID";
      return false;
    }
    DWORD got = 0;
    if (!GetTokenInformation(token, TokenUser, buffer, needed, &got)) {
      const DWORD e = GetLastError();
      delete[] buffer;
      if (err != NULL) *err = "GetTokenInformation(TokenUser) failed: " + LastErrorText(e);
      return false;
    }
    TOKEN_USER* user = reinterpret_cast<TOKEN_USER*>(buffer);
    PSID sid = user->User.Sid;
    if (sid == NULL || !IsValidSid(sid)) {
      delete[] buffer;
      if (err != NULL) *err = "current process token has no valid user SID";
      return false;
    }
    LPWSTR sidText = NULL;
    if (!ConvertSidToStringSidW(sid, &sidText) || sidText == NULL || sidText[0] == L'\0') {
      const DWORD e = GetLastError();
      delete[] buffer;
      if (sidText != NULL) LocalFree(sidText);
      if (err != NULL) *err = "ConvertSidToStringSidW failed: " + LastErrorText(e);
      return false;
    }
    delete[] buffer;
    SidStringHandle sidGuard;
    sidGuard.p = sidText;

    /* The SID text is system-generated, but keep the SDDL assembly strict:
     * only "S-..." with digits/hyphens may be appended (no SDDL metacharacters). */
    bool sidShapeOk = (sidText[0] == L'S' && sidText[1] == L'-');
    for (const wchar_t* p = sidText; sidShapeOk && *p != L'\0'; ++p) {
      if (!((*p >= L'0' && *p <= L'9') || *p == L'-' || *p == L'S')) sidShapeOk = false;
    }
    if (!sidShapeOk) {
      if (err != NULL) *err = "unexpected SID text returned by ConvertSidToStringSidW";
      return false;
    }

    std::wstring sddl = L"D:P(A;;FA;;;SY)(A;;FA;;;";
    sddl += sidText;
    sddl += L")";

    PSECURITY_DESCRIPTOR sd = NULL;
    if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
            sddl.c_str(), SDDL_REVISION_1, &sd, NULL) ||
        sd == NULL) {
      const DWORD e = GetLastError();
      if (sd != NULL) LocalFree(sd);
      if (err != NULL) {
        *err = "ConvertStringSecurityDescriptorToSecurityDescriptorW failed: " +
               LastErrorText(e);
      }
      return false;
    }
    *outSd = sd;
    return true;
  } catch (...) {
    if (err != NULL) *err = "exception while building pipe DACL";
    return false;
  }
}
} /* namespace */

bool ParsePluginPipeName(const std::string& pipeName, std::string* session,
                         std::string* pluginId) {
  if (session != NULL) session->clear();
  if (pluginId != NULL) pluginId->clear();
  if (pipeName.empty()) return false;

  std::string s = pipeName;
  /* Tolerate a fully qualified form: \\.\pipe\pluginkit... */
  const char kDevicePrefix[] = "\\\\.\\pipe\\";
  const size_t kDevicePrefixLen = sizeof(kDevicePrefix) - 1;
  if (StartsWithNoCase(s, kDevicePrefix, kDevicePrefixLen)) {
    s = s.substr(kDevicePrefixLen);
  }
  if (!StartsWithNoCase(s, kPipePrefix, kPipePrefixLen)) return false;

  const std::string rest = s.substr(kPipePrefixLen);
  const size_t dot = rest.find('.');
  if (dot == std::string::npos || dot == 0) return false;

  const std::string sess = rest.substr(0, dot);
  const std::string plugin = rest.substr(dot + 1);
  if (plugin.empty()) return false;
  /* The control channel is not a plugin channel. */
  if (plugin.size() == (sizeof(kControlLeaf) - 1) &&
      StartsWithNoCase(plugin, kControlLeaf, sizeof(kControlLeaf) - 1)) {
    return false;
  }

  if (session != NULL) *session = sess;
  if (pluginId != NULL) *pluginId = plugin;
  return true;
}

/* ------------------------------------------------------------------ lifetime */

PipeChannel::PipeChannel() : impl_(NULL) {
  try {
    impl_ = new (std::nothrow) Impl();
  } catch (...) {
    impl_ = NULL;
  }
}

PipeChannel::~PipeChannel() {
  Close();
  delete impl_;
  impl_ = NULL;
}

/* -------------------------------------------------------------------- server */

PipeChannel* PipeChannel::CreateServer(const std::string& pipeName, uint32_t maxInstances,
                                       std::string* err) {
  if (pipeName.empty()) {
    if (err != NULL) *err = "empty pipe name";
    return NULL;
  }

  const std::wstring full = WidePipePath(pipeName);
  if (full.empty()) {
    if (err != NULL) *err = "pipe name is not valid UTF-8";
    return NULL;
  }

  const DWORD instances =
      (maxInstances == 0) ? (DWORD)PIPE_UNLIMITED_INSTANCES : (DWORD)maxInstances;

  /* --- restricted DACL, fail-closed -------------------------------------
   * The pipe is a local duplex endpoint between pkhost/plugin hosts and the
   * manager.  A permissive all-users DACL would let any local process connect,
   * inject frames or impersonate a plugin host, which is not acceptable for
   * third-party plugins.
   *
   * The DACL is built from the current process token's user SID:
   *   D:P(A;;FA;;;SY)(A;;FA;;;<current-user-SID>)
   * i.e. LocalSystem and the current user get Full Access; there is no
   * all-users / Users / Authenticated-Users ACE.  SE_DACL_PROTECTED (P) keeps
   * inherited ACEs out.  Same-user pkhost and test hosts still connect.
   *
   * Every step (OpenProcessToken, GetTokenInformation, IsValidSid,
   * ConvertSidToStringSidW, ConvertStringSecurityDescriptorToSecurityDescriptorW)
   * is fail-closed: on any error CreateServer returns NULL and writes err.
   * lpSecurityAttributes == NULL (default DACL) is never passed, and no looser
   * descriptor is ever substituted; the former permissive SDDL is gone.
   *
   * Note: this is the pipe DACL only.  Cross-user / elevated-manager setups
   * and mandatory integrity labels are a separate concern; the A-layer sandbox
   * remains off by default.
   * --------------------------------------------------------------------- */
  PSECURITY_DESCRIPTOR sd = NULL;
  std::string sdError;
  if (!BuildRestrictedPipeSd(&sd, &sdError) || sd == NULL) {
    if (sdError.empty()) sdError = "unknown error while building pipe DACL";
    if (err != NULL) *err = "CreateServer: " + sdError;
    LogE("CreateServer: %s (pipe '%s')", sdError.c_str(), pipeName.c_str());
    return NULL;
  }

  SECURITY_ATTRIBUTES sa;
  sa.nLength = sizeof(sa);
  sa.bInheritHandle = FALSE;
  sa.lpSecurityDescriptor = sd;

  /* FILE_FLAG_OVERLAPPED is required for the ConnectNamedPipe + event +
   * timeout pattern used by WaitForClient. */
  HANDLE h = CreateNamedPipeW(
      full.c_str(), PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED,
      PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT, instances,
      65536, /* nOutBufferSize */
      65536, /* nInBufferSize  */
      0,     /* nDefaultTimeOut: wait forever */
      &sa);

  if (h == INVALID_HANDLE_VALUE) {
    const uint32_t createErr = LastError();
    /* CreateNamedPipe copies the descriptor, so it can go away either way. */
    LocalFree(sd);
    if (err != NULL) {
      *err = std::string("CreateNamedPipe failed: ") + LastErrorText(createErr);
    }
    return NULL;
  }

  /* CreateNamedPipeW made its own copy of the security descriptor. */
  LocalFree(sd);

  if (err != NULL) err->clear();

  PipeChannel* ch = new (std::nothrow) PipeChannel();
  if (ch == NULL || ch->impl_ == NULL) {
    CloseHandle(h);
    delete ch;
    if (err != NULL) *err = "out of memory";
    return NULL;
  }

  {
    std::lock_guard<std::mutex> lock(ch->impl_->handleMutex);
    ch->impl_->h = h;
    ch->impl_->server = true;
    ch->impl_->closed = false;
    ch->impl_->connected = false;
  }
  return ch;
}

bool PipeChannel::WaitForClient(uint32_t timeoutMs) {
  if (impl_ == NULL) return false;

  HANDLE h = impl_->Handle();
  if (h == INVALID_HANDLE_VALUE) return false;
  {
    std::lock_guard<std::mutex> lock(impl_->handleMutex);
    if (impl_->connected) return true;
  }
  if (!impl_->server) {
    impl_->SetError("WaitForClient called on a client channel");
    return false;
  }

  HANDLE ev = CreateEventW(NULL, TRUE, FALSE, NULL);
  if (ev == NULL) {
    impl_->SetErrorWin32("CreateEvent failed", LastError());
    return false;
  }

  OVERLAPPED ov;
  ZeroMemory(&ov, sizeof(ov));
  ov.hEvent = ev;

  bool connected = false;
  const BOOL startOk = ConnectNamedPipe(h, &ov);
  if (startOk) {
    connected = true;
  } else {
    const DWORD e = GetLastError();
    if (e == ERROR_PIPE_CONNECTED) {
      connected = true;
    } else if (e != ERROR_IO_PENDING) {
      impl_->SetErrorWin32("ConnectNamedPipe failed", e);
      CloseHandle(ev);
      return false;
    } else {
      const DWORD waitMs = (timeoutMs == 0xFFFFFFFFu) ? INFINITE : (DWORD)timeoutMs;
      const DWORD w = WaitForSingleObject(ev, waitMs);
      if (w == WAIT_OBJECT_0) {
        DWORD got = 0;
        if (GetOverlappedResult(h, &ov, &got, FALSE)) {
          connected = true;
        } else {
          const DWORD e2 = GetLastError();
          if (e2 == ERROR_PIPE_CONNECTED || e2 == ERROR_SUCCESS) {
            connected = true;
          } else {
            impl_->SetErrorWin32("ConnectNamedPipe completion failed", e2);
          }
        }
      } else if (w == WAIT_TIMEOUT) {
        CancelIo(h);
        DWORD got = 0;
        GetOverlappedResult(h, &ov, &got, TRUE); /* drain the cancelled I/O */
        impl_->SetError("WaitForClient timed out");
      } else {
        impl_->SetErrorWin32("WaitForClient wait failed", LastError());
      }
    }
  }

  CloseHandle(ev);

  if (!connected) return false;

  {
    std::lock_guard<std::mutex> lock(impl_->handleMutex);
    impl_->connected = true;
  }
  return true;
}

/* -------------------------------------------------------------------- client */

PipeChannel* PipeChannel::ConnectClient(const std::string& pipeName, uint32_t timeoutMs,
                                        std::string* err) {
  if (pipeName.empty()) {
    if (err != NULL) *err = "empty pipe name";
    return NULL;
  }

  const std::wstring full = WidePipePath(pipeName);
  if (full.empty()) {
    if (err != NULL) *err = "pipe name is not valid UTF-8";
    return NULL;
  }

  const uint64_t start = TickMs();
  const bool infinite = (timeoutMs == 0xFFFFFFFFu);
  const uint64_t limit = infinite ? 0ULL : (uint64_t)timeoutMs;

  HANDLE h = INVALID_HANDLE_VALUE;
  std::string lastErr = "connect failed";

  for (;;) {
    h = CreateFileW(full.c_str(), GENERIC_READ | GENERIC_WRITE, 0, NULL, OPEN_EXISTING,
                    0, NULL);
    if (h != INVALID_HANDLE_VALUE) break;

    const DWORD e = GetLastError();
    if (e == ERROR_PIPE_BUSY) {
      uint64_t elapsed = TickMs() - start;
      uint64_t left = infinite ? 100ULL : (elapsed < limit ? limit - elapsed : 0ULL);
      if (left == 0) {
        lastErr = "pipe is busy (timeout)";
        break;
      }
      DWORD waitMs = (DWORD)(left > 100ULL ? 100ULL : left);
      if (!WaitNamedPipeW(full.c_str(), waitMs)) {
        /* fall through: retry or time out below */
      }
      lastErr = "pipe is busy";
    } else {
      lastErr = std::string("CreateFile failed: ") + LastErrorText((uint32_t)e);
      /* ERROR_FILE_NOT_FOUND: the server may not have created the instance yet. */
    }

    if (!infinite && (TickMs() - start) >= limit) break;
    Sleep(20);
  }

  if (h == INVALID_HANDLE_VALUE) {
    if (err != NULL) *err = lastErr;
    return NULL;
  }

  PipeChannel* ch = new (std::nothrow) PipeChannel();
  if (ch == NULL || ch->impl_ == NULL) {
    CloseHandle(h);
    delete ch;
    if (err != NULL) *err = "out of memory";
    return NULL;
  }

  {
    std::lock_guard<std::mutex> lock(ch->impl_->handleMutex);
    ch->impl_->h = h;
    ch->impl_->server = false;
    ch->impl_->closed = false;
    ch->impl_->connected = true;
  }
  if (err != NULL) err->clear();
  return ch;
}

/* -------------------------------------------------------------------- state */

bool PipeChannel::connected() const {
  if (impl_ == NULL) return false;
  std::lock_guard<std::mutex> lock(impl_->handleMutex);
  return impl_->connected && !impl_->closed && impl_->h != INVALID_HANDLE_VALUE;
}

bool PipeChannel::valid() const {
  if (impl_ == NULL) return false;
  std::lock_guard<std::mutex> lock(impl_->handleMutex);
  return !impl_->closed && impl_->h != INVALID_HANDLE_VALUE;
}

void PipeChannel::Close() {
  if (impl_ == NULL) return;
  HANDLE h = INVALID_HANDLE_VALUE;
  {
    std::lock_guard<std::mutex> lock(impl_->handleMutex);
    h = impl_->h;
    impl_->h = INVALID_HANDLE_VALUE;
    impl_->connected = false;
    impl_->closed = true;
  }
  if (h != INVALID_HANDLE_VALUE) CloseHandle(h);

  /* Drop any half-assembled frame.  try_to_lock on purpose: a reader may be
   * inside RecvFrame, and Close() must never wait for it.  If the lock is
   * busy, that reader clears the state itself on its way out (it re-checks the
   * handle every poll iteration, sees the channel closed, and clears). */
  {
    std::unique_lock<std::mutex> lock(impl_->recvMutex, std::try_to_lock);
    if (lock.owns_lock()) impl_->ClearRecvState();
  }
}

const std::string& PipeChannel::error() const {
  static const std::string kEmpty;
  if (impl_ == NULL) return kEmpty;
  return impl_->err;
}
} /* namespace pk */
