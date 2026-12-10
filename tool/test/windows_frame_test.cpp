#include "../../windows/runner/win32_window.h"

#include <commctrl.h>
#include <cstdio>
#include <cstdlib>
#include <string_view>

// 现有窗口测试目标未链接启动器，直接编译同一实现以覆盖真实解析路径。
#include "../../windows/runner/runtime_launcher.cpp"

namespace {

LRESULT CALLBACK ObserveChild(HWND window, UINT message, WPARAM wparam,
                             LPARAM lparam, UINT_PTR, DWORD_PTR counter) {
  if (message == WM_NULL) {
    ++*reinterpret_cast<int*>(counter);
  }
  return DefSubclassProc(window, message, wparam, lparam);
}

bool Check(bool condition, const char* description) {
  if (!condition) {
    std::fprintf(stderr, "FAIL: %s\n", description);
  }
  return condition;
}

bool TestRuntimePointerAt(const std::filesystem::path& root) {
  namespace fs = std::filesystem;
  constexpr char kVersion[] = "3.8.0-0123456789ABCDEF";
  const auto runtime = root / L".runtime";
  const auto pointer = runtime / L"current-ui.txt";
  const auto versions = runtime / L"versions";
  const auto executable = root / L"RoutingStudio.exe";
  const auto launch = [&] { return LaunchCurrentRuntime(executable.wstring(), {}); };
  const auto rejected = [&] {
    fs::path target;
    return !ResolveCurrentRuntime(root, target);
  };
  const auto write = [](const fs::path& path, const std::string& content) {
    std::ofstream file(path, std::ios::binary);
    file << content;
    file.close();
    return file.good();
  };
  const auto create_version = [&](const std::string& name) {
    const auto directory = versions / name;
    fs::create_directories(directory / L"bridge");
    return write(directory / L"RoutingStudio.exe", "") &&
           write(directory / L"bridge" / L"RoutingBridge.dll", "");
  };
  if (!Check(launch() == RuntimeLaunch::kOriginal, "missing runtime uses original") ||
      !Check(write(runtime, "") && launch() == RuntimeLaunch::kFailed,
             "runtime file cannot cause fallback")) {
    return false;
  }
  fs::rename(runtime, root / L"runtime-file");
  fs::create_directory(runtime);
  if (!Check(launch() == RuntimeLaunch::kOriginal, "missing pointer uses original")) {
    return false;
  }
  fs::create_directory(pointer);
  if (!Check(launch() == RuntimeLaunch::kFailed, "pointer cannot be a directory")) {
    return false;
  }
  fs::rename(pointer, runtime / L"pointer-directory");
  if (!Check(create_version(kVersion), "create valid layout")) return false;

  for (const char* name : {"3.8-0123456789ABCDEF", "3..0-0123456789ABCDEF",
                           "3.A.0-0123456789ABCDEF", "3.8.0.1-0123456789ABCDEF",
                           "3.8.0-0123456789ABCDE-"}) {
    if (!Check(create_version(name) && write(pointer, name) && rejected(), name)) {
      return false;
    }
  }
  for (const auto& invalid : {std::string(), std::string("\r\n"),
                              std::string("3.8.0-0123456789abcdef"),
                              "\xef\xbb\xbf" + std::string(kVersion),
                              kVersion + std::string("\nextra"),
                              kVersion + std::string(83, '\n')}) {
    if (!Check(write(pointer, invalid) && rejected(),
               "reject malformed pointer content")) {
      return false;
    }
  }

  const auto expected = versions / kVersion / L"RoutingStudio.exe";
  fs::path target;
  if (!Check(write(pointer, std::string(kVersion) + "\r\n") &&
                 ResolveCurrentRuntime(root, target) && target == expected,
             "resolve an ASCII pointer with CRLF")) {
    return false;
  }
  HANDLE locked = CreateFileW(pointer.c_str(), GENERIC_WRITE, 0, nullptr,
                              OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
  if (!Check(locked != INVALID_HANDLE_VALUE, "lock the pointer")) return false;
  const bool locked_rejected = rejected();
  CloseHandle(locked);
  if (!Check(locked_rejected, "locked pointer cannot fall back")) {
    return false;
  }

  const auto core = expected.parent_path() / L"bridge" / L"RoutingBridge.dll";
  fs::rename(core, core.wstring() + L".file");
  fs::create_directory(core);
  if (!Check(rejected(), "core entry cannot be a directory")) {
    return false;
  }
  fs::rename(core, core.wstring() + L".directory");
  fs::rename(core.wstring() + L".file", core);
  fs::rename(expected, expected.wstring() + L".file");
  fs::create_directory(expected);
  if (!Check(rejected(), "UI entry cannot be a directory")) {
    return false;
  }
  fs::rename(expected, expected.wstring() + L".directory");
  fs::rename(expected.wstring() + L".file", expected);

  const auto moved_pointer = runtime / L"pointer-file";
  fs::rename(pointer, moved_pointer);
  constexpr DWORD kAllowUnprivilegedLink = 0x2;
  if (!CreateSymbolicLinkW(pointer.c_str(), moved_pointer.c_str(), kAllowUnprivilegedLink)) {
    if (GetLastError() == ERROR_PRIVILEGE_NOT_HELD) {
      std::puts("SKIP symbolic link cases: the process cannot create symbolic links.");
      return true;
    }
    return Check(false, "create pointer symlink");
  }
  if (!Check(rejected(), "pointer cannot link to a valid file")) return false;
  fs::rename(moved_pointer, runtime / L"pointer-moved");
  if (!Check(rejected(), "dangling pointer cannot fall back")) {
    return false;
  }
  fs::rename(runtime, root / L"runtime-moved");
  return Check(CreateSymbolicLinkW(runtime.c_str(), (root / L"missing").c_str(),
                                   kAllowUnprivilegedLink | SYMBOLIC_LINK_FLAG_DIRECTORY) &&
                   rejected(),
               "dangling runtime directory cannot fall back");
}

bool TestRuntimePointer(const std::filesystem::path& root) {
  namespace fs = std::filesystem;
  if (!Check(fs::create_directories(root), "create isolated pointer fixtures")) return false;
  try {
    return TestRuntimePointerAt(root);
  } catch (const fs::filesystem_error& error) {
    std::fprintf(stderr, "FAIL: %s\n", error.what());
    return false;
  }
}

RECT ClientInScreen(HWND window) {
  RECT client{};
  GetClientRect(window, &client);
  MapWindowPoints(window, nullptr, reinterpret_cast<POINT*>(&client), 2);
  return client;
}

LRESULT HitTest(HWND window, LONG x, LONG y) {
  return SendMessage(window, WM_NCHITTEST, 0, MAKELPARAM(x, y));
}

class CloseWindow : public Win32Window {
 public:
  bool inside_close = false;
  bool destroyed_during_close = false;
  int destroy_calls = 0;

 protected:
  LRESULT MessageHandler(HWND window, UINT message, WPARAM wparam,
                         LPARAM lparam) noexcept override {
    if (message != WM_CLOSE) {
      return Win32Window::MessageHandler(window, message, wparam, lparam);
    }
    inside_close = true;
    const auto result =
        Win32Window::MessageHandler(window, message, wparam, lparam);
    inside_close = false;
    return result;
  }

  void OnDestroy() override {
    destroyed_during_close |= inside_close;
    ++destroy_calls;
  }
};

bool TestCloseTeardown() {
  CloseWindow window;
  if (!Check(window.Create(L"Close lifecycle", {10, 10}, {320, 240}),
             "create a real close lifecycle window")) {
    return false;
  }
  window.destroy_calls = 0;
  const HWND handle = window.GetHandle();
  SendMessage(handle, WM_CLOSE, 0, 0);
  if (!Check(!IsWindow(handle) && window.destroy_calls == 0 &&
                 !window.destroyed_during_close,
             "WM_CLOSE unwinds before releasing the hosted engine")) {
    return false;
  }
  window.Destroy();
  return Check(window.destroy_calls == 1 && !window.destroyed_during_close,
               "release engine resources after returning from the close callback");
}

bool TestFrame() {
  Win32Window window;
  if (!Check(window.Create(L"RoutingStudio frame test", {10, 10}, {480, 320}),
             "create the real hidden runner HWND")) {
    return false;
  }
  const HWND hwnd = window.GetHandle();
  const UINT dpi = GetDpiForWindow(hwnd);
  const HMENU system_menu = GetSystemMenu(hwnd, FALSE);
  if (!Check(!IsWindowVisible(hwnd), "the runner stays hidden") ||
      !Check(dpi != 0 &&
                 AreDpiAwarenessContextsEqual(
                     GetWindowDpiAwarenessContext(hwnd),
                     DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2),
             "the runner uses the PerMonitorV2 manifest") ||
      !Check(system_menu &&
                 GetMenuState(system_menu, SC_MINIMIZE, MF_BYCOMMAND) ==
                     static_cast<UINT>(-1) &&
                 GetMenuState(system_menu, SC_MAXIMIZE, MF_BYCOMMAND) ==
                     static_cast<UINT>(-1),
             "the system menu omits redundant minimize and maximize items")) {
    return false;
  }

  RECT bounds{};
  GetWindowRect(hwnd, &bounds);
  const RECT client = ClientInScreen(hwnd);
  if (!Check(EqualRect(&client, &bounds),
             "the restored client fills the window without a caption")) {
    return false;
  }

  const int padding = GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
  const int horizontal = GetSystemMetricsForDpi(SM_CXSIZEFRAME, dpi) + padding;
  const int vertical = GetSystemMetricsForDpi(SM_CYSIZEFRAME, dpi) + padding;
  const LONG x = (bounds.left + bounds.right) / 2;
  const LONG y = (bounds.top + bounds.bottom) / 2;
  const LONG right = bounds.right - 1;
  const LONG bottom = bounds.bottom - 1;
  if (!Check(HitTest(hwnd, bounds.left, bounds.top) == HTTOPLEFT &&
                 HitTest(hwnd, right, bounds.top) == HTTOPRIGHT &&
                 HitTest(hwnd, bounds.left, bottom) == HTBOTTOMLEFT &&
                 HitTest(hwnd, right, bottom) == HTBOTTOMRIGHT,
             "all corners resize") ||
      !Check(HitTest(hwnd, bounds.left + horizontal - 1, y) == HTLEFT &&
                 HitTest(hwnd, right - horizontal + 1, y) == HTRIGHT &&
                 HitTest(hwnd, x, bounds.top + vertical - 1) == HTTOP &&
                 HitTest(hwnd, x, bottom - vertical + 1) == HTBOTTOM,
             "all edges use the current DPI's frame metrics") ||
      !Check(HitTest(hwnd, bounds.left + horizontal, y) == HTCLIENT &&
                 HitTest(hwnd, x, bounds.top + vertical) == HTCLIENT,
             "the next pixel belongs to the Flutter client")) {
    return false;
  }

  const HWND child = CreateWindowEx(
      0, L"STATIC", L"", WS_CHILD | WS_VISIBLE | SS_NOTIFY, 0, 0, 1, 1, hwnd,
      nullptr, GetModuleHandle(nullptr), nullptr);
  if (!Check(child && window.SetChildContent(child),
             "attach a real child HWND") ||
      !Check(HitTest(child, bounds.left, y) == HTTRANSPARENT &&
                 HitTest(child, x, bounds.top) == HTTRANSPARENT &&
                 HitTest(child, x, y) == HTCLIENT,
             "the child passes resize edges to its parent")) {
    return false;
  }
  SendMessage(child, WM_SYSKEYDOWN, VK_SPACE, MAKELPARAM(1, KF_ALTDOWN));
  MSG menu{};
  if (!Check(PeekMessage(&menu, hwnd, WM_SYSCOMMAND, WM_SYSCOMMAND, PM_REMOVE) &&
                 menu.wParam == SC_KEYMENU && menu.lParam == VK_SPACE,
             "Alt+Space from the child posts the native system menu command")) {
    return false;
  }

  MONITORINFO monitor{};
  monitor.cbSize = sizeof(monitor);
  if (!Check(GetMonitorInfo(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST),
                            &monitor),
             "get the window's monitor and work area")) {
    return false;
  }
  MINMAXINFO limits{};
  SendMessage(hwnd, WM_GETMINMAXINFO, 0, reinterpret_cast<LPARAM>(&limits));
  const RECT& work = monitor.rcWork;
  if (!Check(limits.ptMaxPosition.x == work.left - monitor.rcMonitor.left &&
                 limits.ptMaxPosition.y == work.top - monitor.rcMonitor.top &&
                 limits.ptMaxSize.x == work.right - work.left &&
                 limits.ptMaxSize.y == work.bottom - work.top,
             "the maximize bounds use the monitor work area") ||
      !Check(limits.ptMinTrackSize.x >=
                 MulDiv(320, dpi, USER_DEFAULT_SCREEN_DPI),
             "the minimum tracking width scales with DPI")) {
    return false;
  }

  // 让真实窗口执行最大化时的客户区计算，全程保持隐藏。
  SetWindowLongPtr(hwnd, GWL_STYLE,
                   GetWindowLongPtr(hwnd, GWL_STYLE) | WS_MAXIMIZE);
  RECT outer = monitor.rcMonitor;
  InflateRect(&outer, 1, 1);
  if (!Check(IsZoomed(hwnd) &&
                 SetWindowPos(hwnd, nullptr, outer.left, outer.top,
                              outer.right - outer.left,
                              outer.bottom - outer.top,
                              SWP_FRAMECHANGED | SWP_NOACTIVATE | SWP_NOZORDER),
             "apply the maximized frame to the hidden window")) {
    return false;
  }
  const RECT maximized = ClientInScreen(hwnd);
  if (!Check(!IsWindowVisible(hwnd), "the maximized test window stays hidden") ||
      !Check(EqualRect(&maximized, &work),
             "the maximized client does not cover the taskbar") ||
      !Check(HitTest(hwnd, work.left, work.top) == HTCLIENT &&
                 HitTest(child, work.left, work.top) == HTCLIENT,
             "maximized edges belong to the client")) {
    return false;
  }
  // 子窗口解除归属后，回调仍须能正确收尾。
  if (!Check(SetParent(child, nullptr) == hwnd && GetParent(child) != hwnd,
             "detach the real child while its host remains alive")) {
    return false;
  }
  SendMessage(child, WM_NULL, 0, 0);
  if (!Check(DestroyWindow(child) != FALSE,
             "destroy detached content without accessing an absent parent")) {
    return false;
  }
  // 移除本次挂载不能覆盖 Flutter 或输入法后来加入的子类回调。
  int observed = 0;
  const HWND replacement = CreateWindowEx(
      0, L"STATIC", L"", WS_CHILD, 0, 0, 1, 1, hwnd, nullptr,
      GetModuleHandle(nullptr), nullptr);
  if (!Check(replacement && window.SetChildContent(replacement) &&
                 SetWindowSubclass(replacement, ObserveChild, 1,
                                    reinterpret_cast<DWORD_PTR>(&observed)) &&
                 SetParent(replacement, nullptr) == hwnd,
             "attach content with another live subclass callback")) {
    return false;
  }
  window.Destroy();
  SendMessage(replacement, WM_NULL, 0, 0);
  return Check(observed == 1,
               "detaching the host preserves another subclass callback") &&
         Check(DestroyWindow(replacement) != FALSE,
               "destroy content after its host has closed");
}

}  // namespace

int wmain(int argc, wchar_t* argv[]) {
  const bool pointer_only =
      argc == 3 && std::wstring_view(argv[2]) == L"--runtime-pointer-only";
  if (argc < 2 || argc > 3 || !TestRuntimePointer(argv[1]) ||
      (!pointer_only && (!TestFrame() || !TestCloseTeardown()))) {
    return EXIT_FAILURE;
  }
  std::puts(pointer_only ? "Windows runtime pointer test passed."
                         : "Windows frame and runtime pointer tests passed.");
  return EXIT_SUCCESS;
}
