/* PluginKit - framing + named pipe channel.
 * Frozen contract: do not modify.
 *
 * Frame layout (12 byte header, little endian):
 *   0 : uint32 magic   = kFrameMagic ('PKI1')
 *   4 : uint32 length  = payload bytes (header excluded), <= kMaxPayload
 *   8 : uint32 type    = FrameType
 *  12 : payload
 *
 * The payload of every message is a pk::Value of type VT_MAP encoded with
 * pk::Writer (see SPEC.md section 5).
 */
#ifndef PK_FRAME_H
#define PK_FRAME_H

#include <stdint.h>
#include <stddef.h>
#include <string>
#include <vector>
#include "pk_value.h"

namespace pk {

const uint32_t kFrameMagic = 0x31494B50u;   /* 'PKI1' */
const uint32_t kMaxPayload = 64u * 1024u * 1024u;
const size_t   kFrameHeaderSize = 12;

enum FrameType {
  FT_HELLO        = 1,
  FT_HELLO_ACK    = 2,
  FT_STATE        = 3,
  FT_LOG          = 4,
  FT_EVENT        = 5,
  FT_EVENT_FWD    = 6,
  FT_EVENT_SUB    = 7,
  FT_RPC_REQ      = 8,
  FT_RPC_RESP     = 9,
  FT_RPC_IN       = 10,
  FT_RPC_OUT      = 11,
  FT_PING         = 12,
  FT_PONG         = 13,
  FT_SHUTDOWN     = 14,
  FT_SHUTDOWN_ACK = 15,
  FT_TASK         = 16
};

const char* FrameTypeName(uint32_t type);

std::string PipeNameForPlugin(const std::string& session, const std::string& pluginId);
std::string PipeNameForControl(const std::string& session);
bool        ParsePluginPipeName(const std::string& pipeName, std::string* session, std::string* pluginId);

/* Abstract channel: server side (manager) or client side (host). */
class PipeChannel {
 public:
  PipeChannel();
  ~PipeChannel();

  /* Server: create the pipe instance and start listening. Returns NULL on failure. */
  static PipeChannel* CreateServer(const std::string& pipeName, uint32_t maxInstances, std::string* err);
  /* Client: connect to an existing server, retrying until timeoutMs. */
  static PipeChannel* ConnectClient(const std::string& pipeName, uint32_t timeoutMs, std::string* err);

  /* Server only: block until a client connects. */
  bool WaitForClient(uint32_t timeoutMs);

  bool SendFrame(uint32_t type, const void* payload, uint32_t len);
  bool SendValue(uint32_t type, const Value& v);
  /* Recv* block up to timeoutMs; false on timeout/error/closed. */
  bool RecvFrame(uint32_t* type, std::vector<uint8_t>* payload, uint32_t timeoutMs);
  bool RecvValue(uint32_t* type, Value* v, uint32_t timeoutMs);

  bool connected() const;
  bool valid() const;
  void Close();
  const std::string& error() const;

 private:
  struct Impl;
  Impl* impl_;
  PipeChannel(const PipeChannel&);
  PipeChannel& operator=(const PipeChannel&);
};

} /* namespace pk */

#endif /* PK_FRAME_H */
