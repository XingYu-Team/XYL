/* XYL embedded plugin-runtime acceptance smoke (pure C, no CEF, no pkmgr).
 *
 * Baseline: D:\Backup\Plugin.System\pluginkit\tests\embed_smoke.c (adapted for XYL).
 * Scope: prove the embedded path alone (link pkembed only, no pkmgr, no ctl pipe,
 * no log file) can create/start the runtime, reach "hello" ready, call echo/add/kv,
 * exercise NEED_BUFFER, read Status, reject an unknown id, and stop/destroy cleanly
 * without leaving a pkhost.exe child behind.
 *
 * Deliberately NOT covered here: CEF, XYL.exe, the game launcher, pkmgr, ctl pipe.
 * Do not launch XYL.exe or the server from this test.
 *
 * Usage: embed_smoke.exe <plugin_dir> [host_path]
 *   plugin_dir : directory whose direct subdirectories contain plugin.ini
 *                (must contain the PluginKit "hello" sample plugin).
 *   host_path  : optional pkhost.exe path; omit to use the runtime default
 *                (next to pkembed.dll).
 *
 * Exit code: 0 = all checks passed; 1 = at least one assertion failed;
 *            2 = usage / API-version / PkEmbedCreate initialization error.
 */
#define _CRT_SECURE_NO_WARNINGS 1
#include <windows.h>
#include <tlhelp32.h>

#include <stdio.h>
#include <string.h>
#include <stdlib.h>
#include <wchar.h>

#include "pk_embed.h"

/* Runtime host image name to hunt for. Override at compile time if the XYL
 * port renames the child process, e.g. /DPKHOST_EXE_NAME=\"xyl_pkhost.exe\". */
#ifndef PKHOST_EXE_NAME
#define PKHOST_EXE_NAME "pkhost.exe"
#endif

#define EMBED_SESSION_PREFIX "xyl-embedsmoke-"

static int g_failed = 0;
static int g_checks = 0;

static void check(int cond, const char* what) {
  ++g_checks;
  if (cond) {
    printf("  PASS  %s\n", what);
  } else {
    printf("  FAIL  %s\n", what);
    g_failed = 1;
  }
}

/* Flat map text: "k=v;k=v" (PluginKit FlattenText; sorted keys, no spaces).
 * Match one complete field so "sum=7" cannot accidentally match "sum=70". */
static int FlatHasField(const char* text, const char* key, const char* value) {
  const size_t klen = strlen(key);
  const size_t vlen = strlen(value);
  const char* p;
  if (text == NULL || key == NULL || value == NULL) return 0;
  p = text;
  while (*p != '\0') {
    const char* end = strchr(p, ';');
    const size_t len = (end != NULL) ? (size_t)(end - p) : strlen(p);
    if (len >= klen + 1 && strncmp(p, key, klen) == 0 && p[klen] == '=') {
      const char* v = p + klen + 1;
      const size_t actual = len - klen - 1;
      if (actual == vlen && strncmp(v, value, vlen) == 0) return 1;
    }
    if (end == NULL) break;
    p = end + 1;
  }
  return 0;
}

/* Extract one scalar field from flat map text ("k=v;k=v") into out. Returns 1 on hit. */
static int FlatGetValue(const char* text, const char* key, char* out, size_t out_cap) {
  const size_t klen = strlen(key);
  const char* p;
  if (text == NULL || key == NULL || out == NULL || out_cap == 0) return 0;
  out[0] = '\0';
  p = text;
  while (*p != '\0') {
    const char* end = strchr(p, ';');
    const size_t len = (end != NULL) ? (size_t)(end - p) : strlen(p);
    if (len >= klen + 1 && strncmp(p, key, klen) == 0 && p[klen] == '=') {
      const size_t vlen = len - klen - 1;
      const size_t copy = (vlen < out_cap - 1) ? vlen : (out_cap - 1);
      memcpy(out, p + klen + 1, copy);
      out[copy] = '\0';
      return 1;
    }
    if (end == NULL) break;
    p = end + 1;
  }
  return 0;
}

/* Path comparison helpers for XYL_ROOT_DIR checks: case-insensitive, trailing
 * separators ignored (the runtime strips trailing slashes from XYL_ROOT_DIR
 * when resolving exe_dir, and config_dir = <root>\XYLData\Config). */
static size_t TrimTrailingSlashLen(const char* s) {
  size_t n = (s != NULL) ? strlen(s) : 0;
  while (n > 1 && (s[n - 1] == '\\' || s[n - 1] == '/')) --n;
  return n;
}

static int PathEqualsNoCase(const char* a, const char* b) {
  size_t na;
  size_t nb;
  if (a == NULL || b == NULL) return 0;
  na = TrimTrailingSlashLen(a);
  nb = TrimTrailingSlashLen(b);
  return na == nb && na > 0 && _strnicmp(a, b, na) == 0;
}

static int PathStartsWithNoCase(const char* path, const char* prefix) {
  size_t npre;
  if (path == NULL || prefix == NULL) return 0;
  npre = TrimTrailingSlashLen(prefix);
  if (npre == 0) return 0;
  if (_strnicmp(path, prefix, npre) != 0) return 0;
  return path[npre] == '\0' || path[npre] == '\\' || path[npre] == '/';
}

/* argv strings are ANSI (or UTF-8 when launched with a UTF-8 manifest); prefer
 * strict UTF-8, fall back to the active ANSI code page. */
static int ToWideAuto(const char* s, wchar_t* out, size_t cap) {
  int n = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, s, -1, out, (int)cap);
  if (n > 0) return n;
  return MultiByteToWideChar(CP_ACP, 0, s, -1, out, (int)cap);
}

/* Second positional arg: old usage was host_path (pkhost.exe). To keep that
 * working while also allowing "plugins ..\out" (xyl_root without a host path),
 * treat *.exe or an existing file as host_path and anything else as xyl_root. */
static int LooksLikeHostPath(const char* s) {
  size_t n;
  DWORD attr;
  if (s == NULL || s[0] == '\0') return 0;
  n = strlen(s);
  if (n >= 4 && _stricmp(s + n - 4, ".exe") == 0) return 1;
  attr = GetFileAttributesA(s);
  if (attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_DIRECTORY) == 0) return 1;
  return 0;
}

/* PkEmbedList returns one line per plugin; require both id and state in the SAME line. */
static int ListLineHas(const char* list, const char* id, const char* state) {
  char line[2048];
  const char* p;
  if (list == NULL) return 0;
  p = list;
  while (*p != '\0') {
    const char* nl = strchr(p, '\n');
    size_t len = (nl != NULL) ? (size_t)(nl - p) : strlen(p);
    if (len > 0 && p[len - 1] == '\r') --len;
    if (len < sizeof(line)) {
      memcpy(line, p, len);
      line[len] = '\0';
      if (FlatHasField(line, "id", id) && FlatHasField(line, "state", state)) {
        return 1;
      }
    }
    if (nl == NULL) break;
    p = nl + 1;
  }
  return 0;
}

/* Count direct pkhost children of this process (ignores unrelated instances on the machine).
 *
 * IMPORTANT: use the explicit WIDE Toolhelp struct/functions plus _wcsicmp.
 * The XYL CMake target defines UNICODE/_UNICODE. Before this fix the code used
 * the unsuffixed PROCESSENTRY32 / Process32First macro (which become W) but
 * compared pe.szExeFile with the narrow _stricmp(PKHOST_EXE_NAME); that only
 * compared the first byte and the count was always 0. The Windows SDK has no
 * PROCESSENTRY32A (ANSI Toolhelp uses the unsuffixed names only when UNICODE
 * is off), so we pin the W variants and widen PKHOST_EXE_NAME (always a narrow
 * UTF-8 macro) on every call. Identical behavior with UNICODE on or off. */
static int CountOwnPkhostChildren(void) {
  int count = 0;
  const DWORD self = GetCurrentProcessId();
  HANDLE snap;
  PROCESSENTRY32W pe;
  wchar_t want[128];
  if (MultiByteToWideChar(CP_UTF8, 0, PKHOST_EXE_NAME, -1, want,
                          (int)(sizeof(want) / sizeof(want[0]))) <= 0) {
    return -1;
  }
  snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
  if (snap == INVALID_HANDLE_VALUE) return -1;
  pe.dwSize = sizeof(pe);
  if (Process32FirstW(snap, &pe)) {
    do {
      if (pe.th32ParentProcessID == self &&
          _wcsicmp(pe.szExeFile, want) == 0) {
        ++count;
      }
    } while (Process32NextW(snap, &pe));
  }
  CloseHandle(snap);
  return count;
}

/* Poll PkEmbedList until <id> is listed with state=ready. Returns 1 on success. */
static int WaitReady(PkEmbed* e, const char* id, int timeoutMs) {
  const int kStepMs = 100;
  int waited = 0;
  char buf[8192];
  while (waited <= timeoutMs) {
    uint32_t need = 0;
    buf[0] = '\0';
    if (PkEmbedList(e, buf, (uint32_t)sizeof(buf), &need) == PK_OK &&
        ListLineHas(buf, id, "ready")) {
      return 1;
    }
    Sleep(kStepMs);
    waited += kStepMs;
  }
  return 0;
}

int main(int argc, char** argv) {
  PkEmbedConfigV1 cfg;
  PkEmbed* e = NULL;
  char err[512];
  char out[4096];
  char session[96];
  char kv_key[96];
  char kv_value[64];
  char exe_dir_buf[2048];
  char config_dir_buf[2048];
  wchar_t root_wide[1024];
  const char* host_path_arg = NULL;
  const char* root_arg = NULL;
  int has_root = 0;
  uint32_t need = 0;
  int rc;

  if (argc < 2 || argc > 4) {
    fprintf(stderr, "usage: %s <plugin_dir> [host_path] [xyl_root]\n", argv[0]);
    fprintf(stderr, "       %s <plugin_dir> <xyl_root>   (2nd arg is not *.exe/existing file)\n", argv[0]);
    return 2;
  }
  if (argc == 3) {
    if (argv[2][0] != '\0') {
      if (LooksLikeHostPath(argv[2])) {
        host_path_arg = argv[2];
      } else {
        root_arg = argv[2];
        has_root = 1;
      }
    }
  } else if (argc >= 4) {
    if (argv[2][0] != '\0') host_path_arg = argv[2];
    if (argv[3][0] != '\0') {
      root_arg = argv[3];
      has_root = 1;
    }
  }

  /* XYL_ROOT_DIR must be set before PkEmbedCreate: pkhost (and hello) inherit
   * this process environment and resolve xyos_exe_dir/config_dir from it. */
  if (has_root) {
    if (ToWideAuto(root_arg, root_wide, sizeof(root_wide) / sizeof(root_wide[0])) <= 0) {
      printf("  FAIL  convert xyl_root to UTF-16: %s\n", root_arg);
      return 2;
    }
    if (!SetEnvironmentVariableW(L"XYL_ROOT_DIR", root_wide)) {
      printf("  FAIL  SetEnvironmentVariableW(XYL_ROOT_DIR) failed: %s\n", root_arg);
      return 2;
    }
  }

  printf("[1] API version handshake\n");
  if (PkEmbedApiVersion() != PK_EMBED_API_VERSION) {
    printf("  FAIL  dll api=%u header api=%u\n", (unsigned)PkEmbedApiVersion(),
           (unsigned)PK_EMBED_API_VERSION);
    return 2;
  }
  printf("  PASS  api=%u\n", (unsigned)PkEmbedApiVersion());

  /* Unique session per process: avoids pipe/log/session collisions with any
   * previous or concurrent embed_smoke / pkmgr instance. */
  _snprintf(session, sizeof(session), EMBED_SESSION_PREFIX "%lu",
            (unsigned long)GetCurrentProcessId());
  session[sizeof(session) - 1] = '\0';
  _snprintf(kv_key, sizeof(kv_key), EMBED_SESSION_PREFIX "kv-%lu",
            (unsigned long)GetCurrentProcessId());
  kv_key[sizeof(kv_key) - 1] = '\0';
  _snprintf(kv_value, sizeof(kv_value), "kv-%lu", (unsigned long)GetCurrentProcessId());
  kv_value[sizeof(kv_value) - 1] = '\0';

  memset(&cfg, 0, sizeof(cfg));
  cfg.struct_size = (uint32_t)sizeof(PkEmbedConfigV1);
  cfg.api_version = PK_EMBED_API_VERSION;
  cfg.plugin_dir = argv[1];
  cfg.host_path = host_path_arg;
  cfg.session = session;
  cfg.log_dir = NULL;   /* embedded mode must not need log files */
  cfg.enable_ctl = 0;   /* key: no named control pipe at all */
  cfg.auto_start = 1;
  cfg.rpc_timeout_ms = 8000;
  cfg.log_min_level = -1;

  printf("[2] create + start (enable_ctl=0, log_dir=NULL, session=%s)\n", session);
  if (has_root) {
    printf("        XYL_ROOT_DIR=%s\n", root_arg);
  }
  check(cfg.enable_ctl == 0 && cfg.log_dir == NULL,
        "config: enable_ctl=0 and log_dir=NULL");
  err[0] = '\0';
  rc = PkEmbedCreate(&cfg, &e, err, (uint32_t)sizeof(err));
  check(rc == PK_OK && e != NULL, "PkEmbedCreate");
  if (rc != PK_OK || e == NULL) {
    printf("        err=%s rc=%d\n", err, rc);
    return 2;
  }
  rc = PkEmbedStart(e);
  check(rc == PK_OK, "PkEmbedStart");
  if (rc != PK_OK) {
    printf("        lastError=%s\n", PkEmbedLastError(e));
    PkEmbedDestroy(&e);
    return 1;
  }

  printf("[3] wait for hello to reach ready (no ctl pipe)\n");
  check(WaitReady(e, "hello", 15000) == 1, "hello reached ready");
  check(CountOwnPkhostChildren() >= 1, "pkhost.exe child process exists");

  printf("[4] PkEmbedCall hello.echo\n");
  need = 0;
  out[0] = '\0';
  rc = PkEmbedCall(e, "hello", "echo", "text=embed-hi", out, (uint32_t)sizeof(out), &need);
  printf("        rc=%d need=%u out=%s\n", rc, (unsigned)need, out);
  check(rc == PK_OK && FlatHasField(out, "text", "embed-hi"),
        "echo returned the text");

  printf("[5] PkEmbedCall hello.add\n");
  need = 0;
  out[0] = '\0';
  rc = PkEmbedCall(e, "hello", "add", "a=3;b=4", out, (uint32_t)sizeof(out), &need);
  printf("        rc=%d need=%u out=%s\n", rc, (unsigned)need, out);
  check(rc == PK_OK && FlatHasField(out, "sum", "7"), "add returned sum=7");

  printf("[6] PkEmbedCall hello.kv.roundtrip\n");
  {
    char args[256];
    _snprintf(args, sizeof(args), "key=%s;value=%s", kv_key, kv_value);
    args[sizeof(args) - 1] = '\0';
    need = 0;
    out[0] = '\0';
    rc = PkEmbedCall(e, "hello", "kv.roundtrip", args, out, (uint32_t)sizeof(out), &need);
    printf("        rc=%d need=%u out=%s\n", rc, (unsigned)need, out);
    check(rc == PK_OK && FlatHasField(out, "roundtrip", "true") &&
              FlatHasField(out, "value", kv_value),
          "kv.roundtrip read back the written value");
  }

  printf("[7] PK_EMBED_NEED_BUFFER path (4-byte buffer)\n");
  {
    char tiny[4];
    uint32_t need2 = 0;
    tiny[0] = '\0';
    rc = PkEmbedCall(e, "hello", "echo", "text=embed-hi", tiny, (uint32_t)sizeof(tiny),
                     &need2);
    check(rc == PK_EMBED_NEED_BUFFER && need2 > (uint32_t)sizeof(tiny),
          "NEED_BUFFER + out_need filled");
  }

  printf("[8] PkEmbedStatus hello / unknown id\n");
  need = 0;
  out[0] = '\0';
  rc = PkEmbedStatus(e, "hello", out, (uint32_t)sizeof(out), &need);
  printf("        rc=%d out=%s\n", rc, out);
  check(rc == PK_OK && FlatHasField(out, "state", "ready"), "status shows ready");
  check(PkEmbedStatus(e, "no_such_plugin", out, (uint32_t)sizeof(out), &need) ==
            PK_E_NOT_FOUND,
        "unknown id returns PK_E_NOT_FOUND");

  printf("[9] PkEmbedCall hello.capi.info (direct C ABI)\n");
  need = 0;
  out[0] = '\0';
  rc = PkEmbedCall(e, "hello", "capi.info", "", out, (uint32_t)sizeof(out), &need);
  printf("        rc=%d need=%u out=%s\n", rc, (unsigned)need, out);
  check(rc == PK_OK, "capi.info call succeeded");
  check(rc == PK_OK && FlatHasField(out, "os_abi", "1"), "capi.info os_abi=1");
  check(rc == PK_OK && FlatHasField(out, "json_abi", "1"), "capi.info json_abi=1");
  check(rc == PK_OK && FlatHasField(out, "json_ok", "1"), "capi.info json_ok=1");
  check(rc == PK_OK && FlatHasField(out, "json_key", "xyl"), "capi.info json_key=xyl");
  if (has_root) {
    exe_dir_buf[0] = '\0';
    config_dir_buf[0] = '\0';
    FlatGetValue(out, "exe_dir", exe_dir_buf, sizeof(exe_dir_buf));
    FlatGetValue(out, "config_dir", config_dir_buf, sizeof(config_dir_buf));
    printf("        exe_dir=%s\n        config_dir=%s\n", exe_dir_buf, config_dir_buf);
    check(rc == PK_OK && exe_dir_buf[0] != '\0' &&
              PathEqualsNoCase(exe_dir_buf, root_arg),
          "capi.info exe_dir equals xyl_root");
    check(rc == PK_OK && config_dir_buf[0] != '\0' &&
              PathStartsWithNoCase(config_dir_buf, root_arg),
          "capi.info config_dir starts with xyl_root");
  }

  printf("[10] stop + destroy\n");
  rc = PkEmbedStop(e, 15000);
  check(rc == PK_OK, "PkEmbedStop");
  check(PkEmbedIsStarted(e) == 0, "IsStarted()==0 after stop");
  PkEmbedDestroy(&e);
  check(e == NULL, "PkEmbedDestroy nulled the handle");

  printf("[11] no pkhost.exe left behind\n");
  {
    int left = -1;
    int tries = 0;
    /* Give the child up to 5 s to finish exiting after Stop/Destroy. */
    while (tries < 50) {
      left = CountOwnPkhostChildren();
      if (left == 0) break;
      Sleep(100);
      ++tries;
    }
    printf("        leftover pkhost.exe children = %d\n", left);
    check(left == 0, "no orphan pkhost.exe after destroy");
  }

  printf("\nRESULT: %s (%d checks, %d failed)\n",
         g_failed ? "FAILED" : "ALL PASSED", g_checks, (g_failed ? 1 : 0));
  return g_failed ? 1 : 0;
}
