#include "runtime_launcher.h"

#include <windows.h>

#include <algorithm>
#include <filesystem>
#include <fstream>
#include <regex>

namespace {
enum class PathState { kMissing, kRegular, kInvalid };

PathState InspectPath(const std::filesystem::path& path, bool directory) {
  const DWORD attributes = GetFileAttributesW(path.c_str());
  if (attributes == INVALID_FILE_ATTRIBUTES) {
    return GetLastError() == ERROR_FILE_NOT_FOUND ? PathState::kMissing
                                                 : PathState::kInvalid;
  }
  if ((attributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DEVICE)) ||
      ((attributes & FILE_ATTRIBUTE_DIRECTORY) != 0) != directory) {
    return PathState::kInvalid;
  }
  return PathState::kRegular;
}

bool ResolveCurrentRuntime(const std::filesystem::path& root,
                           std::filesystem::path& target) {
  for (auto path = root;; path = path.parent_path()) {
    if (InspectPath(path, true) != PathState::kRegular) return false;
    if (!path.has_relative_path()) break;
  }
  const auto runtime = root / L".runtime";
  const auto runtime_state = InspectPath(runtime, true);
  if (runtime_state == PathState::kMissing) return true;
  if (runtime_state != PathState::kRegular) return false;

  const auto pointer = runtime / L"current-ui.txt";
  const auto pointer_state = InspectPath(pointer, false);
  if (pointer_state == PathState::kMissing) return true;
  if (pointer_state != PathState::kRegular) return false;

  // 与宿主共用 80 字节版本名上限，另留两个字节给 CRLF 和一个字节检测超长。
  constexpr size_t kMaxNameSize = 80;
  char bytes[kMaxNameSize + 3];
  std::ifstream input(pointer, std::ios::binary);
  if (!input) return false;
  input.read(bytes, sizeof(bytes));
  const auto size = static_cast<size_t>(input.gcount());
  if (input.bad() || !input.eof() || size == sizeof(bytes)) return false;
  std::string name(bytes, size);
  while (!name.empty() && (name.back() == '\n' || name.back() == '\r')) {
    name.pop_back();
  }
  static const std::regex format(R"([0-9]+\.[0-9]+\.[0-9]+-[0-9A-F]{16})");
  if (name.size() > kMaxNameSize || !std::regex_match(name, format)) {
    return false;
  }

  const auto versions = runtime / L"versions";
  const auto candidate = versions / name;
  const auto bridge = candidate / L"bridge";
  const auto executable = candidate / L"RoutingStudio.exe";
  if (InspectPath(versions, true) != PathState::kRegular ||
      InspectPath(candidate, true) != PathState::kRegular ||
      InspectPath(executable, false) != PathState::kRegular ||
      InspectPath(bridge, true) != PathState::kRegular ||
      InspectPath(bridge / L"RoutingBridge.dll", false) != PathState::kRegular) {
    return false;
  }
  target = executable;
  return true;
}
}  // namespace

RuntimeLaunch LaunchCurrentRuntime(const std::wstring& executable,
                                  const std::vector<std::string>& arguments) {
  // 新版窗口已指定稳定宿主目录，不能再次跟随指针启动自己。
  if (std::find(arguments.begin(), arguments.end(), "--runtime-root") !=
      arguments.end()) {
    return RuntimeLaunch::kOriginal;
  }
  const auto root = std::filesystem::path(executable).parent_path();
  std::filesystem::path target;
  if (!ResolveCurrentRuntime(root, target)) return RuntimeLaunch::kFailed;
  if (target.empty()) return RuntimeLaunch::kOriginal;

  const auto candidate = target.parent_path();
  std::wstring command = L"\"" + target.wstring() + L"\" --runtime-root \"" +
                         root.wstring() + L"\"";
  STARTUPINFOW startup{};
  startup.cb = sizeof(startup);
  PROCESS_INFORMATION process{};
  if (!CreateProcessW(target.c_str(), command.data(), nullptr, nullptr, FALSE,
                      CREATE_UNICODE_ENVIRONMENT, nullptr, candidate.c_str(),
                      &startup, &process)) {
    return RuntimeLaunch::kFailed;
  }
  CloseHandle(process.hThread);
  CloseHandle(process.hProcess);
  return RuntimeLaunch::kStarted;
}
