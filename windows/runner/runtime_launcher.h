#ifndef RUNNER_RUNTIME_LAUNCHER_H_
#define RUNNER_RUNTIME_LAUNCHER_H_

#include <string>
#include <vector>

enum class RuntimeLaunch { kOriginal, kStarted, kFailed };
RuntimeLaunch LaunchCurrentRuntime(const std::wstring& executable,
                                  const std::vector<std::string>& arguments);

#endif
