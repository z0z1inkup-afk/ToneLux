using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace EarTrumpet.DataModel.TrayHide
{
    /// <summary>
    /// 托盘隐藏模块专用 Win32 P/Invoke 与辅助方法（独立声明，避免改动既有 Interop 类型）。
    /// </summary>
    internal static class TrayNativeMethods
    {
        public const int GWL_STYLE = -16;
        public const int GWL_EXSTYLE = -20;

        public const uint WS_POPUP = 0x80000000;
        public const int WS_EX_TOOLWINDOW = 0x00000080;
        public const int WS_EX_TOPMOST = 0x00000008;

        public const int SW_RESTORE = 9;
        public const int SW_SHOW = 5;
        public const int SW_SHOWNOACTIVATE = 4;

        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_ASYNCWINDOWPOS = 0x4000;

        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public static readonly IntPtr HWND_MESSAGE = new IntPtr(-3);

        public const uint SMTO_ABORTIFHUNG = 0x0002;
        public const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint PROCESS_VM_OPERATION = 0x0008;
        public const uint PROCESS_VM_READ = 0x0010;
        public const uint SYNCHRONIZE = 0x00100000;

        public const uint TOKEN_QUERY = 0x0008;
        public const int TokenElevation = 20;

        public const uint STILL_ACTIVE = 259;
        public const int ERROR_ACCESS_DENIED = 5;
        public const uint INFINITE = 0xFFFFFFFF;

        public const uint INPUT_MOUSE = 0;
        public const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        public const uint MOUSEEVENTF_RIGHTUP = 0x0010;

        public const uint WM_RBUTTONUP = 0x0205;
        public const uint WM_LBUTTONUP = 0x0202;
        public const uint WM_CONTEXTMENU = 0x007B;
        public const uint NIN_SELECT = 0x0400;

        public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        public const uint EVENT_SYSTEM_MENUSTART = 0x0004;
        public const uint EVENT_SYSTEM_MENUEND = 0x0005;
        public const uint EVENT_SYSTEM_MENUPOPUPSTART = 0x0006;
        public const uint EVENT_SYSTEM_MENUPOPUPEND = 0x0007;
        public const uint EVENT_OBJECT_SHOW = 0x8002;
        public const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
        public const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        public const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
        public const int OBJID_WINDOW = 0;

        public static readonly uint CurrentProcessId = InitCurrentProcessId();
        private static readonly ConcurrentDictionary<string, string> s_exeDescCache =
            new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static uint InitCurrentProcessId()
        {
            using (var proc = Process.GetCurrentProcess())
            {
                return (uint)proc.Id;
            }
        }

        public static long GetMonotonicMs()
        {
            return (long)((Stopwatch.GetTimestamp() * 1000.0) / Stopwatch.Frequency);
        }

        public static int ClampInt(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        public static bool ContainsIgnoreCase(string source, string value)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(value))
            {
                return false;
            }
            return source.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;

            public int Width => Right - Left;
            public int Height => Bottom - Top;

            public bool Contains(POINT pt, int inflate = 0)
            {
                return pt.X >= Left - inflate &&
                       pt.X <= Right + inflate &&
                       pt.Y >= Top - inflate &&
                       pt.Y <= Bottom + inflate;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct NOTIFYICONIDENTIFIER
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uID;
            public Guid guidItem;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT
        {
            public uint type;
            public MOUSEINPUT mi;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TOKEN_ELEVATION
        {
            public uint TokenIsElevated;
        }

        public struct WorkAndMonitorArea
        {
            public RECT WorkArea;
            public RECT MonitorArea;
        }

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        public delegate void WinEventDelegate(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr FindWindowW(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr FindWindowExW(IntPtr hWndParent, IntPtr hWndChildAfter, string lpszClass, string lpszWindow);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr SendMessageTimeoutW(
            IntPtr hWnd,
            uint msg,
            IntPtr wParam,
            IntPtr lParam,
            uint fuFlags,
            uint uTimeout,
            out IntPtr lpdwResult);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AllowSetForegroundWindow(uint dwProcessId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int x,
            int y,
            int cx,
            int cy,
            uint uFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextLengthW(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("user32.dll")]
        public static extern IntPtr SetWinEventHook(
            uint eventMin,
            uint eventMax,
            IntPtr hmodWinEventProc,
            WinEventDelegate lpfnWinEventProc,
            uint idProcess,
            uint idThread,
            uint dwFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool QueryFullProcessImageNameW(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWow64Process(IntPtr hProcess, [MarshalAs(UnmanagedType.Bool)] out bool wow64Process);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetTokenInformation(
            IntPtr tokenHandle,
            int tokenInformationClass,
            out TOKEN_ELEVATION tokenInformation,
            int tokenInformationLength,
            out int returnLength);

        [DllImport("shell32.dll")]
        public static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER identifier, out RECT iconLocation);

        [DllImport("ntdll.dll")]
        public static extern int NtWow64ReadVirtualMemory64(
            IntPtr processHandle,
            ulong baseAddress,
            byte[] buffer,
            ulong bufferLength,
            out ulong numberOfBytesRead);

        public static bool IsProcessAlive(uint pid)
        {
            if (pid == 0)
            {
                return false;
            }

            IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero)
            {
                return Marshal.GetLastWin32Error() == ERROR_ACCESS_DENIED;
            }

            try
            {
                uint exitCode;
                if (GetExitCodeProcess(hProc, out exitCode))
                {
                    return exitCode == STILL_ACTIVE;
                }
                return false;
            }
            finally
            {
                CloseHandle(hProc);
            }
        }

        public static bool IsCurrentProcessElevated()
        {
            try
            {
                using (var proc = Process.GetCurrentProcess())
                {
                    return CheckProcessElevated(proc.Handle);
                }
            }
            catch
            {
                return false;
            }
        }

        public static bool IsProcessElevatedOrInaccessible(uint pid)
        {
            if (pid == 0 || IsCurrentProcessElevated())
            {
                return false;
            }

            IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero)
            {
                return Marshal.GetLastWin32Error() == ERROR_ACCESS_DENIED;
            }

            try
            {
                return CheckProcessElevated(hProc);
            }
            finally
            {
                CloseHandle(hProc);
            }
        }

        private static bool CheckProcessElevated(IntPtr hProc)
        {
            IntPtr hToken;
            if (!OpenProcessToken(hProc, TOKEN_QUERY, out hToken) || hToken == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                TOKEN_ELEVATION elevation;
                int retLen;
                if (GetTokenInformation(
                    hToken,
                    TokenElevation,
                    out elevation,
                    Marshal.SizeOf(typeof(TOKEN_ELEVATION)),
                    out retLen))
                {
                    return elevation.TokenIsElevated != 0;
                }
                return false;
            }
            finally
            {
                CloseHandle(hToken);
            }
        }

        public static bool IsTargetWindowElevatedBlocked(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
            {
                return false;
            }

            uint pid;
            GetWindowThreadProcessId(hwnd, out pid);
            return IsProcessElevatedOrInaccessible(pid);
        }

        public static string GetProcessFullPath(uint pid)
        {
            if (pid == 0)
            {
                return null;
            }

            IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                if (QueryFullProcessImageNameW(hProc, 0, sb, ref size) && size > 0)
                {
                    return sb.ToString(0, size);
                }
                return null;
            }
            finally
            {
                CloseHandle(hProc);
            }
        }

        public static string GetProcessExeName(uint pid)
        {
            string full = GetProcessFullPath(pid);
            if (string.IsNullOrWhiteSpace(full))
            {
                return null;
            }

            try
            {
                return Path.GetFileNameWithoutExtension(full);
            }
            catch
            {
                return null;
            }
        }

        public static string GetExecutableFriendlyDescription(string exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath))
            {
                return null;
            }

            return s_exeDescCache.GetOrAdd(exePath, path =>
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        return null;
                    }

                    var info = FileVersionInfo.GetVersionInfo(path);
                    string desc = info.FileDescription != null ? info.FileDescription.Trim() : null;
                    if (string.IsNullOrWhiteSpace(desc) || IsGenericSystemProductName(desc))
                    {
                        desc = info.ProductName != null ? info.ProductName.Trim() : null;
                    }
                    if (string.IsNullOrWhiteSpace(desc) || IsGenericSystemProductName(desc))
                    {
                        return null;
                    }
                    if (desc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        desc = desc.Substring(0, desc.Length - 4).Trim();
                    }
                    return string.IsNullOrWhiteSpace(desc) ? null : desc;
                }
                catch
                {
                    return null;
                }
            });
        }

        private static bool IsGenericSystemProductName(string text)
        {
            return ContainsIgnoreCase(text, "Windows") &&
                   ContainsIgnoreCase(text, "Operating System");
        }

        private static string NormalizeCompactToken(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return new string(text.Where(c => !char.IsWhiteSpace(c) && c != '-' && c != '_').ToArray());
        }

        private static bool LooksLikeShortPureAppName(string title, string procName)
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return false;
            }

            string t = title.Trim();
            if (t.Length > 10 || t.Contains("...") || t.Contains(" - ") || t.Contains(" — ") ||
                t.Contains("\\") || t.Contains("/") || t.Contains(":"))
            {
                return false;
            }

            return !string.Equals(t, procName, StringComparison.OrdinalIgnoreCase) &&
                   t.Any(c => c > 127);
        }

        public static string ResolveAppFriendlyName(string processName, string exePath = null, string windowTitle = null)
        {
            string cleanProc = TrayHideSettings.CleanProcessName(processName);
            if (string.IsNullOrWhiteSpace(cleanProc))
            {
                return "未知应用";
            }

            string desc = GetExecutableFriendlyDescription(exePath);
            if (!string.IsNullOrWhiteSpace(desc))
            {
                if (string.Equals(NormalizeCompactToken(desc), NormalizeCompactToken(cleanProc), StringComparison.OrdinalIgnoreCase))
                {
                    if (LooksLikeShortPureAppName(windowTitle, cleanProc))
                    {
                        return windowTitle.Trim() + " (" + cleanProc + ")";
                    }
                    return desc;
                }
                return desc + " (" + cleanProc + ")";
            }

            if (LooksLikeShortPureAppName(windowTitle, cleanProc))
            {
                return windowTitle.Trim() + " (" + cleanProc + ")";
            }

            return cleanProc;
        }

        public static string GetWindowClass(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return string.Empty;
            var sb = new StringBuilder(256);
            int len = GetClassNameW(hwnd, sb, sb.Capacity);
            return len > 0 ? sb.ToString(0, len) : string.Empty;
        }

        public static string GetWindowTitle(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return string.Empty;
            int len = GetWindowTextLengthW(hwnd);
            if (len <= 0) return string.Empty;
            var sb = new StringBuilder(len + 2);
            int copied = GetWindowTextW(hwnd, sb, sb.Capacity);
            return copied > 0 ? sb.ToString(0, copied) : string.Empty;
        }

        public static WorkAndMonitorArea? GetWorkAreaFromPoint(POINT pt)
        {
            IntPtr hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
            if (hMon == IntPtr.Zero) return null;

            var mi = new MONITORINFO
            {
                cbSize = Marshal.SizeOf(typeof(MONITORINFO))
            };
            if (!GetMonitorInfoW(hMon, ref mi)) return null;

            return new WorkAndMonitorArea
            {
                WorkArea = mi.rcWork,
                MonitorArea = mi.rcMonitor
            };
        }

        public static bool IsSystemIgnoredClass(string cls)
        {
            if (string.IsNullOrEmpty(cls)) return true;
            return string.Equals(cls, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(cls, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(cls, "Progman", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(cls, "WorkerW", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(cls, "IME", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(cls, "MSCTFIME UI", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(cls, "tooltips_class32", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(cls, "#32768", StringComparison.Ordinal);
        }

        public static void BringWindowToFront(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
            {
                return;
            }

            try
            {
                uint targetPid;
                uint targetThread = GetWindowThreadProcessId(hwnd, out targetPid);
                AllowSetForegroundWindow(targetPid);

                IntPtr fg = GetForegroundWindow();
                uint fgPid;
                uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out fgPid) : 0;
                uint selfThread = GetCurrentThreadId();

                bool attachedFg = false;
                bool attachedTarget = false;
                try
                {
                    if (fgThread != 0 && fgThread != selfThread)
                    {
                        attachedFg = AttachThreadInput(selfThread, fgThread, true);
                    }
                    if (targetThread != 0 && targetThread != selfThread && targetThread != fgThread)
                    {
                        attachedTarget = AttachThreadInput(selfThread, targetThread, true);
                    }

                    BringWindowToTop(hwnd);
                    SetForegroundWindow(hwnd);
                }
                finally
                {
                    if (attachedTarget)
                    {
                        AttachThreadInput(selfThread, targetThread, false);
                    }
                    if (attachedFg)
                    {
                        AttachThreadInput(selfThread, fgThread, false);
                    }
                }
            }
            catch
            {
                try { SetForegroundWindow(hwnd); } catch { }
            }
        }
    }
}
