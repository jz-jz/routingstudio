#include "window_tray.h"

#include <strsafe.h>
#include <windowsx.h>

#include "resource.h"

namespace {

constexpr UINT kTrayCallback = WM_APP + 1;
constexpr UINT kTrayId = 1;
constexpr int kOpenWindow = 1;
constexpr int kExitApplication = 2;

}  // namespace

WindowTray::WindowTray(decltype(&Shell_NotifyIconW) notify,
                       decltype(&TrackPopupMenu) track_menu)
    : notify_(notify), track_menu_(track_menu) {}

WindowTray::~WindowTray() {
  Detach();
}

void WindowTray::Attach(HWND window) {
  window_ = window;
  hide_hint_shown_ = false;
  taskbar_created_ = RegisterWindowMessageW(L"TaskbarCreated");
  icon_ = static_cast<HICON>(LoadImageW(
      GetModuleHandleW(nullptr), MAKEINTRESOURCEW(IDI_APP_ICON), IMAGE_ICON,
      GetSystemMetrics(SM_CXSMICON), GetSystemMetrics(SM_CYSMICON), 0));
  if (taskbar_created_ && icon_) {
    AddIcon();
  }
}

void WindowTray::Detach() {
  if (registered_) {
    auto data = IconData();
    notify_(NIM_DELETE, &data);
    registered_ = false;
  }
  if (icon_) {
    DestroyIcon(icon_);
    icon_ = nullptr;
  }
  window_ = nullptr;
  hidden_by_tray_ = false;
}

const wchar_t* WindowTray::Status() const {
  if (!running_.has_value()) {
    return L"代理状态尚未同步";
  }
  return *running_ ? L"代理运行中" : L"代理未运行";
}

NOTIFYICONDATAW WindowTray::IconData() const {
  NOTIFYICONDATAW data{};
  data.cbSize = sizeof(data);
  data.hWnd = window_;
  data.uID = kTrayId;
  data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP;
  data.uCallbackMessage = kTrayCallback;
  data.hIcon = icon_;
  StringCchPrintfW(data.szTip, ARRAYSIZE(data.szTip), L"RoutingStudio · %ls",
                   Status());
  return data;
}

bool WindowTray::AddIcon() {
  auto data = IconData();
  // TaskbarCreated 也可能在 DPI 变化时广播，已有的同一图标可直接更新。
  registered_ = notify_(NIM_ADD, &data) || notify_(NIM_MODIFY, &data);
  if (registered_) {
    data.uVersion = NOTIFYICON_VERSION_4;
    if (!notify_(NIM_SETVERSION, &data)) {
      notify_(NIM_DELETE, &data);
      registered_ = false;
    }
  }
  return registered_;
}

void WindowTray::SetRunning(std::optional<bool> running) {
  if (running_ == running) {
    return;
  }
  running_ = running;
  RefreshIcon();
}

bool WindowTray::RefreshIcon() {
  if (registered_) {
    auto data = IconData();
    if (!notify_(NIM_MODIFY, &data)) {
      notify_(NIM_DELETE, &data);
      registered_ = false;
      RecoverIfHidden();
    }
  }
  return registered_;
}

void WindowTray::ShowHideHint() {
  if (!registered_ || hide_hint_shown_) {
    return;
  }
  auto data = IconData();
  data.uFlags |= NIF_INFO;
  data.dwInfoFlags = NIIF_INFO;
  StringCchCopyW(data.szInfoTitle, ARRAYSIZE(data.szInfoTitle),
                 L"RoutingStudio 仍在后台运行");
  StringCchCopyW(data.szInfo, ARRAYSIZE(data.szInfo),
                 L"已收进系统托盘。右键图标可重新打开或退出。");
  if (notify_(NIM_MODIFY, &data)) {
    hide_hint_shown_ = true;
  }
}

void WindowTray::RecoverIfHidden() {
  if (hidden_by_tray_ && !IsWindowVisible(window_)) {
    ShowWindow(window_, SW_SHOWNA);
  }
  hidden_by_tray_ = false;
}

void WindowTray::RestoreWindow() {
  if (!window_) {
    return;
  }
  hidden_by_tray_ = false;
  if (IsIconic(window_)) {
    ShowWindow(window_, SW_RESTORE);
  } else if (!IsWindowVisible(window_)) {
    ShowWindow(window_, SW_SHOW);
  }
  if (!SetForegroundWindow(window_)) {
    FLASHWINFO flash{sizeof(flash), window_, FLASHW_TRAY, 3, 0};
    FlashWindowEx(&flash);
  }
}

void WindowTray::OpenMenu(POINT position) {
  if (menu_open_) {
    return;
  }
  const HMENU menu = CreatePopupMenu();
  if (!menu) {
    return;
  }

  const HWND owner = window_;
  int command = 0;
  if (AppendMenuW(menu, MF_STRING | MF_GRAYED, 0, Status()) &&
      AppendMenuW(menu, MF_SEPARATOR, 0, nullptr) &&
      AppendMenuW(menu, MF_STRING, kOpenWindow, L"打开工作台") &&
      AppendMenuW(menu, MF_STRING, kExitApplication, L"退出 RoutingStudio")) {
    SetMenuDefaultItem(menu, kOpenWindow, FALSE);
    SetForegroundWindow(owner);
    menu_open_ = true;
    command = track_menu_(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY,
                          position.x, position.y, 0, owner, nullptr);
    menu_open_ = false;
  }
  DestroyMenu(menu);
  if (window_ != owner) {
    return;
  }

  // 弹出菜单结束后唤醒消息循环，确保下一次右键菜单可正常关闭。
  PostMessageW(owner, WM_NULL, 0, 0);
  if (command == kOpenWindow || command == kExitApplication) {
    RestoreWindow();
    if (command == kExitApplication) {
      // 先显示由 Flutter 负责的退出确认，再走普通关闭消息。
      PostMessageW(owner, WM_CLOSE, 0, 0);
    }
  } else if (registered_) {
    auto data = IconData();
    notify_(NIM_SETFOCUS, &data);
  }
}

bool WindowTray::HandleMessage(UINT message, WPARAM wparam, LPARAM lparam) {
  if (!window_) {
    return false;
  }
  if (taskbar_created_ && message == taskbar_created_ && icon_) {
    if (!AddIcon()) {
      RecoverIfHidden();
    }
    return true;
  }
  if (message == WM_SYSCOMMAND) {
    const WPARAM command = wparam & 0xFFF0;
    if (command == SC_CLOSE && RefreshIcon()) {
      hidden_by_tray_ = true;
      ShowWindow(window_, SW_HIDE);
      ShowHideHint();
      return true;
    }
  }
  if (message == kTrayCallback && registered_ && HIWORD(lparam) == kTrayId) {
    switch (LOWORD(lparam)) {
      case NIN_SELECT:
      case WM_LBUTTONDBLCLK:
      case NIN_KEYSELECT:
        RestoreWindow();
        break;
      case WM_CONTEXTMENU:
        OpenMenu({GET_X_LPARAM(wparam), GET_Y_LPARAM(wparam)});
        break;
    }
    return true;
  }
  return false;
}
