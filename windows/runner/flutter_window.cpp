#include "flutter_window.h"

#include <flutter/standard_method_codec.h>
#include <flutter/method_result_functions.h>

#include <optional>
#include <variant>

#include "flutter/generated_plugin_registrant.h"

FlutterWindow::FlutterWindow(const flutter::DartProject& project,
                             bool update_candidate)
    : project_(project), update_candidate_(update_candidate) {}

FlutterWindow::~FlutterWindow() {
  Destroy();
}

bool FlutterWindow::OnCreate() {
  if (!Win32Window::OnCreate()) {
    return false;
  }

  RECT frame = GetClientArea();

  // The size here must match the window dimensions to avoid unnecessary surface
  // creation / destruction in the startup path.
  flutter_controller_ = std::make_unique<flutter::FlutterViewController>(
      frame.right - frame.left, frame.bottom - frame.top, project_);
  // Ensure that basic setup of the controller was successful.
  if (!flutter_controller_->engine() || !flutter_controller_->view()) {
    return false;
  }
  RegisterPlugins(flutter_controller_->engine());
  if (!SetChildContent(flutter_controller_->view()->GetNativeWindow())) {
    return false;
  }
  RegisterWindowChromeChannel();
  lifecycle_channel_ = std::make_unique<flutter::MethodChannel<>>(
      flutter_controller_->engine()->messenger(), "routingstudio/lifecycle",
      &flutter::StandardMethodCodec::GetInstance());
  if (!update_candidate_) tray_.Attach(GetHandle());

  flutter_controller_->engine()->SetNextFrameCallback([&]() {
    if (!update_candidate_) this->Show();
  });

  // Flutter can complete the first frame before the "show window" callback is
  // registered. The following call ensures a frame is pending to ensure the
  // window is shown. It is a no-op if the first frame hasn't completed yet.
  flutter_controller_->ForceRedraw();

  return true;
}

void FlutterWindow::OnDestroy() {
  tray_.Detach();
  if (window_chrome_channel_) {
    window_chrome_channel_->SetMethodCallHandler(nullptr);
    window_chrome_channel_.reset();
  }
  lifecycle_channel_.reset();
  flutter_controller_.reset();

  Win32Window::OnDestroy();
}

void FlutterWindow::RestoreWorkspace() {
  tray_.RestoreWindow();
}

void FlutterWindow::RequestExit() {
  if (exit_request_pending_) return;
  exit_request_pending_ = true;
  lifecycle_channel_->InvokeMethod(
      "requestExit", nullptr,
      std::make_unique<flutter::MethodResultFunctions<>>(
          [this](const flutter::EncodableValue* response) {
            exit_request_pending_ = false;
            if (response) {
              const auto* confirmed = std::get_if<bool>(response);
              if (confirmed && *confirmed) PostQuitMessage(0);
            }
          },
          [this](const std::string&, const std::string&,
                 const flutter::EncodableValue*) {
            exit_request_pending_ = false;
          },
          [this]() { exit_request_pending_ = false; }));
}

void FlutterWindow::RegisterWindowChromeChannel() {
  maximized_ = IsZoomed(GetHandle()) != FALSE;
  window_chrome_channel_ = std::make_unique<flutter::MethodChannel<>>(
      flutter_controller_->engine()->messenger(), "routingstudio/window_chrome",
      &flutter::StandardMethodCodec::GetInstance());
  window_chrome_channel_->SetMethodCallHandler(
      [this](const flutter::MethodCall<>& call,
             std::unique_ptr<flutter::MethodResult<>> result) {
        const HWND hwnd = GetHandle();
        const auto& method = call.method_name();
        if (method == "prepareHotUi") {
          result->Success(flutter::EncodableValue(1));
          return;
        }
        if (method == "showAfterUpdate") {
          if (update_candidate_) {
            update_candidate_ = false;
            tray_.Attach(hwnd);
          }
          Show();
          result->Success();
          return;
        }
        if (method == "isMaximized") {
          result->Success(flutter::EncodableValue(IsZoomed(hwnd) != FALSE));
          return;
        }
        if (method == "startDrag") {
          StartDragging();
        } else if (method == "minimize") {
          PostMessage(hwnd, WM_SYSCOMMAND, SC_MINIMIZE, 0);
        } else if (method == "toggleMaximize") {
          PostMessage(hwnd, WM_SYSCOMMAND,
                      IsZoomed(hwnd) ? SC_RESTORE : SC_MAXIMIZE, 0);
        } else if (method == "close") {
          PostMessage(hwnd, WM_SYSCOMMAND, SC_CLOSE, 0);
        } else if (method == "exit") {
          // 由 Flutter 现有的退出流程决定是否真正关闭窗口。
          PostMessage(hwnd, WM_CLOSE, 0, 0);
        } else if (method == "setTrayState") {
          if (const auto* state =
                  std::get_if<flutter::EncodableMap>(call.arguments())) {
            const auto running = state->find(flutter::EncodableValue("running"));
            if (running != state->end()) {
              if (running->second.IsNull()) {
                tray_.SetRunning(std::nullopt);
                result->Success();
                return;
              }
              if (const auto* value = std::get_if<bool>(&running->second)) {
                tray_.SetRunning(*value);
                result->Success();
                return;
              }
            }
          }
          result->Error("invalid-arguments",
                        "setTrayState requires a bool or null running");
          return;
        } else {
          result->NotImplemented();
          return;
        }
        result->Success();
      });
}

LRESULT
FlutterWindow::MessageHandler(HWND hwnd, UINT const message,
                              WPARAM const wparam,
                              LPARAM const lparam) noexcept {
  if (tray_.HandleMessage(message, wparam, lparam)) {
    return 0;
  }
  if (message == WM_CLOSE) {
    // 辅助窗口不能影响退出确认，先让 Dart 完成保存和宿主收尾。
    RequestExit();
    return 0;
  }

  // Give Flutter, including plugins, an opportunity to handle window messages.
  if (flutter_controller_) {
    std::optional<LRESULT> result =
        flutter_controller_->HandleTopLevelWindowProc(hwnd, message, wparam,
                                                      lparam);
    if (result) {
      return *result;
    }
    if (message == WM_FONTCHANGE) {
      flutter_controller_->engine()->ReloadSystemFonts();
    }
  }

  const LRESULT result =
      Win32Window::MessageHandler(hwnd, message, wparam, lparam);
  if (message == WM_SIZE && window_chrome_channel_) {
    const bool maximized = IsZoomed(hwnd) != FALSE;
    if (maximized != maximized_) {
      maximized_ = maximized;
      window_chrome_channel_->InvokeMethod(
          "maximizedChanged",
          std::make_unique<flutter::EncodableValue>(maximized));
    }
  }
  return result;
}
