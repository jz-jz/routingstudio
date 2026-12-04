#include "../../windows/runner/win32_window.h"

#include <cstdio>
#include <cstdlib>

namespace {

bool Check(bool condition, const char* description) {
  if (!condition) {
    std::fprintf(stderr, "FAIL: %s\n", description);
  }
  return condition;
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

bool TestFrame() {
  Win32Window window;
  if (!Check(window.Create(L"RoutingStudio frame test", {10, 10}, {480, 320}),
             "create the real hidden runner HWND")) {
    return false;
  }
  const HWND hwnd = window.GetHandle();
  const UINT dpi = GetDpiForWindow(hwnd);
  if (!Check(!IsWindowVisible(hwnd), "the runner stays hidden") ||
      !Check(dpi != 0 &&
                 AreDpiAwarenessContextsEqual(
                     GetWindowDpiAwarenessContext(hwnd),
                     DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2),
             "the runner uses the PerMonitorV2 manifest")) {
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
  return Check(!IsWindowVisible(hwnd), "the maximized test window stays hidden") &&
         Check(EqualRect(&maximized, &work),
               "the maximized client does not cover the taskbar") &&
         Check(HitTest(hwnd, work.left, work.top) == HTCLIENT &&
                   HitTest(child, work.left, work.top) == HTCLIENT,
               "maximized edges belong to the client");
}

}  // namespace

int main() {
  if (!TestFrame()) {
    return EXIT_FAILURE;
  }
  std::puts("Windows frame test passed.");
  return EXIT_SUCCESS;
}
