#include "TaskbarTapProtocol.h"

#include <shellapi.h>
#include <objbase.h>

#include <atomic>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <unordered_map>
#include <vector>

namespace
{
    using namespace ToneLux::TaskbarTap;

    using PFN_InitializeXamlDiagnosticsEx = HRESULT(WINAPI*)(
        LPCWSTR endPointName,
        DWORD pid,
        LPCWSTR wszDllXamlDiagnostics,
        LPCWSTR wszTAPDllName,
        CLSID tapClsid,
        LPCWSTR wszInitializationData);

    struct HostState
    {
        std::atomic<bool> shuttingDown{ false };
        std::mutex mutex;
        HANDLE bridgePipe = INVALID_HANDLE_VALUE;
        DWORD injectedExplorerPid = 0;
        bool restoredAll = false;
        std::unordered_map<int64_t, std::string> lastAppliedByHwnd;
    };

    std::string WideToUtf8(const std::wstring& ws)
    {
        if (ws.empty()) return "";
        int len = WideCharToMultiByte(CP_UTF8, 0, ws.c_str(), static_cast<int>(ws.size()), nullptr, 0, nullptr, nullptr);
        if (len <= 0) return "";
        std::string out(len, '\0');
        WideCharToMultiByte(CP_UTF8, 0, ws.c_str(), static_cast<int>(ws.size()), out.data(), len, nullptr, nullptr);
        return out;
    }

    std::wstring GetTapDllPath()
    {
        wchar_t exePath[MAX_PATH] = {};
        DWORD len = GetModuleFileNameW(nullptr, exePath, MAX_PATH);
        if (len == 0 || len >= MAX_PATH) return L"";
        std::wstring path(exePath, len);
        size_t slash = path.find_last_of(L"\\/");
        if (slash != std::wstring::npos)
        {
            path.resize(slash + 1);
        }
        return path + L"ToneLux.TaskbarTap.x64.dll";
    }

    DWORD GetExplorerPid()
    {
        HWND tray = FindWindowW(L"Shell_TrayWnd", nullptr);
        if (!tray) return 0;
        DWORD pid = 0;
        GetWindowThreadProcessId(tray, &pid);
        return pid;
    }

    bool WriteLine(HANDLE hPipe, const std::string& jsonLine)
    {
        if (hPipe == INVALID_HANDLE_VALUE) return false;
        std::string payload = jsonLine;
        if (payload.empty() || payload.back() != '\n')
        {
            payload.push_back('\n');
        }
        DWORD written = 0;
        return WriteFile(hPipe, payload.data(), static_cast<DWORD>(payload.size()), &written, nullptr) != FALSE;
    }

    bool SendToBridge(HostState& state, const std::string& line)
    {
        std::lock_guard<std::mutex> lock(state.mutex);
        if (state.bridgePipe == INVALID_HANDLE_VALUE) return false;
        return WriteLine(state.bridgePipe, line);
    }

    bool InjectIntoExplorer(HostState& state, DWORD explorerPid, const std::wstring& tapDllPath, std::string& outError)
    {
        if (explorerPid == 0)
        {
            outError = "未找到 Shell_TrayWnd 所属的 explorer.exe 进程";
            return false;
        }
        if (GetFileAttributesW(tapDllPath.c_str()) == INVALID_FILE_ATTRIBUTES)
        {
            outError = "未找到 ToneLux.TaskbarTap.x64.dll";
            return false;
        }

        // Create bridge pipe server before injecting so TAP can connect immediately
        std::wstring bridgePipeName = GetBridgePipeName(explorerPid);
        HANDLE hBridge = CreateNamedPipeW(
            bridgePipeName.c_str(),
            PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED,
            PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
            1,
            8192,
            8192,
            0,
            nullptr);
        if (hBridge == INVALID_HANDLE_VALUE)
        {
            DWORD err = GetLastError();
            outError = "创建桥接命名管道失败 err=" + std::to_string(err);
            return false;
        }

        OVERLAPPED ov{};
        ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        BOOL connImmediate = ConnectNamedPipe(hBridge, &ov);
        DWORD connErr = connImmediate ? ERROR_SUCCESS : GetLastError();
        if (!connImmediate && connErr != ERROR_IO_PENDING && connErr != ERROR_PIPE_CONNECTED)
        {
            CloseHandle(ov.hEvent);
            CloseHandle(hBridge);
            outError = "监听桥接管道失败 err=" + std::to_string(connErr);
            return false;
        }

        HMODULE hXaml = LoadLibraryW(L"Windows.UI.Xaml.dll");
        if (!hXaml)
        {
            CancelIoEx(hBridge, &ov);
            CloseHandle(ov.hEvent);
            CloseHandle(hBridge);
            outError = "加载 Windows.UI.Xaml.dll 失败";
            return false;
        }

        auto pInit = reinterpret_cast<PFN_InitializeXamlDiagnosticsEx>(
            GetProcAddress(hXaml, "InitializeXamlDiagnosticsEx"));
        if (!pInit)
        {
            CancelIoEx(hBridge, &ov);
            CloseHandle(ov.hEvent);
            CloseHandle(hBridge);
            outError = "未找到 InitializeXamlDiagnosticsEx 导出";
            return false;
        }

        HRESULT lastHr = E_FAIL;
        bool connected = false;
        for (int i = 1; i <= 8; ++i)
        {
            std::wstring endpoint = L"VisualDiagConnection" + std::to_wstring(i);
            lastHr = pInit(endpoint.c_str(), explorerPid, nullptr, tapDllPath.c_str(), CLSID_ToneLuxTaskbarTap, nullptr);
            TapLog("HOST", "InitializeXamlDiagnosticsEx(%s, pid=%lu) hr=0x%08lX",
                WideToUtf8(endpoint).c_str(),
                static_cast<unsigned long>(explorerPid),
                static_cast<unsigned long>(lastHr));

            if (SUCCEEDED(lastHr))
            {
                if (connErr == ERROR_PIPE_CONNECTED)
                {
                    connected = true;
                }
                else
                {
                    DWORD waitRes = WaitForSingleObject(ov.hEvent, 1500);
                    if (waitRes == WAIT_OBJECT_0)
                    {
                        DWORD transferred = 0;
                        if (GetOverlappedResult(hBridge, &ov, &transferred, FALSE))
                        {
                            connected = true;
                        }
                    }
                    else
                    {
                        CancelIoEx(hBridge, &ov);
                    }
                }
                if (connected)
                {
                    break;
                }
                ResetEvent(ov.hEvent);
                ConnectNamedPipe(hBridge, &ov);
                connErr = GetLastError();
                if (connErr == ERROR_PIPE_CONNECTED)
                {
                    connected = true;
                    break;
                }
            }
        }

        CloseHandle(ov.hEvent);

        if (!connected)
        {
            CancelIoEx(hBridge, nullptr);
            CloseHandle(hBridge);
            char buf[128];
            snprintf(buf, sizeof(buf), "XAML 诊断注入未连接 (hr=0x%08lX)", static_cast<unsigned long>(lastHr));
            outError = buf;
            return false;
        }

        // Switch bridge pipe back to synchronous writes by reopening? No, overlapped handle can still WriteFile with null?
        // Actually FILE_FLAG_OVERLAPPED requires an OVERLAPPED struct for WriteFile reliably, so wrap writes cleanly below.
        {
            std::lock_guard<std::mutex> lock(state.mutex);
            if (state.bridgePipe != INVALID_HANDLE_VALUE)
            {
                CloseHandle(state.bridgePipe);
            }
            state.bridgePipe = hBridge;
            state.injectedExplorerPid = explorerPid;
        }

        TapLog("HOST", "Explorer PID %lu injected and bridge pipe connected", static_cast<unsigned long>(explorerPid));
        return true;
    }

    bool WriteBridgeOverlapped(HostState& state, const std::string& jsonLine)
    {
        std::lock_guard<std::mutex> lock(state.mutex);
        if (state.bridgePipe == INVALID_HANDLE_VALUE) return false;

        std::string payload = jsonLine;
        if (payload.empty() || payload.back() != '\n') payload.push_back('\n');

        OVERLAPPED ov{};
        ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        DWORD written = 0;
        BOOL ok = WriteFile(state.bridgePipe, payload.data(), static_cast<DWORD>(payload.size()), &written, &ov);
        if (!ok && GetLastError() == ERROR_IO_PENDING)
        {
            DWORD waitRes = WaitForSingleObject(ov.hEvent, 1500);
            if (waitRes == WAIT_OBJECT_0)
            {
                ok = GetOverlappedResult(state.bridgePipe, &ov, &written, FALSE);
            }
            else
            {
                CancelIoEx(state.bridgePipe, &ov);
                ok = FALSE;
            }
        }
        CloseHandle(ov.hEvent);
        return ok != FALSE;
    }

    void CloseBridge(HostState& state)
    {
        std::lock_guard<std::mutex> lock(state.mutex);
        if (state.bridgePipe != INVALID_HANDLE_VALUE)
        {
            CancelIoEx(state.bridgePipe, nullptr);
            CloseHandle(state.bridgePipe);
            state.bridgePipe = INVALID_HANDLE_VALUE;
        }
        state.injectedExplorerPid = 0;
    }

    void ReplaySavedStyles(HostState& state)
    {
        std::vector<std::string> cmds;
        {
            std::lock_guard<std::mutex> lock(state.mutex);
            for (const auto& kv : state.lastAppliedByHwnd)
            {
                cmds.push_back(kv.second);
            }
        }
        for (const auto& c : cmds)
        {
            WriteBridgeOverlapped(state, c);
        }
    }

    bool ParseArgs(DWORD& outParentPid, std::wstring& outPipeName)
    {
        int argc = 0;
        LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
        if (!argv) return false;

        for (int i = 1; i < argc; ++i)
        {
            std::wstring arg = argv[i];
            if (arg == L"--parent-pid" && i + 1 < argc)
            {
                outParentPid = static_cast<DWORD>(_wtoi64(argv[++i]));
            }
            else if (arg == L"--pipe" && i + 1 < argc)
            {
                outPipeName = argv[++i];
            }
        }

        LocalFree(argv);
        return !outPipeName.empty();
    }
}

int WINAPI wWinMain(HINSTANCE /*hInstance*/, HINSTANCE /*hPrevInstance*/, LPWSTR /*lpCmdLine*/, int /*nCmdShow*/)
{
    DWORD parentPid = 0;
    std::wstring pipeShortName;
    if (!ParseArgs(parentPid, pipeShortName))
    {
        TapLog("HOST", "ERROR: Missing --pipe argument");
        return 1;
    }

    HRESULT coHr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    (void)coHr;

    std::wstring fullHostPipeName = std::wstring(ToneLux::TaskbarTap::kHostPipePrefix) + pipeShortName;
    std::wstring tapDllPath = GetTapDllPath();
    TapLog("HOST", "Starting host parentPid=%lu pipe=%s dll=%s",
        static_cast<unsigned long>(parentPid),
        WideToUtf8(fullHostPipeName).c_str(),
        WideToUtf8(tapDllPath).c_str());

    // Create duplex named pipe for ToneLux.exe
    HANDLE hHostPipe = CreateNamedPipeW(
        fullHostPipeName.c_str(),
        PIPE_ACCESS_DUPLEX,
        PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
        1,
        16384,
        16384,
        0,
        nullptr);
    if (hHostPipe == INVALID_HANDLE_VALUE)
    {
        TapLog("HOST", "ERROR: CreateNamedPipeW failed err=%lu", GetLastError());
        CoUninitialize();
        return 2;
    }

    HostState state;

    // Watch parent process exit so we always restore the taskbar if ToneLux exits/crashes
    std::thread parentWatcher;
    if (parentPid != 0)
    {
        HANDLE hParent = OpenProcess(SYNCHRONIZE, FALSE, parentPid);
        if (hParent)
        {
            parentWatcher = std::thread([&state, hParent, hHostPipe]() {
                WaitForSingleObject(hParent, INFINITE);
                CloseHandle(hParent);
                TapLog("HOST", "Parent process exited -> restoring and exiting");
                state.shuttingDown.store(true, std::memory_order_release);
                WriteBridgeOverlapped(state, "{\"cmd\":\"restore_all\"}");
                Sleep(200);
                CancelIoEx(hHostPipe, nullptr);
                CloseBridge(state);
                ExitProcess(0);
            });
            parentWatcher.detach();
        }
    }

    // Wait for ToneLux.exe to connect
    BOOL hostConnected = ConnectNamedPipe(hHostPipe, nullptr) || GetLastError() == ERROR_PIPE_CONNECTED;
    if (!hostConnected)
    {
        TapLog("HOST", "ERROR: ConnectNamedPipe(host) failed err=%lu", GetLastError());
        CloseHandle(hHostPipe);
        CoUninitialize();
        return 3;
    }

    // Inject into current explorer.exe
    std::string injectError;
    DWORD explorerPid = GetExplorerPid();
    bool injected = InjectIntoExplorer(state, explorerPid, tapDllPath, injectError);
    if (!injected)
    {
        TapLog("HOST", "Initial injection failed: %s", injectError.c_str());
    }

    // Watch explorer.exe restart
    std::thread explorerWatcher([&state, tapDllPath]() {
        while (!state.shuttingDown.load(std::memory_order_acquire))
        {
            DWORD currentPid = 0;
            {
                std::lock_guard<std::mutex> lock(state.mutex);
                currentPid = state.injectedExplorerPid;
            }
            if (currentPid == 0)
            {
                Sleep(500);
                continue;
            }

            HANDLE hExp = OpenProcess(SYNCHRONIZE, FALSE, currentPid);
            if (!hExp)
            {
                Sleep(500);
                continue;
            }

            WaitForSingleObject(hExp, INFINITE);
            CloseHandle(hExp);
            if (state.shuttingDown.load(std::memory_order_acquire)) break;

            TapLog("HOST", "Explorer PID %lu exited -> waiting for restart", static_cast<unsigned long>(currentPid));
            CloseBridge(state);

            int retryCount = 0;
            for (int i = 0; i < 60 && !state.shuttingDown.load(std::memory_order_acquire); ++i)
            {
                Sleep(500);
                DWORD newPid = GetExplorerPid();
                if (newPid != 0 && newPid != currentPid)
                {
                    std::string err;
                    if (InjectIntoExplorer(state, newPid, tapDllPath, err))
                    {
                        ReplaySavedStyles(state);
                        break;
                    }

                    ++retryCount;
                    TapLog("HOST", "Re-injection after restart attempt %d failed: %s", retryCount, err.c_str());
                    if (retryCount >= 20)
                    {
                        break;
                    }
                }
            }
        }
    });

    // Main command loop reading JSON lines from ToneLux.exe
    std::string pending;
    char buffer[4096];
    while (!state.shuttingDown.load(std::memory_order_acquire))
    {
        DWORD bytesRead = 0;
        BOOL ok = ReadFile(hHostPipe, buffer, sizeof(buffer), &bytesRead, nullptr);
        if (!ok || bytesRead == 0)
        {
            break;
        }

        pending.append(buffer, bytesRead);
        size_t nl = 0;
        while ((nl = pending.find('\n')) != std::string::npos)
        {
            std::string line = pending.substr(0, nl);
            pending.erase(0, nl + 1);
            if (!line.empty() && line.back() == '\r') line.pop_back();
            if (line.empty()) continue;

            TaskbarStyleCommand cmd;
            if (!JsonLite::ParseCommand(line, cmd))
            {
                continue;
            }

            if (cmd.cmd == "ping")
            {
                if (injected)
                {
                    WriteBridgeOverlapped(state, "{\"cmd\":\"ping\"}");
                    WriteLine(hHostPipe, "{\"ok\":true}");
                }
                else
                {
                    std::string reply = "{\"ok\":false,\"error\":\"" + JsonLite::EscapeJson(injectError) + "\"}";
                    WriteLine(hHostPipe, reply);
                }
                continue;
            }

            if (cmd.cmd == "apply")
            {
                std::lock_guard<std::mutex> lock(state.mutex);
                state.restoredAll = false;
                state.lastAppliedByHwnd[cmd.hwnd] = line;
            }
            else if (cmd.cmd == "restore")
            {
                std::lock_guard<std::mutex> lock(state.mutex);
                state.lastAppliedByHwnd.erase(cmd.hwnd);
            }
            else if (cmd.cmd == "restore_all")
            {
                std::lock_guard<std::mutex> lock(state.mutex);
                state.restoredAll = true;
                state.lastAppliedByHwnd.clear();
            }

            WriteBridgeOverlapped(state, line);
        }
    }

    bool alreadyRestored = false;
    {
        std::lock_guard<std::mutex> lock(state.mutex);
        alreadyRestored = state.restoredAll;
    }

    TapLog("HOST", "Host pipe closed -> %s and exiting", alreadyRestored ? "already restored" : "restoring taskbars");
    state.shuttingDown.store(true, std::memory_order_release);
    if (!alreadyRestored)
    {
        WriteBridgeOverlapped(state, "{\"cmd\":\"restore_all\"}");
        Sleep(80);
    }
    else
    {
        Sleep(15);
    }
    CloseBridge(state);

    if (explorerWatcher.joinable())
    {
        explorerWatcher.detach();
    }

    CloseHandle(hHostPipe);
    CoUninitialize();
    return 0;
}
