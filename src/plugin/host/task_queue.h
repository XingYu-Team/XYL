/* PluginKit host process - plugin worker thread (serial task queue).
 *
 * A single worker thread executes, strictly in FIFO order:
 *   - tasks posted by the plugin through services->post_task() (run pkPluginTask)
 *   - jobs posted by the host itself (inbound rpc, forwarded events, ...)
 *
 * Keeping the queue serial is what makes "plugin code is never entered from two
 * threads at once" hold, and it keeps the message pump free for IPC.
 */
#ifndef PKHOST_TASK_QUEUE_H
#define PKHOST_TASK_QUEUE_H

#include <condition_variable>
#include <deque>
#include <functional>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#include <stdint.h>

namespace pkhost {

/* Sink used by the worker to hand a task payload to the plugin
 * (pkPluginTask).  Installed by main.cpp after the plugin was loaded. */
typedef std::function<void(uint32_t taskId, const std::vector<uint8_t>& payload)> TaskSink;

class TaskQueue {
 public:
  static const size_t kMaxQueued = 4096;

  TaskQueue();
  ~TaskQueue();

  void SetTaskSink(const TaskSink& sink);

  /* Spawn the worker thread.  Items pushed before Start() stay queued and run
   * once the worker is up (a plugin may post tasks from pkPluginLoad). */
  bool Start(const std::string& name);

  /* Stop accepting work, let the currently running item finish, then join. */
  void Stop();

  bool running() const;

  /* services->post_task : returns false when the queue is full (PK_E_LIMIT). */
  bool PushTask(uint32_t taskId, const std::vector<uint8_t>& payload);

  /* host internal job (inbound rpc handler, forwarded event, ...) */
  bool PushJob(const std::function<void()>& job);

  size_t Pending();

 private:
  enum ItemKind { ITEM_TASK = 0, ITEM_JOB = 1 };

  struct Item {
    int kind;
    uint32_t taskId;
    std::vector<uint8_t> payload;
    std::function<void()> job;
    Item() : kind(ITEM_JOB), taskId(0) {}
  };

  void Loop();

  mutable std::mutex mu_;
  std::condition_variable cv_;
  std::deque<Item> q_;
  bool run_;        /* worker loop is consuming */
  bool accepting_;  /* new items accepted (false after Stop) */
  bool started_;
  std::thread thread_;
  TaskSink sink_;

  TaskQueue(const TaskQueue&);
  TaskQueue& operator=(const TaskQueue&);
};

} /* namespace pkhost */

#endif /* PKHOST_TASK_QUEUE_H */
