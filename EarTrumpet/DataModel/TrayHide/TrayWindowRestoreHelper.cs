using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace EarTrumpet.DataModel.TrayHide
{
    /// <summary>
    /// 独立托盘图标无损还原引擎与静默崩溃看门狗 CLI。
    /// 不依赖任何 UI 框架，确保主进程异常崩溃或被任务管理器强杀后仍可完整还原所有被隐藏托盘图标。
    /// </summary>
    public static class TrayWindowRestoreHelper
    {
        public const string WatchdogArg = "--tray-watchdog";

        private const uint TB_HIDEBUTTON = 0x0404;
        private const uint NIM_MODIFY = 0x00000001;
        private const uint NIF_STATE = 0x00000008;
        private const uint NIF_GUID = 0x00000020;
        private const uint NIS_HIDDEN = 0x00000001;

        private static int s_watchdogLaunched;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATAW
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szTip;
            public uint dwState;
            public uint dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string szInfo;
            public uint uTimeoutOrVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

        public static bool IsHandleOwnedBy(IntPtr hwnd, uint expectedPid, string expectedProcName)
        {
            if (hwnd == IntPtr.Zero || !TrayNativeMethods.IsWindow(hwnd))
            {
                return false;
            }

            uint actualPid;
            TrayNativeMethods.GetWindowThreadProcessId(hwnd, out actualPid);
            if (actualPid == 0)
            {
                return false;
            }

            if (expectedPid != 0 && actualPid == expectedPid)
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(expectedProcName))
            {
                string actualName = TrayNativeMethods.GetProcessExeName(actualPid);
                if (!string.IsNullOrWhiteSpace(actualName) &&
                    string.Equals(actualName, expectedProcName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool RestoreSingleTrayIcon(HiddenTrayIconRecord rec)
        {
            if (rec == null)
            {
                return true;
            }

            try
            {
                if (rec.ViaToolbar)
                {
                    IntPtr toolbar = new IntPtr(rec.ToolbarHwnd);
                    if (toolbar != IntPtr.Zero && TrayNativeMethods.IsWindow(toolbar))
                    {
                        IntPtr res;
                        TrayNativeMethods.SendMessageTimeoutW(
                            toolbar,
                            TB_HIDEBUTTON,
                            new IntPtr(rec.CommandId),
                            IntPtr.Zero,
                            TrayNativeMethods.SMTO_ABORTIFHUNG,
                            300,
                            out res);
                    }
                    return true;
                }

                IntPtr hwnd = new IntPtr(rec.Hwnd);
                Guid parsedGuid = Guid.Empty;
                if (!string.IsNullOrEmpty(rec.Guid))
                {
                    try { parsedGuid = new Guid(rec.Guid); }
                    catch { parsedGuid = Guid.Empty; }
                }

                if (!IsHandleOwnedBy(hwnd, rec.Pid, rec.ProcessName))
                {
                    if (parsedGuid != Guid.Empty)
                    {
                        SendShellNotifyIconUnhide(IntPtr.Zero, rec.UId, parsedGuid);
                    }
                    return true;
                }

                bool ok = SendShellNotifyIconUnhide(hwnd, rec.UId, parsedGuid);
                if (!ok && parsedGuid != Guid.Empty)
                {
                    SendShellNotifyIconUnhide(hwnd, rec.UId, Guid.Empty);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool SendShellNotifyIconUnhide(IntPtr hwnd, uint uid, Guid guidItem)
        {
            var nid = new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf(typeof(NOTIFYICONDATAW)),
                hWnd = hwnd,
                uID = uid,
                uFlags = guidItem != Guid.Empty ? (NIF_STATE | NIF_GUID) : NIF_STATE,
                dwState = 0u,
                dwStateMask = NIS_HIDDEN,
                guidItem = guidItem,
                szTip = string.Empty,
                szInfo = string.Empty,
                szInfoTitle = string.Empty
            };
            return Shell_NotifyIconW(NIM_MODIFY, ref nid);
        }

        public static int RestoreFromSnapshot(TrayRuntimeStateSnapshot snapshot)
        {
            if (snapshot == null || snapshot.TrayIcons == null || snapshot.TrayIcons.Count == 0)
            {
                return 0;
            }

            int restored = 0;
            foreach (var rec in snapshot.TrayIcons)
            {
                if (RestoreSingleTrayIcon(rec))
                {
                    restored++;
                }
            }
            return restored;
        }

        public static int RestoreFromDiskSnapshot(string stateFilePath = null)
        {
            var snapshot = TrayRuntimeStateStore.TryLoad(stateFilePath);
            if (snapshot == null)
            {
                return 0;
            }

            int count = RestoreFromSnapshot(snapshot);
            TrayRuntimeStateStore.Clear(stateFilePath);
            if (count > 0)
            {
                TrayRuntimeStateStore.AppendRecoveryLog(
                    string.Format("已从快照还原 {0} 个托盘图标 (原宿主 PID={1})", count, snapshot.HostPid));
            }
            return count;
        }

        /// <summary>
        /// 主程序启动时检测是否存在上一次异常退出残留的隐藏快照，若原宿主已退出则立即无损还原。
        /// </summary>
        public static void TryRecoverStaleSnapshotOnStartup()
        {
            try
            {
                var snapshot = TrayRuntimeStateStore.TryLoad();
                if (snapshot == null)
                {
                    return;
                }

                if (snapshot.HostPid != 0 &&
                    snapshot.HostPid != TrayNativeMethods.CurrentProcessId &&
                    TrayNativeMethods.IsProcessAlive(snapshot.HostPid))
                {
                    return;
                }

                int count = RestoreFromSnapshot(snapshot);
                TrayRuntimeStateStore.Clear();
                if (count > 0)
                {
                    TrayRuntimeStateStore.AppendRecoveryLog(
                        string.Format("启动自愈：检测到上次异常退出残留，已还原 {0} 个托盘图标 (原宿主 PID={1})", count, snapshot.HostPid));
                }
            }
            catch
            {
                // 启动自愈失败不阻断主程序启动
            }
        }

        /// <summary>
        /// 仅在存在被隐藏图标时按需拉起静默看门狗子进程，监听当前进程退出并防崩溃残留。
        /// </summary>
        public static void EnsureWatchdogRunning(string stateFilePath)
        {
            if (Interlocked.CompareExchange(ref s_watchdogLaunched, 1, 0) != 0)
            {
                return;
            }

            try
            {
                string exePath = Assembly.GetEntryAssembly()?.Location;
                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                {
                    Interlocked.Exchange(ref s_watchdogLaunched, 0);
                    return;
                }

                uint selfPid = TrayNativeMethods.CurrentProcessId;
                string mutexName = string.Format("Local\\ToneLux_TrayWatchdog_{0}", selfPid);
                bool createdNew;
                using (var probe = new Mutex(false, mutexName, out createdNew))
                {
                    if (!createdNew)
                    {
                        return;
                    }
                }

                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = string.Format("{0} {1} \"{2}\"", WatchdogArg, selfPid, stateFilePath),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                var proc = Process.Start(psi);
                if (proc != null)
                {
                    proc.Dispose();
                }
            }
            catch
            {
                Interlocked.Exchange(ref s_watchdogLaunched, 0);
            }
        }

        /// <summary>
        /// 在 App.OnAppStartup 最顶部（早于单实例 Mutex）调用，处理静默看门狗模式。
        /// </summary>
        public static bool TryHandleWatchdogCli(string[] args, out int exitCode)
        {
            exitCode = 0;
            if (args == null || args.Length < 3)
            {
                return false;
            }

            if (!string.Equals(args[0], WatchdogArg, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            uint parentPid;
            if (!uint.TryParse(args[1], out parentPid) || parentPid == 0)
            {
                exitCode = 1;
                return true;
            }

            string statePath = args[2];
            string mutexName = string.Format("Local\\ToneLux_TrayWatchdog_{0}", parentPid);
            bool createdNew;
            using (var guard = new Mutex(true, mutexName, out createdNew))
            {
                if (!createdNew)
                {
                    exitCode = 0;
                    return true;
                }

                IntPtr hParent = TrayNativeMethods.OpenProcess(TrayNativeMethods.SYNCHRONIZE, false, parentPid);
                if (hParent != IntPtr.Zero)
                {
                    try
                    {
                        TrayNativeMethods.WaitForSingleObject(hParent, TrayNativeMethods.INFINITE);
                    }
                    finally
                    {
                        TrayNativeMethods.CloseHandle(hParent);
                    }
                }

                // 稍等片刻，避免正常退出时与主进程同步清理文件竞态
                Thread.Sleep(150);

                var snapshot = TrayRuntimeStateStore.TryLoad(statePath);
                if (snapshot != null && snapshot.HostPid == parentPid && snapshot.TrayIcons != null && snapshot.TrayIcons.Count > 0)
                {
                    int restored = RestoreFromSnapshot(snapshot);
                    TrayRuntimeStateStore.Clear(statePath);
                    TrayRuntimeStateStore.AppendRecoveryLog(
                        string.Format("看门狗兜底：父进程 PID={0} 异常退出，已自动还原 {1} 个托盘图标", parentPid, restored));
                }
            }

            exitCode = 0;
            return true;
        }
    }
}
