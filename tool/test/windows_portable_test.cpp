#include <windows.h>
#include <tlhelp32.h>

#include <cstdio>
#include <filesystem>
#include <fstream>
#include <string>

namespace {

struct Session {
  HDESK desktop = nullptr;
  HANDLE job = nullptr;
  PROCESS_INFORMATION process{};
  PROCESS_INFORMATION relaunch{};

  ~Session() {
    if (job) CloseHandle(job);
    if (relaunch.hThread) CloseHandle(relaunch.hThread);
    if (relaunch.hProcess) CloseHandle(relaunch.hProcess);
    if (process.hThread) CloseHandle(process.hThread);
    if (process.hProcess) CloseHandle(process.hProcess);
    if (desktop) CloseDesktop(desktop);
  }
};

struct WindowQuery {
  DWORD process_id;
  HWND window = nullptr;
};

bool Check(bool condition, const char* description) {
  if (!condition) {
    std::fprintf(stderr, "FAIL: %s (Win32 %lu)\n", description, GetLastError());
  }
  return condition;
}

BOOL CALLBACK FindRunner(HWND window, LPARAM parameter) {
  auto* query = reinterpret_cast<WindowQuery*>(parameter);
  DWORD owner = 0;
  GetWindowThreadProcessId(window, &owner);
  wchar_t class_name[128]{};
  GetClassNameW(window, class_name, 128);
  if (owner == query->process_id &&
      std::wstring(class_name) == L"FLUTTER_RUNNER_WIN32_WINDOW") {
    query->window = window;
    return FALSE;
  }
  return TRUE;
}

bool HasBridge(DWORD parent_id) {
  const HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
  if (snapshot == INVALID_HANDLE_VALUE) return false;
  PROCESSENTRY32W entry{};
  entry.dwSize = sizeof(entry);
  bool found = false;
  if (Process32FirstW(snapshot, &entry)) {
    do {
      if (entry.th32ParentProcessID == parent_id &&
          _wcsicmp(entry.szExeFile, L"RoutingBridge.exe") == 0) {
        found = true;
        break;
      }
    } while (Process32NextW(snapshot, &entry));
  }
  CloseHandle(snapshot);
  return found;
}

bool Launch(const std::wstring& path, const std::wstring& directory,
            std::wstring& desktop_name, HANDLE job,
            PROCESS_INFORMATION& process) {
  std::wstring command = L"\"" + path + L"\"";
  STARTUPINFOW startup{};
  startup.cb = sizeof(startup);
  startup.lpDesktop = desktop_name.data();
  if (!Check(CreateProcessW(
                 path.c_str(), command.data(), nullptr, nullptr, FALSE,
                 CREATE_SUSPENDED | CREATE_UNICODE_ENVIRONMENT, nullptr,
                 directory.c_str(), &startup, &process) != FALSE,
             "launch the actual portable EXE on the isolated desktop")) {
    return false;
  }
  if (!Check(AssignProcessToJobObject(job, process.hProcess) != FALSE,
             "attach the suspended process to its test job")) {
    TerminateProcess(process.hProcess, 1);
    return false;
  }
  return Check(ResumeThread(process.hThread) != DWORD(-1),
               "start the portable application");
}

bool WaitForVisibility(HWND window, bool visible) {
  const ULONGLONG deadline = GetTickCount64() + 5000;
  do {
    if (!IsWindow(window)) {
      return false;
    }
    if ((IsWindowVisible(window) != FALSE) == visible) {
      return true;
    }
    Sleep(20);
  } while (GetTickCount64() < deadline);
  return false;
}

bool TestPortable(const wchar_t* executable) {
  const std::wstring path(executable);
  const std::wstring directory = path.substr(0, path.find_last_of(L"\\/"));
  const DWORD workspace =
      GetFileAttributesW((directory + L"\\bridge\\workspace").c_str());
  const DWORD workspace_error = GetLastError();
  if (!Check(workspace == INVALID_FILE_ATTRIBUTES &&
                 (workspace_error == ERROR_FILE_NOT_FOUND ||
                  workspace_error == ERROR_PATH_NOT_FOUND),
             "use a fresh build-stage bundle without an existing workspace")) {
    return false;
  }
  // 本机 GUI 验收也显式选择 manual，不能依赖默认配置或伪造 CI 环境。
  const auto test_workspace =
      std::filesystem::path(directory) / L"bridge" / L"workspace";
  std::filesystem::create_directory(test_workspace);
  {
    std::ofstream settings(test_workspace / L"workspace.json",
                           std::ios::binary);
    settings << R"({"Applications":{},"CaptureMode":"manual","AutomaticUpdate":false,"UniVpnAutoImport":false})";
    if (!Check(static_cast<bool>(settings), "write an explicit manual workspace")) {
      return false;
    }
  }

  Session session;
  const HDESK original = GetThreadDesktop(GetCurrentThreadId());
  std::wstring desktop_name =
      L"RoutingStudioAcceptance-" + std::to_wstring(GetCurrentProcessId());
  session.desktop = CreateDesktopW(desktop_name.c_str(), nullptr, nullptr, 0,
                                   GENERIC_ALL, nullptr);
  if (!Check(session.desktop != nullptr, "create an isolated test desktop")) {
    return false;
  }
  if (GetThreadDesktop(GetCurrentThreadId()) != original &&
      !Check(SetThreadDesktop(original) != FALSE,
             "keep the acceptance thread on its original desktop")) {
    return false;
  }

  session.job = CreateJobObjectW(nullptr, nullptr);
  JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
  limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
  if (!Check(session.job &&
                 SetInformationJobObject(session.job,
                                         JobObjectExtendedLimitInformation,
                                         &limits, sizeof(limits)),
             "isolate only the acceptance process tree")) {
    return false;
  }

  wchar_t startup_directory[MAX_PATH]{};
  const UINT startup_length = GetSystemDirectoryW(startup_directory, MAX_PATH);
  if (!Check(startup_length > 0 && startup_length < MAX_PATH,
             "resolve the unrelated Windows startup working directory") ||
      !Launch(path, startup_directory, desktop_name, session.job, session.process)) {
    return false;
  }

  WindowQuery query{session.process.dwProcessId};
  bool ready = false;
  const ULONGLONG deadline = GetTickCount64() + 30000;
  do {
    if (WaitForSingleObject(session.process.hProcess, 100) != WAIT_TIMEOUT) {
      break;
    }
    query.window = nullptr;
    EnumDesktopWindows(session.desktop, FindRunner,
                       reinterpret_cast<LPARAM>(&query));
    ready = query.window && IsWindowVisible(query.window) &&
            GetWindow(query.window, GW_CHILD) &&
            HasBridge(session.process.dwProcessId);
  } while (!ready && GetTickCount64() < deadline);
  if (!Check(ready, "render the Flutter window and start its real bridge")) {
    return false;
  }

  RECT bounds{};
  RECT client{};
  GetWindowRect(query.window, &bounds);
  GetClientRect(query.window, &client);
  MapWindowPoints(query.window, nullptr, reinterpret_cast<POINT*>(&client), 2);
  if (!Check(EqualRect(&bounds, &client),
             "the packaged application has no native title strip") ||
      !Check(GetThreadDesktop(GetCurrentThreadId()) == original,
             "leave the user's desktop unchanged")) {
    return false;
  }

  // 此桌面没有 Explorer 托盘；直接隐藏真实窗口来验证再次启动的唤回路径。
  if (!Check(ShowWindowAsync(query.window, SW_HIDE) != FALSE &&
                 WaitForVisibility(query.window, false),
             "hide the first portable window without closing it") ||
      !Launch(path, directory + L"\\data", desktop_name, session.job,
              session.relaunch) ||
      !Check(WaitForSingleObject(session.relaunch.hProcess, 10000) ==
                 WAIT_OBJECT_0,
             "the same-path relaunch exits after signaling the first instance") ||
      !Check(WaitForVisibility(query.window, true) &&
                 HasBridge(session.process.dwProcessId),
             "relaunch restores the original HWND and keeps its bridge running")) {
    return false;
  }
  DWORD relaunch_exit = 1;
  if (!Check(GetExitCodeProcess(session.relaunch.hProcess, &relaunch_exit) &&
                 relaunch_exit == 0,
             "the second process reports successful activation")) {
    return false;
  }

  // 首帧可能早于首次宿主状态；退出被启动过程拒绝时，待状态就绪再请求。
  const ULONGLONG close_deadline = GetTickCount64() + 15000;
  do {
    PostMessageW(query.window, WM_CLOSE, 0, 0);
    if (WaitForSingleObject(session.process.hProcess, 250) == WAIT_OBJECT_0) {
      break;
    }
  } while (GetTickCount64() < close_deadline);
  if (!Check(WaitForSingleObject(session.process.hProcess, 0) == WAIT_OBJECT_0,
             "close the actual application through its normal exit flow")) {
    return false;
  }
  DWORD exit_code = 1;
  GetExitCodeProcess(session.process.hProcess, &exit_code);
  return Check(exit_code == 0, "the portable application exits successfully");
}

}

int wmain(int count, wchar_t** arguments) {
  if (count != 2 || !TestPortable(arguments[1])) return 1;
  std::puts("Windows portable startup and relaunch passed on an isolated desktop.");
  return 0;
}
