#include "win32_window.h"

#include <commctrl.h>
#include <dwmapi.h>
#include <flutter_windows.h>
#include <windowsx.h>

#include "resource.h"

namespace {

/// Window attribute that enables dark mode window decorations.
///
/// Redefined in case the developer's machine has a Windows SDK older than
/// version 10.0.22000.0.
/// See: https://docs.microsoft.com/windows/win32/api/dwmapi/ne-dwmapi-dwmwindowattribute
#ifndef DWMWA_USE_IMMERSIVE_DARK_MODE
#define DWMWA_USE_IMMERSIVE_DARK_MODE 20
#endif

constexpr const wchar_t kWindowClassName[] = L"FLUTTER_RUNNER_WIN32_WINDOW";

// Windows 11 圆角首选项；旧版系统忽略此属性。
constexpr DWORD kDwmWindowCornerPreference = 33;
constexpr DWORD kDwmRoundCorners = 2;
constexpr int kMinClientWidthDip = 320;

/// Registry key for app theme preference.
///
/// A value of 0 indicates apps should use dark mode. A non-zero or missing
/// value indicates apps should use light mode.
constexpr const wchar_t kGetPreferredBrightnessRegKey[] =
  L"Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize";
constexpr const wchar_t kGetPreferredBrightnessRegValue[] = L"AppsUseLightTheme";

// The number of Win32Window objects that currently exist.
static int g_active_window_count = 0;

using EnableNonClientDpiScaling = BOOL __stdcall(HWND hwnd);

// Scale helper to convert logical scaler values to physical using passed in
// scale factor
int Scale(int source, double scale_factor) {
  return static_cast<int>(source * scale_factor);
}

// Dynamically loads the |EnableNonClientDpiScaling| from the User32 module.
// This API is only needed for PerMonitor V1 awareness mode.
void EnableFullDpiSupportIfAvailable(HWND hwnd) {
  HMODULE user32_module = LoadLibraryA("User32.dll");
  if (!user32_module) {
    return;
  }
  auto enable_non_client_dpi_scaling =
      reinterpret_cast<EnableNonClientDpiScaling*>(
          GetProcAddress(user32_module, "EnableNonClientDpiScaling"));
  if (enable_non_client_dpi_scaling != nullptr) {
    enable_non_client_dpi_scaling(hwnd);
  }
  FreeLibrary(user32_module);
}

LRESULT ResizeHitTest(HWND window, LPARAM position) {
  if (IsZoomed(window) || IsIconic(window)) {
    return HTCLIENT;
  }

  RECT bounds{};
  GetWindowRect(window, &bounds);
  const POINT point{GET_X_LPARAM(position), GET_Y_LPARAM(position)};
  if (!PtInRect(&bounds, point)) {
    return HTNOWHERE;
  }

  const UINT dpi = GetDpiForWindow(window);
  const int padding = GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
  const int width = GetSystemMetricsForDpi(SM_CXSIZEFRAME, dpi) + padding;
  const int height = GetSystemMetricsForDpi(SM_CYSIZEFRAME, dpi) + padding;
  const bool left = point.x < bounds.left + width;
  const bool right = point.x >= bounds.right - width;
  if (point.y < bounds.top + height) {
    return left ? HTTOPLEFT : right ? HTTOPRIGHT : HTTOP;
  }
  if (point.y >= bounds.bottom - height) {
    return left ? HTBOTTOMLEFT : right ? HTBOTTOMRIGHT : HTBOTTOM;
  }
  return left ? HTLEFT : right ? HTRIGHT : HTCLIENT;
}

}  // namespace

// Manages the Win32Window's window class registration.
class WindowClassRegistrar {
 public:
  ~WindowClassRegistrar() = default;

  // Returns the singleton registrar instance.
  static WindowClassRegistrar* GetInstance() {
    if (!instance_) {
      instance_ = new WindowClassRegistrar();
    }
    return instance_;
  }

  // Returns the name of the window class, registering the class if it hasn't
  // previously been registered.
  const wchar_t* GetWindowClass();

  // Unregisters the window class. Should only be called if there are no
  // instances of the window.
  void UnregisterWindowClass();

 private:
  WindowClassRegistrar() = default;

  static WindowClassRegistrar* instance_;

  bool class_registered_ = false;
};

WindowClassRegistrar* WindowClassRegistrar::instance_ = nullptr;

const wchar_t* WindowClassRegistrar::GetWindowClass() {
  if (!class_registered_) {
    WNDCLASS window_class{};
    window_class.hCursor = LoadCursor(nullptr, IDC_ARROW);
    window_class.lpszClassName = kWindowClassName;
    window_class.style = CS_HREDRAW | CS_VREDRAW;
    window_class.cbClsExtra = 0;
    window_class.cbWndExtra = 0;
    window_class.hInstance = GetModuleHandle(nullptr);
    window_class.hIcon =
        LoadIcon(window_class.hInstance, MAKEINTRESOURCE(IDI_APP_ICON));
    window_class.hbrBackground = 0;
    window_class.lpszMenuName = nullptr;
    window_class.lpfnWndProc = Win32Window::WndProc;
    RegisterClass(&window_class);
    class_registered_ = true;
  }
  return kWindowClassName;
}

void WindowClassRegistrar::UnregisterWindowClass() {
  UnregisterClass(kWindowClassName, nullptr);
  class_registered_ = false;
}

Win32Window::Win32Window() {
  ++g_active_window_count;
}

Win32Window::~Win32Window() {
  --g_active_window_count;
  Destroy();
}

bool Win32Window::Create(const std::wstring& title,
                         const Point& origin,
                         const Size& size) {
  Destroy();

  const wchar_t* window_class =
      WindowClassRegistrar::GetInstance()->GetWindowClass();

  const POINT target_point = {static_cast<LONG>(origin.x),
                              static_cast<LONG>(origin.y)};
  HMONITOR monitor = MonitorFromPoint(target_point, MONITOR_DEFAULTTONEAREST);
  UINT dpi = FlutterDesktopGetDpiForMonitor(monitor);
  double scale_factor = dpi / 96.0;

  HWND window = CreateWindow(
      window_class, title.c_str(), WS_OVERLAPPEDWINDOW,
      Scale(origin.x, scale_factor), Scale(origin.y, scale_factor),
      Scale(size.width, scale_factor), Scale(size.height, scale_factor),
      nullptr, nullptr, GetModuleHandle(nullptr), this);

  if (!window) {
    return false;
  }

  // 自定义标题栏已不再提供最大化与最小化按钮，系统菜单同步移除对应冗余项。
  if (const HMENU system_menu = GetSystemMenu(window, FALSE)) {
    DeleteMenu(system_menu, SC_MINIMIZE, MF_BYCOMMAND);
    DeleteMenu(system_menu, SC_MAXIMIZE, MF_BYCOMMAND);
    DrawMenuBar(window);
  }

  UpdateTheme(window);
  // 保留一个像素的 DWM 边框，用于系统阴影和圆角。
  const MARGINS margins{0, 0, 0, 1};
  DwmExtendFrameIntoClientArea(window, &margins);
  DwmSetWindowAttribute(window, kDwmWindowCornerPreference, &kDwmRoundCorners,
                        sizeof(kDwmRoundCorners));

  return OnCreate();
}

bool Win32Window::Show() {
  return ShowWindow(window_handle_, SW_SHOWNORMAL);
}

// static
LRESULT CALLBACK Win32Window::WndProc(HWND const window,
                                      UINT const message,
                                      WPARAM const wparam,
                                      LPARAM const lparam) noexcept {
  if (message == WM_NCCREATE) {
    auto window_struct = reinterpret_cast<CREATESTRUCT*>(lparam);
    SetWindowLongPtr(window, GWLP_USERDATA,
                     reinterpret_cast<LONG_PTR>(window_struct->lpCreateParams));

    auto that = static_cast<Win32Window*>(window_struct->lpCreateParams);
    EnableFullDpiSupportIfAvailable(window);
    that->window_handle_ = window;
  } else if (Win32Window* that = GetThisFromHandle(window)) {
    return that->MessageHandler(window, message, wparam, lparam);
  }

  return DefWindowProc(window, message, wparam, lparam);
}

LRESULT
Win32Window::MessageHandler(HWND hwnd,
                            UINT const message,
                            WPARAM const wparam,
                            LPARAM const lparam) noexcept {
  switch (message) {
    case WM_NCCALCSIZE: {
      // 保留可缩放窗口样式和系统菜单，由 Flutter 绘制整个客户区。
      RECT& client = wparam
                         ? reinterpret_cast<NCCALCSIZE_PARAMS*>(lparam)->rgrc[0]
                         : *reinterpret_cast<RECT*>(lparam);
      if (IsZoomed(hwnd)) {
        MONITORINFO monitor{};
        monitor.cbSize = sizeof(monitor);
        RECT visible{};
        if (GetMonitorInfo(MonitorFromRect(&client, MONITOR_DEFAULTTONEAREST),
                           &monitor) &&
            IntersectRect(&visible, &client, &monitor.rcWork)) {
          client = visible;
        }
      }
      return 0;
    }

    case WM_NCACTIVATE:
      return DefWindowProc(hwnd, message, wparam, -1);

    case WM_NCHITTEST:
      return ResizeHitTest(hwnd, lparam);

    case WM_GETMINMAXINFO: {
      auto* limits = reinterpret_cast<MINMAXINFO*>(lparam);
      const LONG min_width = MulDiv(kMinClientWidthDip, GetDpiForWindow(hwnd),
                                    USER_DEFAULT_SCREEN_DPI);
      if (limits->ptMinTrackSize.x < min_width) {
        limits->ptMinTrackSize.x = min_width;
      }
      MONITORINFO monitor{};
      monitor.cbSize = sizeof(monitor);
      if (GetMonitorInfo(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST),
                         &monitor)) {
        limits->ptMaxPosition = {monitor.rcWork.left - monitor.rcMonitor.left,
                                 monitor.rcWork.top - monitor.rcMonitor.top};
        limits->ptMaxSize = {monitor.rcWork.right - monitor.rcWork.left,
                             monitor.rcWork.bottom - monitor.rcWork.top};
      }
      return 0;
    }

    case WM_DESTROY:
      window_handle_ = nullptr;
      // 消息仍可能在 Flutter 的关闭回调内，退出消息循环后再销毁引擎。
      if (quit_on_close_) {
        PostQuitMessage(0);
      }
      return 0;

    case WM_DPICHANGED: {
      auto newRectSize = reinterpret_cast<RECT*>(lparam);
      LONG newWidth = newRectSize->right - newRectSize->left;
      LONG newHeight = newRectSize->bottom - newRectSize->top;

      SetWindowPos(hwnd, nullptr, newRectSize->left, newRectSize->top, newWidth,
                   newHeight, SWP_NOZORDER | SWP_NOACTIVATE);

      return 0;
    }
    case WM_SIZE: {
      RECT rect = GetClientArea();
      if (child_content_ != nullptr) {
        // Size and position the child window.
        MoveWindow(child_content_, rect.left, rect.top, rect.right - rect.left,
                   rect.bottom - rect.top, TRUE);
      }
      return 0;
    }

    case WM_ACTIVATE:
      if (LOWORD(wparam) != WA_INACTIVE && child_content_ != nullptr) {
        SetFocus(child_content_);
      }
      return 0;

    case WM_DWMCOLORIZATIONCOLORCHANGED:
      UpdateTheme(hwnd);
      return 0;
  }

  return DefWindowProc(hwnd, message, wparam, lparam);
}

void Win32Window::Destroy() {
  DetachChildContent();
  OnDestroy();

  if (window_handle_) {
    DestroyWindow(window_handle_);
    window_handle_ = nullptr;
  }
  if (g_active_window_count == 0) {
    WindowClassRegistrar::GetInstance()->UnregisterWindowClass();
  }
}

Win32Window* Win32Window::GetThisFromHandle(HWND const window) noexcept {
  return reinterpret_cast<Win32Window*>(
      GetWindowLongPtr(window, GWLP_USERDATA));
}

bool Win32Window::SetChildContent(HWND content) {
  DetachChildContent();
  SetParent(content, window_handle_);
  if (GetParent(content) != window_handle_) {
    return false;
  }
  if (!SetWindowSubclass(content, ChildWndProc,
                          reinterpret_cast<UINT_PTR>(this),
                          reinterpret_cast<DWORD_PTR>(this))) {
    return false;
  }
  child_content_ = content;
  RECT frame = GetClientArea();

  MoveWindow(content, frame.left, frame.top, frame.right - frame.left,
             frame.bottom - frame.top, true);

  SetFocus(child_content_);
  return true;
}

void Win32Window::DetachChildContent() {
  if (child_content_) {
    RemoveWindowSubclass(child_content_, ChildWndProc,
                          reinterpret_cast<UINT_PTR>(this));
    child_content_ = nullptr;
  }
}

LRESULT CALLBACK Win32Window::ChildWndProc(HWND window, UINT message,
                                         WPARAM wparam, LPARAM lparam,
                                         UINT_PTR,
                                         DWORD_PTR host_pointer) noexcept {
  auto* host = reinterpret_cast<Win32Window*>(host_pointer);
  const HWND parent = host->window_handle_;
  // 内容窗口可先解除父子关系，宿主归属由子类回调保存到销毁时。
  const bool attached = parent && GetParent(window) == parent;

  if (attached && message == WM_NCHITTEST &&
      ResizeHitTest(parent, lparam) != HTCLIENT) {
    // 同一线程的父窗口会收到边缘命中，客户区内仍由 Flutter 处理指针。
    return HTTRANSPARENT;
  }
  // 键盘焦点在子窗口，系统菜单命令仍由顶层窗口处理。
  if (attached && (message == WM_SYSKEYDOWN || message == WM_SYSCHAR) &&
      wparam == VK_SPACE && (HIWORD(lparam) & KF_ALTDOWN)) {
    if (message == WM_SYSKEYDOWN && !(HIWORD(lparam) & KF_REPEAT)) {
      PostMessage(parent, WM_SYSCOMMAND, SC_KEYMENU, VK_SPACE);
    }
    return 0;
  }
  if (message == WM_NCDESTROY) {
    host->DetachChildContent();
  }
  return DefSubclassProc(window, message, wparam, lparam);
}

void Win32Window::StartDragging() {
  if (!child_content_ || GetCapture() != child_content_) {
    return;
  }
  POINT cursor{};
  if (!GetCursorPos(&cursor)) {
    return;
  }
  POINT child_point = cursor;
  ScreenToClient(child_content_, &child_point);
  // 系统移动循环会接管鼠标抬起事件，先结束 Flutter 的拖动手势。
  SendMessage(child_content_, WM_LBUTTONUP, 0,
              MAKELPARAM(child_point.x, child_point.y));
  PostMessage(window_handle_, WM_NCLBUTTONDOWN, HTCAPTION,
              MAKELPARAM(cursor.x, cursor.y));
}

RECT Win32Window::GetClientArea() {
  RECT frame;
  GetClientRect(window_handle_, &frame);
  return frame;
}

HWND Win32Window::GetHandle() {
  return window_handle_;
}

void Win32Window::SetQuitOnClose(bool quit_on_close) {
  quit_on_close_ = quit_on_close;
}

bool Win32Window::OnCreate() {
  // No-op; provided for subclasses.
  return true;
}

void Win32Window::OnDestroy() {
  // No-op; provided for subclasses.
}

void Win32Window::UpdateTheme(HWND const window) {
  DWORD light_mode;
  DWORD light_mode_size = sizeof(light_mode);
  LSTATUS result = RegGetValue(HKEY_CURRENT_USER, kGetPreferredBrightnessRegKey,
                               kGetPreferredBrightnessRegValue,
                               RRF_RT_REG_DWORD, nullptr, &light_mode,
                               &light_mode_size);

  if (result == ERROR_SUCCESS) {
    BOOL enable_dark_mode = light_mode == 0;
    DwmSetWindowAttribute(window, DWMWA_USE_IMMERSIVE_DARK_MODE,
                          &enable_dark_mode, sizeof(enable_dark_mode));
  }
}
