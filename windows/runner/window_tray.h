#ifndef RUNNER_WINDOW_TRAY_H_
#define RUNNER_WINDOW_TRAY_H_

#include <windows.h>
#include <shellapi.h>

#include <optional>

class WindowTray {
 public:
  explicit WindowTray(decltype(&Shell_NotifyIconW) notify = Shell_NotifyIconW,
                      decltype(&TrackPopupMenu) track_menu = TrackPopupMenu);
  ~WindowTray();

  WindowTray(const WindowTray&) = delete;
  WindowTray& operator=(const WindowTray&) = delete;

  void Attach(HWND window);
  void Detach();
  void SetRunning(std::optional<bool> running);
  void RestoreWindow();
  bool HandleMessage(UINT message, WPARAM wparam, LPARAM lparam);

 private:
  const wchar_t* Status() const;
  NOTIFYICONDATAW IconData() const;
  bool AddIcon();
  bool RefreshIcon();
  void ShowHideHint();
  void RecoverIfHidden();
  void OpenMenu(POINT position);

  decltype(&Shell_NotifyIconW) notify_;
  decltype(&TrackPopupMenu) track_menu_;
  HWND window_ = nullptr;
  HICON icon_ = nullptr;
  UINT taskbar_created_ = 0;
  bool registered_ = false;
  bool hidden_by_tray_ = false;
  bool hide_hint_shown_ = false;
  bool menu_open_ = false;
  std::optional<bool> running_;
};

#endif  // RUNNER_WINDOW_TRAY_H_
