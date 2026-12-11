#include <flutter/dart_project.h>
#include <flutter/flutter_view_controller.h>
#include <windows.h>
#include <algorithm>

#include "flutter_window.h"
#include "utils.h"
#include "window_activation.h"
#include "runtime_launcher.h"

int APIENTRY wWinMain(_In_ HINSTANCE instance, _In_opt_ HINSTANCE prev,
                      _In_ wchar_t *command_line, _In_ int show_command) {
  const auto runtime =
      LaunchCurrentRuntime(CurrentExecutablePath(), GetCommandLineArguments());
  if (runtime != RuntimeLaunch::kOriginal) {
    return runtime == RuntimeLaunch::kStarted ? EXIT_SUCCESS : EXIT_FAILURE;
  }
  const auto activation = OpenWindowActivation(CurrentExecutablePath());
  const HANDLE activation_event = activation.event.get();
  if (!activation_event) {
    return EXIT_FAILURE;
  }
  if (activation.already_running) {
    // 自动重置事件会保留一次唤回请求，即使第一个窗口还在初始化。
    return SetEvent(activation_event) ? EXIT_SUCCESS : EXIT_FAILURE;
  }

  // Attach to console when present (e.g., 'flutter run') or create a
  // new console when running with a debugger.
  if (!::AttachConsole(ATTACH_PARENT_PROCESS) && ::IsDebuggerPresent()) {
    CreateAndAttachConsole();
  }

  // Initialize COM, so that it is available for use in the library and/or
  // plugins.
  ::CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);

  flutter::DartProject project(L"data");

  std::vector<std::string> command_line_arguments =
      GetCommandLineArguments();
  const bool update_candidate =
      std::find(command_line_arguments.begin(), command_line_arguments.end(),
                "--update-nonce") != command_line_arguments.end();

  project.set_dart_entrypoint_arguments(std::move(command_line_arguments));

  FlutterWindow window(project, update_candidate);
  Win32Window::Point origin(10, 10);
  Win32Window::Size size(1120, 760);
  if (!window.Create(L"RoutingStudio", origin, size)) {
    return EXIT_FAILURE;
  }
  window.SetQuitOnClose(true);

  int exit_code = EXIT_SUCCESS;
  bool quitting = false;
  while (!quitting) {
    const DWORD ready = MsgWaitForMultipleObjectsEx(
        1, &activation_event, INFINITE, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
    if (ready == WAIT_OBJECT_0) {
      window.RestoreWorkspace();
    } else if (ready != WAIT_OBJECT_0 + 1) {
      exit_code = EXIT_FAILURE;
      break;
    }

    MSG msg{};
    while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) {
      if (msg.message == WM_QUIT) {
        exit_code = static_cast<int>(msg.wParam);
        quitting = true;
        break;
      }
      TranslateMessage(&msg);
      DispatchMessageW(&msg);
    }
  }

  window.Destroy();
  ::CoUninitialize();
  return exit_code;
}
