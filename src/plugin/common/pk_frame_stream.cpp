/* PluginKit - frame send/receive: the 12 byte header codec (magic / length /
 * type), magic and length validation, the persistent half-frame resume state
 * machine that lives in PipeChannel::Impl, and the synchronous write loop.
 *
 * Split (verbatim move) from the former single src/common/pk_frame.cpp: no
 * logic, no log text and no format-string argument order was changed.  The
 * shared Impl definition lives in pk_frame_internal.h.
 */

#include "pk_frame_internal.h"

#include "pk_wire.h"

#include <windows.h>

#include <new>
#include <mutex>
#include <string>
#include <vector>

namespace pk {

/* ------------------------------------------------------------------- sending */

namespace {
bool IsDisconnectError(DWORD e) {
  return e == ERROR_BROKEN_PIPE || e == ERROR_PIPE_NOT_CONNECTED ||
         e == ERROR_NO_DATA || e == ERROR_INVALID_HANDLE ||
         e == ERROR_PIPE_LISTENING;
}

void PutU32LE(unsigned char* p, uint32_t v) {
  p[0] = (unsigned char)(v & 0xFFu);
  p[1] = (unsigned char)((v >> 8) & 0xFFu);
  p[2] = (unsigned char)((v >> 16) & 0xFFu);
  p[3] = (unsigned char)((v >> 24) & 0xFFu);
}

uint32_t GetU32LE(const unsigned char* p) {
  return (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) |
         ((uint32_t)p[3] << 24);
}

bool WriteAllSync(HANDLE h, const void* data, size_t len) {
  const unsigned char* src = (const unsigned char*)data;
  size_t done = 0;
  while (done < len) {
    DWORD chunk = (DWORD)((len - done) > 0x00100000u ? 0x00100000u : (len - done));
    DWORD put = 0;
    if (!WriteFile(h, src + done, chunk, &put, NULL)) return false;
    if (put == 0) return false;
    done += (size_t)put;
  }
  return true;
}
} /* namespace */

bool PipeChannel::SendFrame(uint32_t type, const void* payload, uint32_t len) {
  if (impl_ == NULL) return false;
  if (len > kMaxPayload) {
    impl_->SetError("payload exceeds kMaxPayload");
    return false;
  }
  if (len != 0 && payload == NULL) {
    impl_->SetError("payload is NULL with non-zero length");
    return false;
  }

  HANDLE h = impl_->Handle();
  if (h == INVALID_HANDLE_VALUE) {
    impl_->SetError("channel is closed");
    return false;
  }

  /* Header and payload go out as ONE buffer in ONE WriteFile sequence.
   * Writing them as two separate calls leaves an observable window in which
   * the header is already in the pipe while the payload is not yet: a reader
   * that polls with a short timeout lands exactly in that window, and the
   * frame is torn in half.  A single write makes the frame a single kernel
   * operation, so a reader either sees the frame starting or not.
   * (Frames still larger than the pipe buffer are delivered in chunks by the
   * kernel - that is unavoidable and is handled on the receive side by the
   * persistent partial-frame state.) */
  std::vector<unsigned char> frame;
  try {
    frame.resize(kFrameHeaderSize + (size_t)len);
  } catch (...) {
    impl_->SetError("SendFrame: frame allocation failed");
    return false;
  }
  PutU32LE(&frame[0] + 0, kFrameMagic);
  PutU32LE(&frame[0] + 4, len);
  PutU32LE(&frame[0] + 8, type);
  if (len != 0) memcpy(&frame[kFrameHeaderSize], payload, (size_t)len);

  std::lock_guard<std::mutex> sendLock(impl_->sendMutex);

  if (!WriteAllSync(h, &frame[0], frame.size())) {
    const DWORD e = GetLastError();
    if (IsDisconnectError(e)) {
      impl_->MarkDisconnected("write frame failed", e);
    } else {
      impl_->SetErrorWin32("write frame failed", e);
    }
    return false;
  }

  return true;
}
bool PipeChannel::SendValue(uint32_t type, const Value& v) {
  try {
    Writer w;
    w.value(v);
    const std::vector<uint8_t>& buf = w.data();
    const uint32_t len = (uint32_t)buf.size();
    if (buf.empty()) return SendFrame(type, NULL, 0);
    return SendFrame(type, &buf[0], len);
  } catch (...) {
    if (impl_ != NULL) impl_->SetError("SendValue: encoding failed");
    return false;
  }
}

/* ---------------------------------------------------------------- receiving */

bool PipeChannel::RecvFrame(uint32_t* type, std::vector<uint8_t>* payload,
                            uint32_t timeoutMs) {
  if (impl_ == NULL) return false;
  if (type == NULL || payload == NULL) {
    impl_->SetError("RecvFrame: NULL out parameter");
    return false;
  }

  /* Recv is single-reader by contract; holding this for the whole call also
   * lets Close() use try_to_lock so it can neither block behind us nor race
   * with the partial-frame state. */
  std::lock_guard<std::mutex> recvLock(impl_->recvMutex);

  const bool infinite = (timeoutMs == 0xFFFFFFFFu);
  const uint64_t start = TickMs();
  const uint64_t limit = (uint64_t)timeoutMs;

  for (;;) {
    HANDLE h = impl_->Handle();
    if (h == INVALID_HANDLE_VALUE) {
      impl_->ClearRecvState();
      impl_->SetError("channel is closed");
      return false;
    }

    DWORD avail = 0;
    if (!PeekNamedPipe(h, NULL, 0, NULL, &avail, NULL)) {
      const DWORD e = GetLastError();
      impl_->ClearRecvState();
      if (IsDisconnectError(e)) {
        impl_->MarkDisconnected("PeekNamedPipe failed", e);
      } else {
        impl_->SetErrorWin32("PeekNamedPipe failed", e);
      }
      return false;
    }

    if (avail != 0) {
      if (!impl_->haveHeader) {
        /* ---- header phase (may span several calls) ---- */
        size_t want = kFrameHeaderSize - impl_->hdrGot;
        if ((DWORD)want > avail) want = (size_t)avail;
        DWORD got = 0;
        if (!ReadFile(h, impl_->hdr + impl_->hdrGot, (DWORD)want, &got, NULL)) {
          const DWORD e = GetLastError();
          impl_->ClearRecvState();
          if (IsDisconnectError(e)) {
            impl_->MarkDisconnected("read header failed", e);
          } else {
            impl_->SetErrorWin32("read header failed", e);
          }
          return false;
        }
        impl_->hdrGot += (size_t)got;

        if (impl_->hdrGot == kFrameHeaderSize) {
          const uint32_t magic = GetU32LE(impl_->hdr + 0);
          const uint32_t want2 = GetU32LE(impl_->hdr + 4);
          const uint32_t ftype = GetU32LE(impl_->hdr + 8);
          if (magic != kFrameMagic) {
            /* Genuinely out of sync - only then is dropping the bytes right. */
            impl_->ClearRecvState();
            impl_->SetError("bad frame magic");
            return false;
          }
          if (want2 > kMaxPayload) {
            impl_->ClearRecvState();
            impl_->SetError("frame length exceeds kMaxPayload");
            return false;
          }
          impl_->haveHeader = true;
          impl_->needType = ftype;
          impl_->need = want2;
          impl_->payloadGot = 0;
          try {
            impl_->payloadBuf.resize((size_t)impl_->need);
          } catch (...) {
            impl_->ClearRecvState();
            impl_->SetError("frame payload allocation failed");
            return false;
          }
          if (impl_->need == 0) {
            *type = impl_->needType;
            payload->swap(impl_->payloadBuf);
            impl_->ClearRecvState();
            return true;
          }
        }
      } else {
        /* ---- payload phase (may span several calls) ---- */
        size_t want = (size_t)impl_->need - impl_->payloadGot;
        if ((DWORD)want > avail) want = (size_t)avail;
        DWORD got = 0;
        if (!ReadFile(h, &impl_->payloadBuf[impl_->payloadGot], (DWORD)want, &got, NULL)) {
          const DWORD e = GetLastError();
          impl_->ClearRecvState();
          if (IsDisconnectError(e)) {
            impl_->MarkDisconnected("read payload failed", e);
          } else {
            impl_->SetErrorWin32("read payload failed", e);
          }
          return false;
        }
        impl_->payloadGot += (size_t)got;
        if (impl_->payloadGot >= (size_t)impl_->need) {
          *type = impl_->needType;
          payload->swap(impl_->payloadBuf);
          impl_->ClearRecvState();
          return true;
        }
      }
    }

    if (!infinite && (TickMs() - start) >= limit) {
      /* Keep the partial frame: the next call resumes exactly where this one
       * stopped instead of resynchronising in the middle of the stream. */
      impl_->SetError("RecvFrame timed out");
      return false;
    }
    Sleep(2);
  }
}
bool PipeChannel::RecvValue(uint32_t* type, Value* v, uint32_t timeoutMs) {
  if (v == NULL) {
    if (impl_ != NULL) impl_->SetError("RecvValue: NULL out parameter");
    return false;
  }
  std::vector<uint8_t> payload;
  uint32_t frameType = 0;
  if (!RecvFrame(&frameType, &payload, timeoutMs)) return false;

  Reader r(payload);
  Value tmp;
  if (!r.value(&tmp)) {
    if (impl_ != NULL) impl_->SetError("RecvValue: payload decode failed");
    return false;
  }
  if (type != NULL) *type = frameType;
  *v = tmp;
  return true;
}
} /* namespace pk */
