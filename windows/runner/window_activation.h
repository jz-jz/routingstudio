#ifndef RUNNER_WINDOW_ACTIVATION_H_
#define RUNNER_WINDOW_ACTIVATION_H_

#include <windows.h>

#include <memory>
#include <string>

struct WindowActivation {
  std::unique_ptr<void, decltype(&CloseHandle)> event{nullptr, CloseHandle};
  bool already_running = false;
};

std::wstring CurrentExecutablePath();
WindowActivation OpenWindowActivation(const std::wstring& executable);

#endif  // RUNNER_WINDOW_ACTIVATION_H_
