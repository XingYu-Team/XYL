#include "task_queue.h"

#include <chrono>

#include "pk_log.h"

namespace pkhost {

const size_t TaskQueue::kMaxQueued;

TaskQueue::TaskQueue() : run_(false), accepting_(true), started_(false) {}

TaskQueue::~TaskQueue() {
  Stop();
}

void TaskQueue::SetTaskSink(const TaskSink& sink) {
  std::lock_guard<std::mutex> lk(mu_);
  sink_ = sink;
}

bool TaskQueue::Start(const std::string& name) {
  {
    std::lock_guard<std::mutex> lk(mu_);
    if (started_) return true;
    run_ = true;
    started_ = true;
  }
  thread_ = std::thread(&TaskQueue::Loop, this);
  pk::LogD("插件任务队列工作线程已启动 (%s)", name.c_str());
  return thread_.joinable();
}

void TaskQueue::Stop() {
  {
    std::lock_guard<std::mutex> lk(mu_);
    accepting_ = false;
    if (!started_) {
      run_ = false;
      q_.clear();
      return;
    }
    run_ = false;
  }
  cv_.notify_all();
  if (thread_.joinable()) thread_.join();
  {
    std::lock_guard<std::mutex> lk(mu_);
    started_ = false;
    q_.clear();
  }
}

bool TaskQueue::running() const {
  std::lock_guard<std::mutex> lk(mu_);
  return run_;
}

bool TaskQueue::PushTask(uint32_t taskId, const std::vector<uint8_t>& payload) {
  {
    std::lock_guard<std::mutex> lk(mu_);
    if (!accepting_) return false;
    /* q_.size() + 1 addresses the item being executed right now. */
    if (q_.size() + 1 > kMaxQueued) return false;
    Item it;
    it.kind = ITEM_TASK;
    it.taskId = taskId;
    it.payload = payload;
    q_.push_back(it);
  }
  cv_.notify_one();
  return true;
}

bool TaskQueue::PushJob(const std::function<void()>& job) {
  {
    std::lock_guard<std::mutex> lk(mu_);
    if (!accepting_) return false;
    if (q_.size() + 1 > kMaxQueued) return false;
    Item it;
    it.kind = ITEM_JOB;
    it.job = job;
    q_.push_back(it);
  }
  cv_.notify_one();
  return true;
}

size_t TaskQueue::Pending() {
  std::lock_guard<std::mutex> lk(mu_);
  return q_.size();
}

void TaskQueue::Loop() {
  for (;;) {
    Item it;
    TaskSink sink;
    {
      std::unique_lock<std::mutex> lk(mu_);
      while (run_ && q_.empty()) cv_.wait_for(lk, std::chrono::milliseconds(200));
      if (q_.empty()) {
        if (!run_) return;
        continue;
      }
      it = q_.front();
      q_.pop_front();
      sink = sink_;
    }
    if (it.kind == ITEM_JOB) {
      if (it.job) it.job();
      continue;
    }
    if (!sink) {
      pk::LogW("任务 %u 被丢弃: 插件未导出 pkPluginTask",
               (unsigned)it.taskId);
      continue;
    }
    sink(it.taskId, it.payload);
  }
}

} /* namespace pkhost */
