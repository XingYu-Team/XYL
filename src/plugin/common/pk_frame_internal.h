/* PluginKit - internal declarations shared by the pk_frame translation units.
 *
 * Deliberately under src/, not include/: include/pk_frame.h is the frozen
 * public contract and must not grow internal types.  Nothing declared here is
 * a new public symbol - PipeChannel::Impl is already forward declared as a
 * private nested struct in that contract.
 */

/* Design notes, kept verbatim from the former single src/common/pk_frame.cpp;
 * they cover both the pipe lifecycle and the framing code, so they now live
 * with the declarations both halves share. */

/* PluginKit - named pipe transport (framing + channel).
 *
 * Design notes
 * ------------
 *  * Server instances are created with FILE_FLAG_OVERLAPPED so that
 *    ConnectNamedPipe can be waited on with an event and a timeout.  After the
 *    connection is up every ReadFile/WriteFile is issued with lpOverlapped ==
 *    NULL, which Windows documents as synchronous for an overlapped handle, so
 *    no I/O completion plumbing is needed past connect.
 *  * Server instances also carry an explicit DACL (D:(A;;FA;;;WD)); with the
 *    inherited default DACL a peer cannot open them for read+write.  See the
 *    long comment inside CreateServer.
 *  * SendFrame is mutex protected (several threads may talk at once).
 *  * RecvFrame is single-reader by contract: it polls with PeekNamedPipe every
 *    2ms, accumulating the 12 byte header and then exactly `length` payload
 *    bytes, and never blocks inside ReadFile (it only ever asks for bytes that
 *    PeekNamedPipe said are already there).
 *  * Close() may be called from any thread: it takes only the short handle
 *    mutex, and RecvFrame re-reads the handle each poll iteration, so a close
 *    makes the next iteration fail fast without deadlocking.
 *  * Nothing here throws: the public surface reports through bool/err.
 */

#ifndef PK_FRAME_INTERNAL_H
#define PK_FRAME_INTERNAL_H

#include <windows.h>

#include <mutex>
#include <string>
#include <vector>

#include "pk_frame.h"
#include "pk_platform.h"

namespace pk {
/* ---------------------------------------------------------------- impl type */

struct PipeChannel::Impl {
  HANDLE h;
  bool server;
  bool connected;
  bool closed;
  std::mutex handleMutex; /* guards h / closed / connected transitions */
  std::mutex sendMutex;   /* serialises SendFrame                              */
  std::string err;

  /* ---- partial receive state ------------------------------------------
   * A frame does NOT necessarily arrive in one piece: a payload larger than
   * the pipe buffer is written by the peer in several chunks, and RecvFrame
   * may be asked to return before the whole frame is there.  Anything already
   * consumed from the stream therefore has to survive across calls - if it
   * lived in locals, a timeout in the middle of a frame would silently throw
   * the consumed bytes away and the next call would resynchronise on a
   * non-magic offset, permanently losing that frame (and every frame until the
   * stream happens to realign).
   *
   * Guarded by recvMutex.  RecvFrame holds it for its whole duration (Recv is
   * single-reader by contract); Close() only ever *tries* to take it so it can
   * never block behind a polling reader.
   * ------------------------------------------------------------------- */
  std::mutex recvMutex;
  unsigned char hdr[kFrameHeaderSize];
  size_t hdrGot;      /* bytes of the 12 byte header collected so far */
  bool haveHeader;    /* header complete -> payload phase              */
  uint32_t needType;  /* frame type of the frame being assembled       */
  uint32_t need;      /* payload length of the frame being assembled   */
  std::vector<uint8_t> payloadBuf;
  size_t payloadGot;

  Impl()
      : h(INVALID_HANDLE_VALUE),
        server(false),
        connected(false),
        closed(false),
        hdrGot(0),
        haveHeader(false),
        needType(0),
        need(0),
        payloadGot(0) {
    ZeroMemory(hdr, sizeof(hdr));
  }

  void SetError(const std::string& text) {
    try {
      err = text;
    } catch (...) {
    }
  }

  void SetErrorWin32(const char* what, DWORD e) {
    try {
      err = std::string(what) + ": " + LastErrorText((uint32_t)e);
    } catch (...) {
    }
  }

  /* Snapshot of the handle; INVALID_HANDLE_VALUE once closed. */
  HANDLE Handle() {
    std::lock_guard<std::mutex> lock(handleMutex);
    if (closed) return INVALID_HANDLE_VALUE;
    return h;
  }

  void MarkDisconnected(const char* what, DWORD e) {
    {
      std::lock_guard<std::mutex> lock(handleMutex);
      connected = false;
    }
    SetErrorWin32(what, e);
  }

  /* Forget any half-assembled frame.  Caller must hold recvMutex. */
  void ClearRecvState() {
    hdrGot = 0;
    haveHeader = false;
    needType = 0;
    need = 0;
    payloadGot = 0;
    try {
      payloadBuf.clear();
    } catch (...) {
    }
  }
};

} /* namespace pk */

#endif /* PK_FRAME_INTERNAL_H */
