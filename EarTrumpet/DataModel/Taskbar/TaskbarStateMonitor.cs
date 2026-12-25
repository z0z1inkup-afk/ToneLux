using EarTrumpet.Interop;
using EarTrumpet.Interop.Helpers;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace EarTrumpet.DataModel.Taskbar
{
    public sealed class TaskbarEvaluationResult
    {
        public TaskbarDynamicState State { get; set; }
        public TaskbarRuleConfig Rule { get; set; }
    }

    public sealed class TaskbarStateMonitor : IDisposable
    {
        private static readonly bool s_isWindows11 = TaskbarComposition.GetOsBuildNumber() >= 22000;

        private readonly List<IntPtr> _hooks = new List<IntPtr>();
        private readonly TaskbarComposition.WinEventDelegate _winEventProc;
        private readonly DispatcherTimer _debounceTimer;
        private readonly DispatcherTimer _taskbarCreatedTimer;
        private readonly DispatcherTimer _displayChangedTimer;

        private Win32Window _messageWindow;
        private bool _isRunning;
        private bool _disposed;

        public event Action ShellTransitionDetected;
        public event Action StateInvalidated;
        public event Action TaskbarRecreated;
        public event Action DisplayChanged;

        public TaskbarStateMonitor()
        {
            _winEventProc = OnWinEvent;

            _debounceTimer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };
            _debounceTimer.Tick += (_, __) =>
            {
                _debounceTimer.Stop();
                if (_isRunning && !_disposed)
                {
                    StateInvalidated?.Invoke();
                }
            };

            _taskbarCreatedTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(800)
            };
            _taskbarCreatedTimer.Tick += (_, __) =>
            {
                _taskbarCreatedTimer.Stop();
                if (_isRunning && !_disposed)
                {
                    TaskbarRecreated?.Invoke();
                }
            };

            _displayChangedTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };
            _displayChangedTimer.Tick += (_, __) =>
            {
                _displayChangedTimer.Stop();
                if (_isRunning && !_disposed)
                {
                    DisplayChanged?.Invoke();
                }
            };
        }

        public void Start()
        {
            if (_disposed || _isRunning) return;
            _isRunning = true;

            InstallHook(TaskbarComposition.EVENT_SYSTEM_FOREGROUND, TaskbarComposition.EVENT_SYSTEM_FOREGROUND);
            InstallHook(TaskbarComposition.EVENT_SYSTEM_CAPTURESTART, TaskbarComposition.EVENT_SYSTEM_CAPTUREEND);
            InstallHook(TaskbarComposition.EVENT_SYSTEM_MINIMIZESTART, TaskbarComposition.EVENT_SYSTEM_MINIMIZEEND);
            InstallHook(TaskbarComposition.EVENT_OBJECT_CREATE, TaskbarComposition.EVENT_OBJECT_LOCATIONCHANGE);
            InstallHook(TaskbarComposition.EVENT_OBJECT_CLOAKED, TaskbarComposition.EVENT_OBJECT_UNCLOAKED);

            _messageWindow = new Win32Window();
            _messageWindow.Initialize(WndProc);

            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        }

        public void Stop()
        {
            if (!_isRunning) return;
            _isRunning = false;

            _debounceTimer.Stop();
            _taskbarCreatedTimer.Stop();
            _displayChangedTimer.Stop();

            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;

            foreach (var hook in _hooks)
            {
                if (hook != IntPtr.Zero)
                {
                    TaskbarComposition.UnhookWinEvent(hook);
                }
            }
            _hooks.Clear();

            if (_messageWindow != null)
            {
                _messageWindow.Dispose();
                _messageWindow = null;
            }
        }

        private void InstallHook(uint eventMin, uint eventMax)
        {
            IntPtr hook = TaskbarComposition.SetWinEventHook(
                eventMin,
                eventMax,
                IntPtr.Zero,
                _winEventProc,
                0,
                0,
                TaskbarComposition.WINEVENT_OUTOFCONTEXT | TaskbarComposition.WINEVENT_SKIPOWNPROCESS);

            if (hook != IntPtr.Zero)
            {
                _hooks.Add(hook);
            }
        }

        private void OnWinEvent(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime)
        {
            if (!_isRunning || _disposed) return;

            if (eventType == TaskbarComposition.EVENT_OBJECT_LOCATIONCHANGE && idObject != TaskbarComposition.OBJID_WINDOW)
            {
                return;
            }

            if (idObject != TaskbarComposition.OBJID_WINDOW &&
                eventType != TaskbarComposition.EVENT_SYSTEM_FOREGROUND &&
                eventType != TaskbarComposition.EVENT_SYSTEM_CAPTURESTART &&
                eventType != TaskbarComposition.EVENT_SYSTEM_CAPTUREEND &&
                eventType != TaskbarComposition.EVENT_SYSTEM_MINIMIZESTART &&
                eventType != TaskbarComposition.EVENT_SYSTEM_MINIMIZEEND)
            {
                return;
            }

            if (eventType == TaskbarComposition.EVENT_SYSTEM_FOREGROUND ||
                eventType == TaskbarComposition.EVENT_SYSTEM_CAPTURESTART ||
                eventType == TaskbarComposition.EVENT_SYSTEM_CAPTUREEND ||
                eventType == TaskbarComposition.EVENT_OBJECT_UNCLOAKED ||
                eventType == TaskbarComposition.EVENT_OBJECT_CLOAKED ||
                eventType == TaskbarComposition.EVENT_OBJECT_SHOW ||
                eventType == TaskbarComposition.EVENT_OBJECT_HIDE ||
                eventType == TaskbarComposition.EVENT_SYSTEM_MINIMIZESTART ||
                eventType == TaskbarComposition.EVENT_SYSTEM_MINIMIZEEND)
            {
                ShellTransitionDetected?.Invoke();
            }

            ScheduleDebounce();
        }

        private void WndProc(System.Windows.Forms.Message msg)
        {
            if (!_isRunning || _disposed) return;

            if (msg.Msg == Shell32.WM_TASKBARCREATED)
            {
                _taskbarCreatedTimer.Stop();
                _taskbarCreatedTimer.Start();
            }
            else if (msg.Msg == TaskbarComposition.WM_POWERBROADCAST)
            {
                int wParam = msg.WParam.ToInt32();
                if (wParam == TaskbarComposition.PBT_APMPOWERSTATUSCHANGE ||
                    wParam == TaskbarComposition.PBT_POWERSETTINGCHANGE)
                {
                    ScheduleDebounce();
                }
            }
        }

        private void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            if (!_isRunning || _disposed) return;
            _displayChangedTimer.Stop();
            _displayChangedTimer.Start();
        }

        private void ScheduleDebounce()
        {
            _debounceTimer.Stop();
            _debounceTimer.Start();
        }

        public Dictionary<IntPtr, TaskbarEvaluationResult> Evaluate(
            TaskbarTransparencySettings settings,
            IReadOnlyList<TaskbarWindowInfo> taskbars)
        {
            var results = new Dictionary<IntPtr, TaskbarEvaluationResult>();
            if (settings == null || taskbars == null || taskbars.Count == 0)
            {
                return results;
            }

            bool isBatterySaver = settings.BatterySaver.Enabled && TaskbarComposition.IsBatterySaverEnabled();

            IntPtr fgHwnd = TaskbarComposition.GetForegroundWindow();
            string fgProcess = string.Empty;
            string fgClass = string.Empty;
            if (fgHwnd != IntPtr.Zero && TaskbarComposition.IsWindowVisible(fgHwnd) && !TaskbarComposition.IsWindowCloaked(fgHwnd))
            {
                TaskbarComposition.GetWindowThreadProcessId(fgHwnd, out uint fgPid);
                fgProcess = TaskbarComposition.TryGetProcessName(fgPid);
                fgClass = TaskbarComposition.GetWindowClassName(fgHwnd);
            }

            bool isTaskViewOpened = settings.TaskViewOpened.Enabled && IsTrueTaskViewWindow(fgHwnd, fgClass);

            bool isSearchOpened = settings.SearchOpened.Enabled &&
                (string.Equals(fgProcess, "SearchHost", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(fgProcess, "SearchApp", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(fgProcess, "SearchUI", StringComparison.OrdinalIgnoreCase));

            bool isStartOpened = settings.StartOpened.Enabled &&
                (string.Equals(fgProcess, "StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                 (!s_isWindows11 && string.Equals(fgProcess, "ShellExperienceHost", StringComparison.OrdinalIgnoreCase)));

            IntPtr fgMonitor = fgHwnd != IntPtr.Zero
                ? TaskbarComposition.MonitorFromWindow(fgHwnd, TaskbarComposition.MONITOR_DEFAULTTONEAREST)
                : IntPtr.Zero;

            var visibleMonitors = new HashSet<IntPtr>();
            var maximizedMonitors = new HashSet<IntPtr>();

            if (settings.VisibleWindow.Enabled || settings.MaximizedWindow.Enabled)
            {
                ScanMonitorWindows(settings, visibleMonitors, maximizedMonitors);
            }

            bool anyVisible = visibleMonitors.Count > 0;
            bool anyMaximized = maximizedMonitors.Count > 0;

            foreach (var tb in taskbars)
            {
                TaskbarDynamicState hitState = TaskbarDynamicState.Desktop;
                bool matchFgMonitor = !settings.PerMonitorEvaluation || fgMonitor == IntPtr.Zero || fgMonitor == tb.HMonitor;

                if (isBatterySaver)
                {
                    hitState = TaskbarDynamicState.BatterySaver;
                }
                else if (isTaskViewOpened)
                {
                    hitState = TaskbarDynamicState.TaskViewOpened;
                }
                else if (isSearchOpened && matchFgMonitor)
                {
                    hitState = TaskbarDynamicState.SearchOpened;
                }
                else if (isStartOpened && matchFgMonitor)
                {
                    hitState = TaskbarDynamicState.StartOpened;
                }
                else
                {
                    bool hasMax = settings.PerMonitorEvaluation
                        ? maximizedMonitors.Contains(tb.HMonitor)
                        : anyMaximized;
                    bool hasVis = settings.PerMonitorEvaluation
                        ? visibleMonitors.Contains(tb.HMonitor)
                        : anyVisible;

                    if (settings.MaximizedWindow.Enabled && hasMax)
                    {
                        hitState = TaskbarDynamicState.MaximizedWindow;
                    }
                    else if (settings.VisibleWindow.Enabled && hasVis)
                    {
                        hitState = TaskbarDynamicState.VisibleWindow;
                    }
                }

                results[tb.Hwnd] = new TaskbarEvaluationResult
                {
                    State = hitState,
                    Rule = settings.GetRule(hitState)
                };
            }

            return results;
        }

        private static bool IsTrueTaskViewWindow(IntPtr fgHwnd, string fgClass)
        {
            if (fgHwnd == IntPtr.Zero)
            {
                return false;
            }

            if (!string.Equals(fgClass, "XamlExplorerHostIslandWindow", StringComparison.Ordinal) &&
                !string.Equals(fgClass, "MultitaskingViewFrame", StringComparison.Ordinal))
            {
                return false;
            }

            // Win11 的托盘溢出框、现代右键菜单与缩略图预览同样使用 XamlExplorerHostIslandWindow，
            // 仅当窗口几乎铺满所在显示器时才认定为真正的 Win+Tab 任务视图。
            if (!User32.GetWindowRect(fgHwnd, out var rect))
            {
                return false;
            }

            IntPtr hMon = TaskbarComposition.MonitorFromWindow(fgHwnd, TaskbarComposition.MONITOR_DEFAULTTONEAREST);
            if (hMon == IntPtr.Zero)
            {
                return false;
            }

            var monInfo = new DisplayConfig.MONITORINFOEX
            {
                cbSize = Marshal.SizeOf(typeof(DisplayConfig.MONITORINFOEX))
            };
            if (!TaskbarComposition.GetMonitorInfoW(hMon, ref monInfo))
            {
                return false;
            }

            int monWidth = monInfo.rcMonitor.Right - monInfo.rcMonitor.Left;
            int monHeight = monInfo.rcMonitor.Bottom - monInfo.rcMonitor.Top;
            int winWidth = rect.Right - rect.Left;
            int winHeight = rect.Bottom - rect.Top;
            if (monWidth <= 0 || monHeight <= 0)
            {
                return false;
            }

            return winWidth >= monWidth * 0.95 &&
                   winHeight >= monHeight * 0.95 &&
                   Math.Abs(rect.Left - monInfo.rcMonitor.Left) <= 16 &&
                   Math.Abs(rect.Top - monInfo.rcMonitor.Top) <= 16;
        }

        private static void ScanMonitorWindows(
            TaskbarTransparencySettings settings,
            HashSet<IntPtr> visibleMonitors,
            HashSet<IntPtr> maximizedMonitors)
        {
            var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ToneLux" };
            if (settings.IgnoredProcessNames != null)
            {
                foreach (var name in settings.IgnoredProcessNames)
                {
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        ignored.Add(name.Trim());
                    }
                }
            }

            int currentPid = Process.GetCurrentProcess().Id;
            bool hasCustomIgnored = ignored.Count > 1 || (ignored.Count == 1 && !ignored.Contains("ToneLux"));
            var pidNameCache = hasCustomIgnored ? new Dictionary<uint, string>() : null;

            TaskbarComposition.EnumWindows((hWnd, _) =>
            {
                if (!TaskbarComposition.IsWindowVisible(hWnd) || TaskbarComposition.IsIconic(hWnd))
                {
                    return true;
                }

                if (TaskbarComposition.IsWindowCloaked(hWnd))
                {
                    return true;
                }

                int exStyle = TaskbarComposition.GetWindowLong(hWnd, TaskbarComposition.GWL_EXSTYLE);
                if ((exStyle & TaskbarComposition.WS_EX_TOOLWINDOW) != 0 ||
                    (exStyle & TaskbarComposition.WS_EX_NOACTIVATE) != 0)
                {
                    return true;
                }

                if (TaskbarComposition.GetWindow(hWnd, TaskbarComposition.GW_OWNER) != IntPtr.Zero)
                {
                    return true;
                }

                if (!User32.GetWindowRect(hWnd, out var rect))
                {
                    return true;
                }

                int width = rect.Right - rect.Left;
                int height = rect.Bottom - rect.Top;
                if (width < 10 || height < 10)
                {
                    return true;
                }

                string cls = TaskbarComposition.GetWindowClassName(hWnd);
                if (string.Equals(cls, "Progman", StringComparison.Ordinal) ||
                    string.Equals(cls, "WorkerW", StringComparison.Ordinal) ||
                    string.Equals(cls, "Shell_TrayWnd", StringComparison.Ordinal) ||
                    string.Equals(cls, "Shell_SecondaryTrayWnd", StringComparison.Ordinal) ||
                    string.Equals(cls, "Windows.UI.Core.CoreWindow", StringComparison.Ordinal))
                {
                    return true;
                }

                TaskbarComposition.GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid == currentPid)
                {
                    return true;
                }

                if (hasCustomIgnored)
                {
                    if (!pidNameCache.TryGetValue(pid, out string procName))
                    {
                        procName = TaskbarComposition.TryGetProcessName(pid) ?? string.Empty;
                        pidNameCache[pid] = procName;
                    }
                    if (!string.IsNullOrEmpty(procName) && ignored.Contains(procName))
                    {
                        return true;
                    }
                }

                IntPtr hMon = TaskbarComposition.MonitorFromWindow(hWnd, TaskbarComposition.MONITOR_DEFAULTTONEAREST);
                if (hMon == IntPtr.Zero)
                {
                    return true;
                }

                // Skip borderless fullscreen windows covering the entire monitor bounds to avoid flickering behind games/videos.
                var monInfo = new DisplayConfig.MONITORINFOEX
                {
                    cbSize = Marshal.SizeOf(typeof(DisplayConfig.MONITORINFOEX))
                };
                if (TaskbarComposition.GetMonitorInfoW(hMon, ref monInfo))
                {
                    if (rect.Left <= monInfo.rcMonitor.Left &&
                        rect.Top <= monInfo.rcMonitor.Top &&
                        rect.Right >= monInfo.rcMonitor.Right &&
                        rect.Bottom >= monInfo.rcMonitor.Bottom &&
                        !TaskbarComposition.IsZoomed(hWnd))
                    {
                        return true;
                    }
                }

                visibleMonitors.Add(hMon);
                if (TaskbarComposition.IsZoomed(hWnd))
                {
                    maximizedMonitors.Add(hMon);
                }

                return true;
            }, IntPtr.Zero);
        }

        public void Dispose()
        {
            if (_disposed) return;
            Stop();
            _disposed = true;
        }
    }
}
