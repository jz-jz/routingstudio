#include "window_activation.h"

#include <cstdint>

namespace {

constexpr DWORD kMaxPathLength = 32768;

std::wstring NormalizePath(const std::wstring& executable) {
  std::wstring path(kMaxPathLength, L'\0');
  const HANDLE file =
      CreateFileW(executable.c_str(), 0,
                  FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                  nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
  if (file != INVALID_HANDLE_VALUE) {
    const DWORD size = GetFinalPathNameByHandleW(
        file, path.data(), kMaxPathLength, FILE_NAME_NORMALIZED);
    CloseHandle(file);
    if (size != 0 && size < kMaxPathLength) {
      path.resize(size);
      return path;
    }
  }

  // 某些网络文件系统无法查询规范路径，仍以完整的 EXE 启动路径为准。
  path = executable;
  CharUpperBuffW(path.data(), static_cast<DWORD>(path.size()));
  return path;
}

}  // namespace

std::wstring CurrentExecutablePath() {
  std::wstring path(kMaxPathLength, L'\0');
  const DWORD size = GetModuleFileNameW(nullptr, path.data(), kMaxPathLength);
  if (size == 0 || size >= kMaxPathLength) {
    return {};
  }
  path.resize(size);
  return path;
}

WindowActivation OpenWindowActivation(const std::wstring& executable) {
  if (executable.empty()) {
    return {};
  }

  // 名字按 EXE 的规范路径隔离；固定散列格式避免命名对象的长度限制。
  std::uint64_t hash = 14695981039346656037ULL;
  for (wchar_t character : NormalizePath(executable)) {
    hash = (hash ^ static_cast<std::uint16_t>(character)) * 1099511628211ULL;
  }
  const std::wstring name =
      L"Local\\RoutingStudio.Runner.Activate." + std::to_wstring(hash);
  WindowActivation activation;
  SetLastError(ERROR_SUCCESS);
  const HANDLE event = CreateEventW(nullptr, FALSE, FALSE, name.c_str());
  activation.already_running = event && GetLastError() == ERROR_ALREADY_EXISTS;
  activation.event.reset(event);
  return activation;
}
