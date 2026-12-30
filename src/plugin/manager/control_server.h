/* PluginKit - manager control channel server (pluginkit.<session>.ctl).
 *
 * The ctl channel is a plain request/response pipe: every request is a VT_MAP
 * payload with a `cmd` string, every reply is {status:int, result:map}.
 *
 * One accept thread creates the listening pipe instances; every accepted
 * connection is then handed to its own detached worker thread, so a slow
 * command (e.g. `call` into a wedged plugin) can never block `list` / `status`
 * or a later `shutdown`.  At most kMaxConnections connections are served at
 * once; extra clients get PK_E_LIMIT immediately.
 */
#ifndef PK_MGR_CONTROL_SERVER_H
#define PK_MGR_CONTROL_SERVER_H

#include <windows.h>

#include <atomic>
#include <string>
#include <thread>

#include "pk_value.h"

namespace pk {
class PipeChannel;
namespace mgr {

class Manager;

class ControlServer {
 public:
  explicit ControlServer(Manager* mgr);
  ~ControlServer();

  bool Start(const std::string& session, std::string* err);
  void Stop();
  bool running() const;
  int active_connections() const;

 private:
  ControlServer(const ControlServer&);
  ControlServer& operator=(const ControlServer&);

  void ThreadMain();
  /* Runs on its own detached thread and owns `ch` (closes + deletes it). */
  void ServeConnection(pk::PipeChannel* ch);
  void RejectBusy(pk::PipeChannel* ch);
  int HandleRequest(const pk::Value& req, pk::Value* result, bool* wantShutdown);

  Manager* mgr_;
  std::string pipeName_;
  std::thread thread_;        /* accept thread; the only one we ever join */
  volatile LONG stop_;
  bool threadRunning_;
  std::atomic<int> active_;            /* live per-connection workers */
  std::atomic<bool> shutdownRequested_; /* set by any worker handling `shutdown` */
};

} /* namespace mgr */
} /* namespace pk */

#endif /* PK_MGR_CONTROL_SERVER_H */
