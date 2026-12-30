/* PluginKit host process - plugin DLL loader.
 *
 * Owns the LoadLibrary/GetProcAddress/FreeLibrary lifetime and the C ABI call
 * wrappers.  Every failure is reported as a human readable string that the
 * caller forwards to the manager through FT_STATE.
 */
#ifndef PKHOST_PLUGIN_LOADER_H
#define PKHOST_PLUGIN_LOADER_H

#include <stdint.h>

#include <map>
#include <string>
#include <vector>

#include "plugin_api.h"

namespace pkhost {

/* "id=hello;version=1.0.0;requires=" -> map.  Returns false on an empty
 * description. */
bool ParsePluginDescriptor(const std::string& text, std::map<std::string, std::string>* out);

class PluginLoader {
 public:
  PluginLoader();
  ~PluginLoader();

  /* LoadLibraryExW(dll, NULL, LOAD_WITH_ALTERED_SEARCH_PATH) + resolve the six
   * mandatory exports.  `dllPath` is UTF-8. */
  bool Load(const std::string& dllPath, std::string* err);

  /* pkPluginApiVersion() == PK_PLUGIN_API_VERSION */
  bool CheckApiVersion(std::string* err);

  /* pkPluginQuery(&services); returns the raw descriptor string. */
  bool Query(PkHostServicesV1* services, std::string* description, std::string* err);

  bool CallLoad(std::string* err);
  bool CallStart(std::string* err);
  bool CallStop(std::string* err);
  bool CallUnload(std::string* err);

  /* FreeLibrary; safe to call twice. */
  void ReleaseModule(std::string* err);

  bool moduleLoaded() const { return module_ != NULL; }
  bool hasRpc() const { return rpc_ != NULL; }
  bool hasTask() const { return task_ != NULL; }
  bool hasEvent() const { return event_ != NULL; }
  const std::string& path() const { return path_; }

  /* Optional exports.  Return PK_E_UNSUPPORTED when the plugin does not export
   * the symbol.  For InvokeRpc the host receives a plugin-allocated buffer and
   * frees it with delete[]. */
  int32_t InvokeRpc(const char* method, const uint8_t* in, uint32_t inLen,
                    std::vector<uint8_t>* out);
  int32_t InvokeTask(uint32_t taskId, const std::vector<uint8_t>& payload);
  int32_t InvokeEvent(const char* topic, const uint8_t* payload, uint32_t len);

 private:
  void Reset();

  void* module_;
  std::string path_;

  PkFnApiVersionV1 apiVersion_;
  PkFnQueryV1 query_;
  PkFnLifecycleV1 load_;
  PkFnLifecycleV1 start_;
  PkFnLifecycleV1 stop_;
  PkFnUnloadV1 unload_;

  PkFnRpcDirectV1 rpc_;
  PkFnTaskV1 task_;
  PkFnEventV1 event_;

  PluginLoader(const PluginLoader&);
  PluginLoader& operator=(const PluginLoader&);
};

} /* namespace pkhost */

#endif /* PKHOST_PLUGIN_LOADER_H */
