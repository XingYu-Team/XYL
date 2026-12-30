/* PluginKit host - minimal inline hook engine (x86 and x64).  See pk_hook.h.
 *
 * SPEC.md 14.3 / 14.4.  This is NOT a security boundary (14.0): the plugin can
 * restore the patched bytes, call ntdll!NtCreateFile directly or use the
 * `syscall` instruction.  It only makes the common call sites of the sandboxed
 * APIs visible/controllable, so misuse is caught and auditable.
 *
 * Mechanism: patch the first bytes of the target with a jump; a trampoline
 * holds the displaced instructions followed by a jump back to
 * target + displacedLen.  Every detour calls the original through the
 * trampoline, never through the patched function (no recursion).
 *
 * x86 (Win32, the contract target) and x64 differ in three places that are all
 * handled below; the x86 code path is the one this engine always had:
 *
 *  1. PREFIXES.  On x64 0x40..0x4F are REX prefixes, not `inc/dec r32`.  They
 *     are accumulated together with 66/F2/F3/segment prefixes and handed to the
 *     opcode decoder as one prefix sequence (REX.W changes `B8+r` to imm64).
 *  2. RIP-RELATIVE OPERANDS.  x64 ModR/M `mod=0,rm=5` (and `mod=0,rm=4` with
 *     SIB.base=5) is a 32-bit displacement relative to the *next instruction*.
 *     Such an instruction cannot be copied verbatim; the disp32 is relocated
 *     into the trampoline (newDisp = oldDisp + srcEnd - dstEnd).  If the result
 *     does not fit in 32 bits the API is skipped instead.
 *  3. JUMP RANGE.  x64 user space puts the exe image (0x140000000) and the
 *     system DLLs (0x7FFx...) far more than 2 GiB apart, so rel32 is not
 *     assumed anywhere:
 *       - the target patch uses `E9 rel32` to a *near* island (allocated
 *         within +-2 GiB of the target) holding `FF 25 00 00 00 00` + imm64;
 *       - if no near block can be allocated the target itself gets the 14-byte
 *         absolute jump, which also raises the displaced length to 14;
 *       - the trampoline's jump back uses rel32 when it fits, else the 14-byte
 *         absolute form.
 *     On x86 nothing changes: one shared trampoline page, rel32 both ways.
 *
 * Caveats that are checked, not ignored:
 *  * The target's first byte is already 0xE9 (or 0xEB, the hotpatch stub style)
 *    -> somebody else hooked it (CEF, an anti-virus).  Sharing one function with
 *    a second hook breaks both, so that API is skipped with a WARN (SPEC 14.4).
 *  * The displaced prologue must be a whole number of instructions and must not
 *    contain a relative branch/call: those are not relocated here, so the API is
 *    skipped instead of producing a wrong trampoline.
 *  * Anything the decoder does not understand -> skip that API with a WARN.
 *    The failure mode is always "this API is not hooked", never "the process
 *    executes garbage".
 */
#include "pk_hook.h"

#include <windows.h>

#include <stdint.h>
#include <string.h>

#include "pk_log.h"

namespace pkhost {
namespace sandbox {

namespace {

/* Build-time target width (SPEC section 1: x86; x64 build added later). */
const bool kIs64 = (sizeof(void*) == 8);

const size_t kAbsJumpLen = 14;   /* FF 25 00 00 00 00 + imm64 */
const size_t kBlockSize = 4096;  /* one page per slot on x64 */
const size_t kIslandOff = 512;   /* inside the block, well past the trampoline */
const size_t kMaxRipFixes = 8;

/* x86 only: one 4 KiB executable block serves every trampoline: 64 bytes each
 * is far more than "displaced prologue (<=16) + E9 rel32 (5)". */
unsigned char* g_trampBase = NULL;
size_t         g_trampUsed = 0;
const size_t   kTrampReserve = 8192;
const size_t   kTrampSlot = 64;
int            g_installed = 0;

unsigned char* AllocTrampolineShared() {
  if (g_trampBase == NULL) {
    g_trampBase = (unsigned char*)::VirtualAlloc(NULL, kTrampReserve,
                                                 MEM_COMMIT | MEM_RESERVE,
                                                 PAGE_EXECUTE_READWRITE);
    g_trampUsed = 0;
  }
  if (g_trampBase == NULL) return NULL;
  if (g_trampUsed + kTrampSlot > kTrampReserve) return NULL;
  unsigned char* p = g_trampBase + g_trampUsed;
  g_trampUsed += kTrampSlot;
  memset(p, 0xCC, kTrampSlot); /* int3 filler: a wrong jump pc is obvious */
  return p;
}

/* x64: one page per slot, allocated as close to `target` as possible so that a
 * 5-byte `E9 rel32` from the target reaches the island inside it.  Probes in
 * 64 KiB steps (allocation granularity) up to 1 GiB each way; a hint that lands
 * inside an existing reservation fails immediately, so this is cheap. */
unsigned char* AllocBlockNear(const void* target) {
  if (target == NULL) return NULL;
  const uintptr_t kStep = 0x10000;
  const uintptr_t kMaxProbe = 0x40000000; /* 1 GiB each direction */
  const uintptr_t base = (uintptr_t)target & ~(kStep - 1);

  for (uintptr_t d = kStep; d < kMaxProbe; d += kStep) {
    for (int side = 0; side < 2; ++side) {
      const uintptr_t addr = side ? (base + d) : (base - d);
      if (addr < kStep) continue; /* keep away from the NULL page */
      void* p = ::VirtualAlloc((void*)addr, kBlockSize, MEM_RESERVE | MEM_COMMIT,
                               PAGE_EXECUTE_READWRITE);
      if (p != NULL) return (unsigned char*)p;
    }
  }
  return NULL;
}

/* Module/procedure names here are ASCII string literals, so the UTF-16
 * conversion is a plain widen; no Win32 call is needed (this also keeps the
 * install path free of anything that could itself be hooked). */
const wchar_t* AsciiToWide(const char* s, wchar_t* buf, size_t cap) {
  size_t i = 0;
  if (cap == 0) return buf;
  for (; i + 1 < cap && s[i] != '\0'; ++i) buf[i] = (wchar_t)(unsigned char)s[i];
  buf[i] = L'\0';
  return buf;
}

/* Does a rel32 placed at `insnEnd` (address right after the 5-byte jump)
 * reach `dest`?  Signed 32-bit displacement, checked without UB. */
bool FitsRel32(const void* insnEnd, const void* dest) {
  const int64_t d = (int64_t)((intptr_t)dest - (intptr_t)insnEnd);
  return d >= (-2147483647LL - 1LL) && d <= 2147483647LL;
}

void EmitRel32(unsigned char* at, const void* insnEnd, const void* dest) {
  const int64_t d = (int64_t)((intptr_t)dest - (intptr_t)insnEnd);
  const int32_t rel = (int32_t)d;
  at[0] = 0xE9;
  memcpy(at + 1, &rel, 4);
}

/* x64 only: `jmp qword ptr [rip+0]` followed by the 8-byte destination, i.e. an
 * absolute jump that needs no range assumption. */
void EmitAbsJump(unsigned char* at, const void* dest) {
  at[0] = 0xFF;
  at[1] = 0x25;
  at[2] = 0x00;
  at[3] = 0x00;
  at[4] = 0x00;
  at[5] = 0x00;
  const int64_t a = (int64_t)(intptr_t)dest;
  memcpy(at + 6, &a, 8);
}

/* ------------------------------------------------------------------ decode */

struct InsnInfo {
  size_t len;       /* total instruction length, 0 = cannot decode */
  bool   relBranch; /* relative branch/call: cannot be copied verbatim */
  int    ripDisp;   /* offset of a RIP-relative disp32 inside the instruction */
  InsnInfo() : len(0), relBranch(false), ripDisp(-1) {}
};

/* Length of ModR/M (+SIB, +displacement) at p.  0 when the bytes run out.
 * `modrmOff` is the offset of the ModR/M byte from the instruction start; a
 * RIP-relative disp32 on x64 is reported through `ripDispOff` (also relative to
 * the instruction start). */
size_t DecodeModRmTail(const unsigned char* p, size_t avail, int* regOut,
                       size_t modrmOff, int* ripDispOff) {
  if (avail < 1) return 0;
  const unsigned char m = p[0];
  const int mod = (m >> 6) & 3;
  const int reg = (m >> 3) & 7;
  const int rm = m & 7;
  if (regOut != NULL) *regOut = reg;
  size_t n = 1;
  if (mod == 3) return n;
  bool ripRelative = false;
  if (rm == 4) { /* SIB */
    if (n >= avail) return 0;
    const unsigned char sib = p[n];
    ++n;
    if (mod == 0 && (sib & 7) == 5) n += 4; /* disp32, no base (absolute) */
  } else if (mod == 0 && rm == 5) {
    n += 4; /* disp32 */
    /* On x86 this is an absolute address; on x64 it is RIP-relative. */
    ripRelative = kIs64;
  }
  if (mod == 1) {
    n += 1;
  } else if (mod == 2) {
    n += 4;
  }
  if (n > avail) return 0;
  if (ripRelative && ripDispOff != NULL) {
    *ripDispOff = (int)(modrmOff + n) - 4; /* the disp32 is the tail */
  }
  return n;
}

/* Deliberately small length decoder for function prologues.
 *
 * Trade-off, stated explicitly: a full disassembler is out of scope (this is a
 * few hundred lines, not a library).  The decoder understands the
 * general-purpose instruction forms that compilers actually emit in a prologue
 * (push/pop, mov, sub/add, lea, movzx/movsx/test/cmp, xchg, nop, hotpatch
 * `8B FF`, `48 83 EC xx`) and returns len 0 for everything else, which makes the
 * caller skip that API with a WARN.  0F-prefixed opcodes are only decoded for
 * the multi-byte NOP and a handful of no-operand forms; any other 0F form is
 * skipped for the same reason. */
bool DecodeInsn(const unsigned char* p, size_t avail, InsnInfo* out) {
  out->len = 0;
  out->relBranch = false;
  out->ripDisp = -1;
  if (p == NULL || avail < 1) return false;

  size_t i = 0;
  bool opsize16 = false;
  bool rexW = false;
  while (i < avail) {
    const unsigned char b = p[i];
    if (kIs64 && b >= 0x40 && b <= 0x4F) { /* REX prefix (x64 only) */
      rexW = (b & 0x08) != 0;
      ++i;
      continue;
    }
    if (b == 0xF0 || b == 0xF2 || b == 0xF3 || b == 0x2E || b == 0x36 || b == 0x3E ||
        b == 0x26 || b == 0x64 || b == 0x65) {
      ++i;
      continue;
    }
    if (b == 0x66) {
      opsize16 = true;
      ++i;
      continue;
    }
    if (b == 0x67) {
      ++i;
      continue;
    }
    break;
  }
  if (i >= avail) return false;

  const unsigned char op = p[i];
  ++i; /* i now points at ModR/M if the opcode has one */
  const size_t imm32 = opsize16 ? 2u : 4u;

  size_t len = 0;
  bool rel = false;
  int rip = -1;

  /* --- two-byte (0F xx) -------------------------------------------------- */
  if (op == 0x0F) {
    if (i >= avail) return false;
    const unsigned char o2 = p[i];
    ++i;
    rel = true; /* kept from the x86 engine: any 0F form is refused */
    if (o2 >= 0x80 && o2 <= 0x8F) {
      len = i + 4; /* jcc rel32 */
    } else {
      switch (o2) {
        case 0x05: case 0x06: case 0x07: case 0x08: case 0x09: case 0x0B:
        case 0x0E: case 0x30: case 0x31: case 0x32: case 0x33: case 0x34:
        case 0x35: case 0x37: case 0x77: case 0xA0: case 0xA1: case 0xA2:
        case 0xA8: case 0xA9: case 0xAA:
          len = i;
          break;
        case 0x1F: { /* multi-byte NOP */
          int reg = 0;
          const size_t m = DecodeModRmTail(p + i, avail - i, &reg, i, &rip);
          if (m == 0) return false;
          len = i + m;
          break;
        }
        default:
          return false;
      }
    }
  } else if ((op >= 0x50 && op <= 0x5F) ||                 /* push/pop r32/64 */
             (!kIs64 && op >= 0x40 && op <= 0x4F) ||       /* inc/dec r32 (x86) */
             (op >= 0x91 && op <= 0x97) ||                 /* xchg eax/rax, r */
             op == 0x06 || op == 0x07 || op == 0x0E || op == 0x16 || op == 0x17 ||
             op == 0x1E || op == 0x1F) {
    len = i; /* register-only, including the push/pop REX variants */
  } else if (op == 0x90 || op == 0x98 || op == 0x99 || op == 0xC3 || op == 0xC9 ||
             op == 0xCB || op == 0xCC || op == 0xCE || op == 0xCF || op == 0xF4 ||
             op == 0xF5 || op == 0xF8 || op == 0xF9 || op == 0xFA || op == 0xFB ||
             op == 0xFC || op == 0xFD || op == 0x9B || op == 0x9C || op == 0x9D ||
             op == 0x9E || op == 0x9F || op == 0x27 || op == 0x2F || op == 0x37 ||
             op == 0x3F) {
    len = i; /* no operands */
  } else if (op == 0x6A || op == 0xCD) {
    len = i + 1; /* push imm8 / int imm8 */
  } else if (op >= 0xB0 && op <= 0xB7) {
    len = i + 1; /* mov r8, imm8 */
  } else if (op >= 0x70 && op <= 0x7F) {
    len = i + 1; /* jcc rel8 */
    rel = true;
  } else if (op >= 0xE0 && op <= 0xE3) {
    len = i + 1; /* loop/jecxz rel8 */
    rel = true;
  } else if (op == 0xEB) {
    len = i + 1; /* jmp rel8 */
    rel = true;
  } else if (op == 0xA8) {
    len = i + 1; /* test al, imm8 */
  } else if (op == 0x04 || op == 0x0C || op == 0x14 || op == 0x1C || op == 0x24 ||
             op == 0x2C || op == 0x34 || op == 0x3C) {
    len = i + 1; /* alu al, imm8 */
  } else if (op == 0xE8 || op == 0xE9) {
    len = i + imm32; /* call/jmp rel32 */
    rel = true;
  } else if (op == 0x68) {
    len = i + imm32; /* push imm32 (not widened by REX.W) */
  } else if (op >= 0xB8 && op <= 0xBF) {
    /* mov r32/64, imm: REX.W + B8+r is a 10-byte mov r64, imm64 */
    const size_t imm = rexW ? 8u : imm32;
    len = i + imm;
  } else if (op == 0xA9 || op == 0x05 || op == 0x0D || op == 0x15 || op == 0x1D ||
             op == 0x25 || op == 0x2D || op == 0x35 || op == 0x3D) {
    len = i + imm32; /* alu eax/rax, imm32 */
  } else if ((op <= 0x03) || (op >= 0x08 && op <= 0x0B) ||
             (op >= 0x10 && op <= 0x13) || (op >= 0x18 && op <= 0x1B) ||
             (op >= 0x20 && op <= 0x23) || (op >= 0x28 && op <= 0x2B) ||
             (op >= 0x30 && op <= 0x33) || (op >= 0x38 && op <= 0x3B) ||
             op == 0x62 || op == 0x63 || (op >= 0x84 && op <= 0x8F) ||
             op == 0x8D || (op >= 0xD0 && op <= 0xD3) ||
             (op >= 0xD8 && op <= 0xDF) || op == 0xC4 || op == 0xC5 ||
             op == 0xFE || op == 0xFF) {
    int reg = 0;
    const size_t m = DecodeModRmTail(p + i, avail - i, &reg, i, &rip);
    if (m == 0) return false;
    len = i + m;
  } else if (op == 0x6B || op == 0x80 || op == 0x82 || op == 0x83 || op == 0xC0 ||
             op == 0xC1 || op == 0xC6) {
    int reg = 0;
    const size_t m = DecodeModRmTail(p + i, avail - i, &reg, i, &rip);
    if (m == 0) return false;
    len = i + m + 1;
  } else if (op == 0x69 || op == 0x81 || op == 0xC7) {
    int reg = 0;
    const size_t m = DecodeModRmTail(p + i, avail - i, &reg, i, &rip);
    if (m == 0) return false;
    len = i + m + imm32;
  } else if (op == 0xF6 || op == 0xF7) {
    int reg = 0;
    const size_t m = DecodeModRmTail(p + i, avail - i, &reg, i, &rip);
    if (m == 0) return false;
    if (reg == 0 || reg == 1) {
      len = i + m + (op == 0xF6 ? 1u : imm32);
    } else {
      len = i + m;
    }
  } else if (op == 0xC2 || op == 0xCA) {
    len = i + 2; /* ret/retf imm16 */
  } else {
    return false; /* 0x9A / 0xEA / anything undecoded */
  }

  if (len == 0) return false;
  out->len = len;
  out->relBranch = rel;
  out->ripDisp = rip;
  return true;
}

/* Offset of one RIP-relative disp32 that must be fixed up after the prologue
 * has been copied into the trampoline.  The disp32 is always the tail of its
 * instruction (it is a displacement, not followed by an immediate we decode), so
 * the instruction end address is dispOff + 4. */
struct RipFix {
  size_t dispOff; /* offset from the start of the prologue */
};

} /* namespace */

/* ------------------------------------------------------------------ public */

size_t HookInsnLen(const unsigned char* p, size_t avail) {
  InsnInfo info;
  if (!DecodeInsn(p, avail, &info)) return 0;
  return info.len;
}

/* ------------------------------------------------------------------ install */

bool HookInstall(HookSlot* slot) {
  if (slot == NULL) return false;

  slot->installed = false;
  slot->target = NULL;
  slot->trampoline = NULL;
  slot->displaced = 0;
  slot->skipReason = NULL;

  wchar_t modName[96];
  AsciiToWide(slot->moduleName, modName, sizeof(modName) / sizeof(modName[0]));
  HMODULE mod = ::GetModuleHandleW(modName);
  if (mod == NULL) {
    slot->skipReason = "模块未加载";
    return false;
  }

  void* t = (void*)::GetProcAddress(mod, slot->procName);
  if (t == NULL) {
    slot->skipReason = "找不到导出符号";
    return false;
  }
  return HookInstallAt(slot, t);
}

bool HookInstallAt(HookSlot* slot, void* target) {
  if (slot == NULL || target == NULL) return false;

  slot->installed = false;
  slot->target = NULL;
  slot->trampoline = NULL;
  slot->displaced = 0;

  unsigned char* t = (unsigned char*)target;

  /* SPEC 14.4: another component already patched it -> back off, do not fight
   * over the same 5 bytes (both hooks would end up broken). */
  if (t[0] == 0xE9 || t[0] == 0xEB) {
    slot->skipReason = "首字节已被改写（疑似被其它组件 hook）";
    pk::LogW("沙箱 B 层: 放弃 %s!%s - 首字节已是 0x%02X", slot->moduleName,
             slot->procName, (unsigned)t[0]);
    return false;
  }

  /* How much of the prologue must be displaced?
   *  - 5 bytes when a `E9 rel32` from the target reaches the detour directly
   *    (always true on x86);
   *  - otherwise 5 bytes to a near island when one can be allocated;
   *  - otherwise the 14-byte absolute jump has to be written over the target.
   * The x86 path must stay exactly as it was: no island probing, 5 bytes. */
  const bool directToDetour = FitsRel32(t + 5, slot->replace);
  if (!directToDetour && !kIs64) {
    /* x86 has no absolute-jump form here; skip instead of writing a broken
     * patch.  (Unreachable in Win32 user space in practice.) */
    slot->skipReason = "detour 超出 rel32 可达范围（x86 无绝对跳形式）";
    return false;
  }
  unsigned char* block = NULL;
  if (!directToDetour) block = AllocBlockNear(t);
  size_t want = 5;
  if (!directToDetour && block == NULL) want = kAbsJumpLen;

  /* Displace whole instructions until `want` bytes are covered.  Copying a
   * partial instruction into the trampoline would execute garbage. */
  size_t need = 0;
  RipFix fixes[kMaxRipFixes];
  size_t fixCount = 0;
  while (need < want) {
    InsnInfo info;
    if (!DecodeInsn(t + need, (size_t)kHookMaxPrologue - need, &info)) {
      slot->skipReason = "prologue 无法解码";
      return false;
    }
    if (info.relBranch) {
      slot->skipReason = "prologue 含相对跳转（未做重定位）";
      return false;
    }
    if (info.ripDisp >= 0) {
      if (fixCount >= kMaxRipFixes) {
        slot->skipReason = "prologue 内 RIP 相对操作数过多";
        return false;
      }
      fixes[fixCount].dispOff = need + (size_t)info.ripDisp;
      ++fixCount;
    }
    need += info.len;
    if (need > (size_t)kHookMaxPrologue) {
      slot->skipReason = "prologue 超过可搬运长度";
      return false;
    }
  }

  /* x64 prefers the near block (it hosts both the trampoline and the island);
   * when no near page could be allocated the shared pool still works because
   * every jump out of it becomes absolute. */
  unsigned char* tr = NULL;
  if (kIs64) {
    tr = (block != NULL) ? block : AllocTrampolineShared();
  } else {
    tr = AllocTrampolineShared();
  }
  if (tr == NULL) {
    slot->skipReason = kIs64 ? "可执行页分配失败" : "trampoline 分配失败";
    return false;
  }

  memcpy(tr, t, need);

  /* Relocate every RIP-relative disp32: the operand is relative to the end of
   * its own instruction, and the instruction now lives at a different address. */
  for (size_t f = 0; f < fixCount; ++f) {
    const int64_t srcEnd = (int64_t)(intptr_t)(t + fixes[f].dispOff + 4);
    const int64_t dstEnd = (int64_t)(intptr_t)(tr + fixes[f].dispOff + 4);
    int32_t disp = 0;
    memcpy(&disp, tr + fixes[f].dispOff, 4);
    const int64_t nd = (int64_t)disp + (srcEnd - dstEnd);
    if (nd < (-2147483647LL - 1LL) || nd > 2147483647LL) {
      slot->skipReason = "RIP 相对位移重定位超出 32 位";
      return false;
    }
    const int32_t moved = (int32_t)nd;
    memcpy(tr + fixes[f].dispOff, &moved, 4);
  }

  /* Jump back to target + displacedLen. */
  size_t tailBytes = 0;
  if (FitsRel32(tr + need + 5, t + need)) {
    EmitRel32(tr + need, tr + need + 5, t + need);
    tailBytes = 5;
  } else if (kIs64) {
    EmitAbsJump(tr + need, t + need);
    tailBytes = kAbsJumpLen;
  } else {
    /* Unreachable on Win32 user space; refuse rather than scribble. */
    slot->skipReason = "回跳超出 rel32 范围";
    return false;
  }
  ::FlushInstructionCache(::GetCurrentProcess(), tr, need + tailBytes);

  memcpy(slot->original, t, need);

  unsigned char patch[kHookMaxPrologue];
  memset(patch, 0x90, sizeof(patch));
  if (directToDetour) {
    EmitRel32(patch, t + 5, slot->replace);
  } else if (block != NULL) {
    /* Near island: absolute jump to the detour, reached by a rel32 from the
     * patched function head (the island lives in the same +-2 GiB block). */
    EmitAbsJump(block + kIslandOff, slot->replace);
    EmitRel32(patch, t + 5, block + kIslandOff);
  } else {
    /* No near block: the target itself carries the absolute jump. */
    EmitAbsJump(patch, slot->replace);
  }

  DWORD oldProt = 0;
  if (!::VirtualProtect(t, need, PAGE_EXECUTE_READWRITE, &oldProt)) {
    slot->skipReason = "目标页不可写 (VirtualProtect 失败)";
    return false;
  }
  memcpy(t, patch, need);
  DWORD ignored = 0;
  ::VirtualProtect(t, need, oldProt, &ignored);
  ::FlushInstructionCache(::GetCurrentProcess(), t, need);

  slot->target = t;
  slot->trampoline = tr;
  slot->displaced = (unsigned char)need;
  slot->installed = true;
  ++g_installed;
  return true;
}

void HookRemove(HookSlot* slot) {
  if (slot == NULL || !slot->installed || slot->target == NULL) return;
  unsigned char* t = (unsigned char*)slot->target;
  DWORD oldProt = 0;
  if (::VirtualProtect(t, slot->displaced, PAGE_EXECUTE_READWRITE, &oldProt)) {
    memcpy(t, slot->original, slot->displaced);
    DWORD ignored = 0;
    ::VirtualProtect(t, slot->displaced, oldProt, &ignored);
  }
  ::FlushInstructionCache(::GetCurrentProcess(), t, slot->displaced);
  slot->installed = false;
  if (g_installed > 0) --g_installed;
}

int HookInstalledCount() { return g_installed; }

} /* namespace sandbox */
} /* namespace pkhost */
