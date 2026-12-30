/* PluginKit host - minimal inline hook engine, x86 and x64 (sandbox B layer).
 *
 * SPEC.md 14.3 / 14.4.  This is NOT a security boundary (14.0): the plugin can
 * restore the patched bytes, call ntdll!NtCreateFile directly or use the
 * `syscall` instruction.  It only makes the common call sites of the sandboxed
 * APIs visible/controllable, so misuse is caught and auditable.
 *
 * Mechanism: patch the head of the target with a jump; a trampoline holds the
 * displaced instructions followed by a jump back to target + displacedLen.
 * Every detour calls the original through the trampoline, never through the
 * patched function (no recursion).
 *
 * x86 uses `E9 rel32` in both directions (one shared trampoline page).  x64
 * cannot: the exe image and the system DLLs are further apart than rel32 can
 * reach, so the patch goes through a near island / absolute jump and RIP-relative
 * operands in the prologue are relocated.  See pk_hook.cpp for the details.
 *
 * Caveats that are checked, not ignored:
 *  * The target's first byte is already 0xE9 (or 0xEB) -> somebody else hooked
 *    it (CEF, an anti-virus).  Sharing one function with a second hook breaks
 *    both, so that API is skipped with a WARN (SPEC 14.4).
 *  * The displaced prologue must be a whole number of instructions and must not
 *    contain a relative branch/call: those are not relocated here, so the API
 *    is skipped instead of producing a wrong trampoline.
 */
#ifndef PKHOST_SANDBOX_PK_HOOK_H
#define PKHOST_SANDBOX_PK_HOOK_H

#include <stddef.h>

namespace pkhost {
namespace sandbox {

enum {
  /* Longer than any prologue we are willing to displace.  x86 only ever needs 5
   * (a `E9 rel32`) but stalls at 2-3 whole instructions; x64 may need 14 bytes
   * for the absolute jump form (`FF 25` + imm64) plus one more instruction.
   * Raising this does not change the x86 code path. */
  kHookMaxPrologue = 32
};

struct HookSlot {
  const char*   moduleName;  /* "kernel32.dll" */
  const char*   procName;    /* "CreateFileW" */
  void*         replace;     /* our detour; same calling convention as target */
  void*         target;       /* resolved function address (filled in) */
  void*         trampoline;   /* callable original (filled in) */
  unsigned char original[kHookMaxPrologue];
  unsigned char displaced;    /* bytes actually overwritten (>= 5) */
  bool          installed;
  const char*   skipReason;   /* human readable reason when not installed */
};

/* Length of the single instruction starting at `p` (x86 or x64), or 0 when the
 * bytes cannot be decoded by the deliberately small decoder.  Returning 0 is how
 * an unsupported prologue turns into "skip this API" instead of corruption. */
size_t HookInsnLen(const unsigned char* p, size_t avail);

/* Install the patch for `slot`.  Returns false with slot->skipReason set on any
 * failure; never throws, never crashes on an unreadable page. */
bool HookInstall(HookSlot* slot);

/* Same, but for an address the caller already resolved (any executable range,
 * not only an export of a loaded module).  HookInstall() is this plus the
 * module/export lookup; exposed so a test can aim at a synthetic prologue.
 * `slot->moduleName` / `procName` are only used for the log lines. */
bool HookInstallAt(HookSlot* slot, void* target);

/* Restore the original bytes (safe to call on a slot that never installed). */
void HookRemove(HookSlot* slot);

/* How many slots are currently patched (diagnostics/tests). */
int HookInstalledCount();

} /* namespace sandbox */
} /* namespace pkhost */

#endif /* PKHOST_SANDBOX_PK_HOOK_H */
