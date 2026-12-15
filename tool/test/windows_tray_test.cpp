#include "../../windows/runner/window_activation.h"
#include "../../windows/runner/window_tray.h"

#include <cstdio>
#include <cstdlib>
#include <string>

namespace {

constexpr wchar_t kWindowClass[] = L"RoutingStudioTrayTestWindow";

struct ShellCalls {
  bool available = true;
  bool present = false;
  bool supports_v4 = true;
  int adds = 0;
  int deletes = 0;
  int focus_returns = 0;
  int hide_hints = 0;
  int selected_position = -1;
  UINT version = 0;
  UINT menu_flags = 0;
  bool status_disabled = false;
  NOTIFYICONDATAW icon{};
  std::wstring menu_status;
  std::wstring open_label;
  std::wstring exit_label;
} shell;

bool Check(bool condition, const char* description) {
  if (!condition) {
    std::fprintf(stderr, "FAIL: %s\n", description);
  }
  return condition;
}

BOOL WINAPI Notify(DWORD action, NOTIFYICONDATAW* data) {
  switch (action) {
    case NIM_ADD:
      ++shell.adds;
      if (!shell.available || shell.present) {
        return FALSE;
      }
      shell.present = true;
      shell.icon = *data;
      return TRUE;
    case NIM_MODIFY:
      if (!shell.available || !shell.present) {
        return FALSE;
      }
      if ((data->uFlags & NIF_INFO) && data->szInfo[0]) {
        ++shell.hide_hints;
      }
      shell.icon = *data;
      return TRUE;
    case NIM_SETVERSION:
      shell.version = data->uVersion;
      return shell.present && shell.supports_v4;
    case NIM_DELETE:
      ++shell.deletes;
      shell.present = false;
      return TRUE;
    case NIM_SETFOCUS:
      ++shell.focus_returns;
      return TRUE;
    default:
      return FALSE;
  }
}

std::wstring MenuLabel(HMENU menu, UINT index) {
  wchar_t label[64]{};
  GetMenuStringW(menu, index, label, static_cast<int>(ARRAYSIZE(label)),
                 MF_BYPOSITION);
  return label;
}

BOOL WINAPI SelectMenuItem(HMENU menu, UINT flags, int, int, int, HWND,
                           const RECT*) {
  shell.menu_flags = flags;
  shell.status_disabled =
      (GetMenuState(menu, 0, MF_BYPOSITION) & MF_GRAYED) != 0;
  shell.menu_status = MenuLabel(menu, 0);
  shell.open_label = MenuLabel(menu, 2);
  shell.exit_label = MenuLabel(menu, 3);
  return shell.selected_position < 0
             ? 0
             : static_cast<BOOL>(GetMenuItemID(menu, shell.selected_position));
}

struct TestWindow {
  WindowTray tray{Notify, SelectMenuItem};
  HWND hwnd = nullptr;
  bool cancel_close = true;
  int close_requests = 0;

  ~TestWindow() {
    if (IsWindow(hwnd)) {
      DestroyWindow(hwnd);
    }
  }

  bool Create() {
    hwnd = CreateWindowW(kWindowClass, L"RoutingStudio tray test",
                         WS_OVERLAPPEDWINDOW, 0, 0, 320, 240, nullptr, nullptr,
                         GetModuleHandleW(nullptr), this);
    if (!hwnd) {
      return false;
    }
    tray.Attach(hwnd);
    ShowWindow(hwnd, SW_SHOWNA);
    return true;
  }

  void TrayEvent(UINT event) {
    SendMessageW(hwnd, shell.icon.uCallbackMessage, MAKELPARAM(-20, 30),
                 MAKELPARAM(event, shell.icon.uID));
  }

  void TaskbarCreated() {
    SendMessageW(hwnd, RegisterWindowMessageW(L"TaskbarCreated"), 0, 0);
  }

  bool DispatchClose() {
    MSG message{};
    if (!PeekMessageW(&message, hwnd, WM_CLOSE, WM_CLOSE, PM_REMOVE)) {
      return false;
    }
    DispatchMessageW(&message);
    return true;
  }

  static LRESULT CALLBACK WndProc(HWND hwnd, UINT message, WPARAM wparam,
                                  LPARAM lparam) {
    if (message == WM_NCCREATE) {
      SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(
          reinterpret_cast<CREATESTRUCTW*>(lparam)->lpCreateParams));
    }
    auto* self = reinterpret_cast<TestWindow*>(
        GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    if (self) {
      if (self->tray.HandleMessage(message, wparam, lparam)) {
        return 0;
      }
      if (message == WM_CLOSE) {
        ++self->close_requests;
        if (self->cancel_close) {
          return 0;
        }
      } else if (message == WM_DESTROY) {
        self->tray.Detach();
      }
    }
    return DefWindowProcW(hwnd, message, wparam, lparam);
  }
};

bool TestTrayLifecycle() {
  shell = {};
  TestWindow window;
  if (!Check(window.Create(), "create the desktop test HWND") ||
      !Check(shell.present && shell.adds == 1 &&
                 shell.version == NOTIFYICON_VERSION_4 &&
                 shell.icon.hWnd == window.hwnd && shell.icon.hIcon &&
                 (shell.icon.uFlags & NIF_SHOWTIP) &&
                 std::wstring(shell.icon.szTip).find(L"代理状态尚未同步") !=
                     std::wstring::npos,
             "register the resource icon and version 4 tooltip")) {
    return false;
  }

  SendMessageW(window.hwnd, WM_SYSCOMMAND, SC_MINIMIZE, 0);
  if (!Check(IsWindowVisible(window.hwnd) && IsIconic(window.hwnd),
             "system minimize uses the normal minimized state")) {
    return false;
  }
  window.TrayEvent(NIN_KEYSELECT);
  if (!Check(IsWindowVisible(window.hwnd) && !IsIconic(window.hwnd),
             "keyboard selection restores it")) {
    return false;
  }

  SendMessageW(window.hwnd, WM_SYSCOMMAND, SC_MINIMIZE, 0);
  window.TrayEvent(NIN_SELECT);
  if (!Check(IsWindowVisible(window.hwnd),
             "version 4 mouse selection restores the tray window")) {
    return false;
  }

  ShowWindow(window.hwnd, SW_MAXIMIZE);
  SendMessageW(window.hwnd, WM_SYSCOMMAND, SC_CLOSE | 2, 0);
  SendMessageW(window.hwnd, WM_CLOSE, 0, 0);
  if (!Check(!IsWindowVisible(window.hwnd) && window.close_requests == 1 &&
                 shell.hide_hints == 1 &&
                 (shell.icon.uFlags & NIF_INFO) &&
                 std::wstring(shell.icon.szInfoTitle).find(L"仍在后台运行") !=
                     std::wstring::npos &&
                 std::wstring(shell.icon.szInfo).find(L"右键图标") !=
                     std::wstring::npos,
             "system close hides with one tray explanation, while plain "
             "WM_CLOSE reaches the close handler")) {
    return false;
  }
  window.TrayEvent(WM_LBUTTONDBLCLK);
  if (!Check(IsWindowVisible(window.hwnd) && IsZoomed(window.hwnd),
             "double-click restores the maximized placement")) {
    return false;
  }

  window.tray.SetRunning(true);
  SendMessageW(window.hwnd, WM_SYSCOMMAND, SC_CLOSE, 0);
  window.TrayEvent(WM_CONTEXTMENU);
  if (!Check(std::wstring(shell.icon.szTip).find(L"代理运行中") !=
                 std::wstring::npos &&
                 shell.menu_status == L"代理运行中" && shell.status_disabled &&
                 shell.open_label == L"打开工作台" &&
                 shell.exit_label == L"退出 RoutingStudio" &&
                 (shell.menu_flags & TPM_RETURNCMD),
             "the native popup and tooltip share the reported running state") ||
      !Check(!IsWindowVisible(window.hwnd) && shell.focus_returns == 1,
             "dismissing the menu returns focus to the notification area")) {
    return false;
  }
  window.tray.SetRunning(std::nullopt);
  window.TrayEvent(WM_CONTEXTMENU);
  if (!Check(std::wstring(shell.icon.szTip).find(L"代理状态尚未同步") !=
                 std::wstring::npos &&
                 shell.menu_status == L"代理状态尚未同步",
             "losing the snapshot clears the previous running status")) {
    return false;
  }
  shell.selected_position = 2;
  window.TrayEvent(WM_CONTEXTMENU);
  if (!Check(IsWindowVisible(window.hwnd) && window.close_requests == 1,
             "selecting Open restores the window without requesting exit")) {
    return false;
  }

  window.tray.SetRunning(false);
  SendMessageW(window.hwnd, WM_SYSCOMMAND, SC_CLOSE, 0);
  if (!Check(shell.hide_hints == 1,
             "the tray explanation is shown only once per attach")) {
    return false;
  }
  shell.present = false;
  shell.version = 0;
  window.TaskbarCreated();
  if (!Check(shell.present && shell.adds == 2 &&
                 shell.version == NOTIFYICON_VERSION_4 &&
                 std::wstring(shell.icon.szTip).find(L"代理未运行") !=
                     std::wstring::npos &&
                 !IsWindowVisible(window.hwnd),
             "Explorer restart restores the current tray icon and state")) {
    return false;
  }

  shell.selected_position = 3;
  window.TrayEvent(WM_CONTEXTMENU);
  if (!Check(IsWindowVisible(window.hwnd) && window.close_requests == 1 &&
                 shell.menu_status == L"代理未运行",
             "Exit reveals the window before requesting confirmation") ||
      !Check(window.DispatchClose() && window.close_requests == 2 &&
                 IsWindow(window.hwnd) && shell.present,
             "cancelling the normal close keeps the window and tray alive")) {
    return false;
  }

  window.cancel_close = false;
  SendMessageW(window.hwnd, WM_SYSCOMMAND, SC_CLOSE, 0);
  window.TrayEvent(WM_CONTEXTMENU);
  return Check(window.DispatchClose() && !IsWindow(window.hwnd) &&
                   window.close_requests == 3 && shell.deletes == 1 &&
                   !shell.present,
               "approved exit destroys the window and deletes the tray icon");
}

bool TestTrayUnavailable() {
  shell = {};
  shell.supports_v4 = false;
  TestWindow window;
  if (!Check(window.Create(), "create HWND even without tray registration") ||
      !Check(shell.adds == 1 && !shell.present && shell.deletes == 1,
             "remove a partially registered icon when version 4 fails")) {
    return false;
  }
  SendMessageW(window.hwnd, WM_SYSCOMMAND, SC_MINIMIZE, 0);
  if (!Check(IsWindowVisible(window.hwnd) && IsIconic(window.hwnd),
             "unavailable tray falls back to standard minimization")) {
    return false;
  }
  SendMessageW(window.hwnd, WM_SYSCOMMAND, SC_CLOSE, 0);
  if (!Check(window.close_requests == 1,
             "unavailable tray falls back to ordinary WM_CLOSE")) {
    return false;
  }

  shell.supports_v4 = true;
  window.TaskbarCreated();
  window.tray.RestoreWindow();
  SendMessageW(window.hwnd, WM_SYSCOMMAND, SC_CLOSE, 0);
  if (!Check(!IsWindowVisible(window.hwnd), "hide after registration recovers")) {
    return false;
  }

  shell.present = false;
  shell.available = false;
  window.TaskbarCreated();
  if (!Check(IsWindowVisible(window.hwnd),
             "failed Explorer re-registration returns a hidden window")) {
    return false;
  }

  shell.available = true;
  window.TaskbarCreated();
  shell.present = false;
  shell.available = false;
  SendMessageW(window.hwnd, WM_SYSCOMMAND, SC_MINIMIZE, 0);
  return Check(IsWindowVisible(window.hwnd) && IsIconic(window.hwnd),
               "a stale tray icon cannot cause an unrecoverable hide");
}

bool TestOnIsolatedDesktop() {
  const auto original = GetThreadDesktop(GetCurrentThreadId());
  const std::wstring name =
      L"RoutingStudioTrayTest-" + std::to_wstring(GetCurrentProcessId());
  const auto desktop =
      CreateDesktopW(name.c_str(), nullptr, nullptr, 0, GENERIC_ALL, nullptr);
  if (!Check(desktop != nullptr, "create a desktop that is never shown")) {
    return false;
  }
  bool passed = false;
  if (Check(SetThreadDesktop(desktop) != FALSE, "use the isolated desktop")) {
    WNDCLASSW window_class{};
    window_class.hInstance = GetModuleHandleW(nullptr);
    window_class.lpszClassName = kWindowClass;
    window_class.lpfnWndProc = TestWindow::WndProc;
    passed = Check(RegisterClassW(&window_class) != 0, "register the test class") &&
             TestTrayLifecycle() && TestTrayUnavailable();
    passed = Check(SetThreadDesktop(original) != FALSE, "restore test thread") &&
             passed;
  }
  CloseDesktop(desktop);
  return passed;
}

bool TestActivationScope() {
  const std::wstring prefix = CurrentExecutablePath() + L".activation-test-" +
                              std::to_wstring(GetCurrentProcessId());
  const std::wstring path_a = prefix + L"\\A\\RoutingStudio.exe";
  const std::wstring path_b = prefix + L"\\B\\RoutingStudio.exe";
  const auto first = OpenWindowActivation(path_a);
  const auto second = OpenWindowActivation(path_a);
  const auto other = OpenWindowActivation(path_b);
  return Check(first.event && !first.already_running && second.event &&
                   second.already_running && other.event && !other.already_running,
               "only another launch with the same executable path reuses the event") &&
         Check(SetEvent(second.event.get()) != FALSE &&
                   WaitForSingleObject(other.event.get(), 0) == WAIT_TIMEOUT &&
                   WaitForSingleObject(first.event.get(), 0) == WAIT_OBJECT_0 &&
                   WaitForSingleObject(first.event.get(), 0) == WAIT_TIMEOUT,
               "an early activation is queued once for the matching path only");
}

}  // namespace

int main() {
  if (!TestOnIsolatedDesktop() || !TestActivationScope()) {
    return EXIT_FAILURE;
  }
  std::puts("Windows tray and launch activation tests passed.");
  return EXIT_SUCCESS;
}
