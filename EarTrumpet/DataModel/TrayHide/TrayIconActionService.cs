using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace EarTrumpet.DataModel.TrayHide
{
    /// <summary>
    /// 统一处理「二级托盘收纳面板」的图标点击交互：
    /// - 左键：直唤主窗口 / Win10 回调唤起 / 未运行软件补启；
    /// - 右键：Win10 原地消息转发 + 菜单防越界钳位 / Win11 UIA 定位代点 + 关闭 300ms 自动收回 / 溢出区 5s 兜底收回；
    /// - 中键 / Shift+右键：弹出快捷管理菜单。
    /// </summary>
    public sealed class TrayIconActionService : IDisposable
    {
        private readonly Dispatcher _dispatcher;
        private readonly Action<string> _removeProcessFromHideList;
        private readonly Func<bool> _isExiting;
        private readonly List<PendingAutoRehide> _pendingRehides = new List<PendingAutoRehide>();
        private readonly DispatcherTimer _fallbackWatchTimer;

        private TrayNativeMethods.WinEventDelegate _win11MenuHookDelegate;
        private IntPtr _win11MenuHook;
        private IntPtr _win11FgHook;
        private SecondaryTrayItem _win11HookItem;
        private long _win11HookStartTick;
        private bool _win11SawMenu;
        private DispatcherTimer _win11RehideDelayTimer;
        private DispatcherTimer _win11SafetyTimeoutTimer;

        private uint _menuClampTargetPid;
        private IntPtr _menuClampTargetMainHwnd;
        private IntPtr _menuClampTargetOwnerHwnd;
        private TrayNativeMethods.RECT _menuClampWorkArea;
        private TrayNativeMethods.WinEventDelegate _menuClampHookDelegate;
        private IntPtr _menuClampShowHook;
        private IntPtr _menuClampLocHook;
        private IntPtr _menuClampPopupHook;
        private DispatcherTimer _menuClampTimeoutTimer;
        private DispatcherTimer _menuClampEndDelayTimer;
        private bool _menuClampSawMenu;
        private long _menuClampStartTick;
        private int _menuClampSessionId;
        private readonly Dictionary<IntPtr, PointInt> _clampedMenuPositions = new Dictionary<IntPtr, PointInt>();

        private struct PointInt
        {
            public int X;
            public int Y;

            public PointInt(int x, int y)
            {
                X = x;
                Y = y;
            }
        }

        private sealed class PendingAutoRehide
        {
            public SecondaryTrayItem Item;
            public long LastActiveTick;
        }

        public TrayIconActionService(
            Dispatcher dispatcher,
            Action<string> removeProcessFromHideList,
            Func<bool> isExiting)
        {
            _dispatcher = dispatcher ?? throw new ArgumentNullException("dispatcher");
            _removeProcessFromHideList = removeProcessFromHideList;
            _isExiting = isExiting ?? (() => false);

            _fallbackWatchTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };
            _fallbackWatchTimer.Tick += OnFallbackWatchTick;
        }

        public void ExecuteLeftClick(SecondaryTrayItem item, Action closeFlyout = null)
        {
            if (item == null) return;
            if (closeFlyout != null) closeFlyout();

            if (!item.IsRunning)
            {
                LaunchApplication(item.ExePath, item.DisplayName);
                return;
            }

            IntPtr targetHwnd = FindProcessMainWindow(item.Pid, item.ProcessName);
            if (targetHwnd != IntPtr.Zero)
            {
                if (TrayNativeMethods.IsIconic(targetHwnd))
                {
                    TrayNativeMethods.ShowWindow(targetHwnd, TrayNativeMethods.SW_RESTORE);
                }
                else if (!TrayNativeMethods.IsWindowVisible(targetHwnd))
                {
                    TrayNativeMethods.ShowWindow(targetHwnd, TrayNativeMethods.SW_SHOW);
                }
                TrayNativeMethods.BringWindowToFront(targetHwnd);
                return;
            }

            if (!SystemTrayManager.IsWin11Mode &&
                item.OwnerHwnd != IntPtr.Zero &&
                TrayNativeMethods.IsWindow(item.OwnerHwnd) &&
                item.CallbackMessage != 0)
            {
                TrayNativeMethods.AllowSetForegroundWindow(item.Pid);
                if (item.IconVersion >= 4)
                {
                    TrayNativeMethods.POINT pt;
                    TrayNativeMethods.GetCursorPos(out pt);
                    TrayNativeMethods.PostMessageW(
                        item.OwnerHwnd,
                        item.CallbackMessage,
                        MakeLParam(pt.X, pt.Y),
                        MakeLParam((int)TrayNativeMethods.NIN_SELECT, unchecked((int)item.UId)));
                }
                else
                {
                    TrayNativeMethods.PostMessageW(
                        item.OwnerHwnd,
                        item.CallbackMessage,
                        new IntPtr(unchecked((int)item.UId)),
                        new IntPtr(unchecked((int)TrayNativeMethods.WM_LBUTTONUP)));
                }
                return;
            }

            if (!string.IsNullOrWhiteSpace(item.ExePath) && File.Exists(item.ExePath))
            {
                LaunchApplication(item.ExePath, item.DisplayName);
            }
        }

        public async Task ExecuteRightClickAsync(SecondaryTrayItem item, int screenX, int screenY, Action closeFlyout = null)
        {
            var screenCursor = new TrayNativeMethods.POINT { X = screenX, Y = screenY };
            if (item == null) return;
            if (!item.IsRunning)
            {
                ExecuteLeftClick(item, closeFlyout);
                return;
            }

            if (closeFlyout != null) closeFlyout();

            // 分支 A：Windows 10 原地零延迟消息转发
            if (!SystemTrayManager.IsWin11Mode)
            {
                StartMenuPositionClamp(item, screenCursor);
                if (TryForwardWin10ContextMenu(item, screenCursor))
                {
                    return;
                }

                StopMenuPositionClamp();
                StartFallbackTempRelease(item);
                return;
            }

            // 分支 B：Windows 11 22H2+（单图标瞬时放出 -> UIA 定位 -> SendInput 右键 -> 菜单关闭 300ms 自动收回）
            if (!SystemTrayManager.TemporarilyReleaseSingleIcon(item))
            {
                return;
            }

            TrayNativeMethods.POINT iconPt = default(TrayNativeMethods.POINT);
            bool foundVisible = false;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                await Task.Delay(30);
                if (_isExiting()) return;
                if (Win11TrayEnumerator.TryFindVisibleTrayIconPoint(item.ProcessName, item.Tooltip, out iconPt))
                {
                    foundVisible = true;
                    break;
                }
            }

            if (!foundVisible)
            {
                // 分支 C：图标位于 ^ 溢出区，保持单图标临时放出并在离开任务栏 5 秒后自动收回
                StartFallbackTempRelease(item);
                return;
            }

            var prevHookItem = _win11HookItem;
            CleanupWin11Hook();
            if (prevHookItem != null &&
                (prevHookItem.OwnerHwnd != item.OwnerHwnd || prevHookItem.UId != item.UId))
            {
                SystemTrayManager.RehideSingleIcon(prevHookItem);
            }
            _win11HookItem = item;
            _win11HookStartTick = TrayNativeMethods.GetMonotonicMs();
            _win11SawMenu = false;

            InstallWin11MenuCloseHook();
            TrayNativeMethods.SetCursorPos(iconPt.X, iconPt.Y);
            StartMenuPositionClamp(item, iconPt);
            SendRightClickInput();
        }

        public System.Windows.Controls.ContextMenu BuildMiddleClickMenu(SecondaryTrayItem item, Action closeFlyout = null)
        {
            var menu = new System.Windows.Controls.ContextMenu();
            if (item == null) return menu;

            if (item.IsRunning)
            {
                var miOpen = new MenuItem { Header = "打开主窗口" };
                miOpen.Click += (s, e) => ExecuteLeftClick(item, closeFlyout);
                menu.Items.Add(miOpen);

                if (item.IsTemporarilyReleased)
                {
                    var miRehide = new MenuItem { Header = "立即重新隐藏" };
                    miRehide.Click += (s, e) =>
                    {
                        SystemTrayManager.RehideSingleIcon(item);
                        RemoveFallbackRehide(item);
                    };
                    menu.Items.Add(miRehide);
                }
                else
                {
                    var miTempRelease = new MenuItem { Header = "临时放回系统托盘（5 秒后收回）" };
                    miTempRelease.Click += (s, e) =>
                    {
                        if (closeFlyout != null) closeFlyout();
                        StartFallbackTempRelease(item);
                    };
                    menu.Items.Add(miTempRelease);
                }
            }
            else
            {
                var miLaunch = new MenuItem { Header = "启动此软件" };
                miLaunch.Click += (s, e) => ExecuteLeftClick(item, closeFlyout);
                menu.Items.Add(miLaunch);
            }

            var miRemove = new MenuItem { Header = "移出隐藏列表（永久恢复）" };
            miRemove.Click += (s, e) =>
            {
                if (closeFlyout != null) closeFlyout();
                if (_removeProcessFromHideList != null)
                {
                    _removeProcessFromHideList(item.ProcessName);
                }
            };
            menu.Items.Add(miRemove);

            if (item.IsRunning && item.Pid != 0)
            {
                menu.Items.Add(new Separator());
                var miKill = new MenuItem { Header = "结束进程" };
                miKill.Click += (s, e) =>
                {
                    if (closeFlyout != null) closeFlyout();
                    TryTerminateProcess(item.Pid);
                };
                menu.Items.Add(miKill);
            }

            return menu;
        }

        private static bool TryForwardWin10ContextMenu(SecondaryTrayItem item, TrayNativeMethods.POINT screenCursor)
        {
            if (item.OwnerHwnd == IntPtr.Zero || !TrayNativeMethods.IsWindow(item.OwnerHwnd) || item.CallbackMessage == 0)
            {
                return false;
            }

            TrayNativeMethods.AllowSetForegroundWindow(item.Pid);
            TrayNativeMethods.SetForegroundWindow(item.OwnerHwnd);

            if (item.IconVersion >= 4)
            {
                return TrayNativeMethods.PostMessageW(
                    item.OwnerHwnd,
                    item.CallbackMessage,
                    MakeLParam(screenCursor.X, screenCursor.Y),
                    MakeLParam((int)TrayNativeMethods.WM_CONTEXTMENU, unchecked((int)item.UId)));
            }

            return TrayNativeMethods.PostMessageW(
                item.OwnerHwnd,
                item.CallbackMessage,
                new IntPtr(unchecked((int)item.UId)),
                new IntPtr(unchecked((int)TrayNativeMethods.WM_RBUTTONUP)));
        }

        private void StartFallbackTempRelease(SecondaryTrayItem item)
        {
            SystemTrayManager.TemporarilyReleaseSingleIcon(item);

            long now = TrayNativeMethods.GetMonotonicMs();
            var existing = _pendingRehides.FirstOrDefault(p =>
                p.Item.OwnerHwnd == item.OwnerHwnd && p.Item.UId == item.UId);
            if (existing != null)
            {
                existing.LastActiveTick = now;
            }
            else
            {
                _pendingRehides.Add(new PendingAutoRehide { Item = item, LastActiveTick = now });
            }

            if (!_fallbackWatchTimer.IsEnabled)
            {
                _fallbackWatchTimer.Start();
            }
        }

        private void RemoveFallbackRehide(SecondaryTrayItem item)
        {
            _pendingRehides.RemoveAll(p => p.Item.OwnerHwnd == item.OwnerHwnd && p.Item.UId == item.UId);
            if (_pendingRehides.Count == 0 && _fallbackWatchTimer.IsEnabled)
            {
                _fallbackWatchTimer.Stop();
            }
        }

        private void OnFallbackWatchTick(object sender, EventArgs e)
        {
            if (_pendingRehides.Count == 0 || _isExiting())
            {
                _fallbackWatchTimer.Stop();
                return;
            }

            long now = TrayNativeMethods.GetMonotonicMs();
            bool cursorInTaskbar = IsCursorOverTaskbarArea();
            bool menuOpen = HasActivePopupMenu();

            var done = new List<PendingAutoRehide>();
            foreach (var p in _pendingRehides)
            {
                if (cursorInTaskbar || menuOpen)
                {
                    p.LastActiveTick = now;
                    continue;
                }
                if (now - p.LastActiveTick >= 5000)
                {
                    done.Add(p);
                }
            }

            foreach (var p in done)
            {
                _pendingRehides.Remove(p);
                SystemTrayManager.RehideSingleIcon(p.Item);
            }

            if (_pendingRehides.Count == 0)
            {
                _fallbackWatchTimer.Stop();
            }
        }

        private void InstallWin11MenuCloseHook()
        {
            if (_win11MenuHookDelegate == null)
            {
                _win11MenuHookDelegate = OnWin11WinEvent;
            }

            const uint hookFlags = TrayNativeMethods.WINEVENT_OUTOFCONTEXT | TrayNativeMethods.WINEVENT_SKIPOWNPROCESS;
            _win11MenuHook = TrayNativeMethods.SetWinEventHook(
                TrayNativeMethods.EVENT_SYSTEM_MENUSTART,
                TrayNativeMethods.EVENT_SYSTEM_MENUPOPUPEND,
                IntPtr.Zero,
                _win11MenuHookDelegate,
                0,
                0,
                hookFlags);

            _win11FgHook = TrayNativeMethods.SetWinEventHook(
                TrayNativeMethods.EVENT_SYSTEM_FOREGROUND,
                TrayNativeMethods.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _win11MenuHookDelegate,
                0,
                0,
                hookFlags);

            if (_win11SafetyTimeoutTimer == null)
            {
                _win11SafetyTimeoutTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
                {
                    Interval = TimeSpan.FromSeconds(15)
                };
                _win11SafetyTimeoutTimer.Tick += OnWin11SafetyTimeoutTick;
            }
            _win11SafetyTimeoutTimer.Stop();
            _win11SafetyTimeoutTimer.Start();
        }

        private void OnWin11SafetyTimeoutTick(object sender, EventArgs e)
        {
            var target = _win11HookItem;
            if (target != null)
            {
                CleanupWin11Hook();
                SystemTrayManager.RehideSingleIcon(target);
            }
        }

        private void OnWin11WinEvent(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime)
        {
            if (_win11HookItem == null) return;

            if (eventType == TrayNativeMethods.EVENT_SYSTEM_MENUSTART ||
                eventType == TrayNativeMethods.EVENT_SYSTEM_MENUPOPUPSTART)
            {
                _win11SawMenu = true;
                return;
            }

            if (eventType == TrayNativeMethods.EVENT_SYSTEM_MENUEND ||
                eventType == TrayNativeMethods.EVENT_SYSTEM_MENUPOPUPEND)
            {
                ScheduleWin11Rehide(300);
                return;
            }

            if (eventType == TrayNativeMethods.EVENT_SYSTEM_FOREGROUND &&
                (TrayNativeMethods.GetMonotonicMs() - _win11HookStartTick) > 450 &&
                _win11SawMenu)
            {
                ScheduleWin11Rehide(300);
            }
        }

        private void ScheduleWin11Rehide(int delayMs)
        {
            _dispatcher.BeginInvoke((Action)(() =>
            {
                if (_win11HookItem == null) return;
                if (_win11RehideDelayTimer == null)
                {
                    _win11RehideDelayTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher);
                    _win11RehideDelayTimer.Tick += OnWin11RehideDelayTick;
                }
                _win11RehideDelayTimer.Stop();
                _win11RehideDelayTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
                _win11RehideDelayTimer.Start();
            }));
        }

        private void OnWin11RehideDelayTick(object sender, EventArgs e)
        {
            var target = _win11HookItem;
            CleanupWin11Hook();
            if (target != null)
            {
                SystemTrayManager.RehideSingleIcon(target);
            }
        }

        private void CleanupWin11Hook()
        {
            _win11HookItem = null;
            if (_win11RehideDelayTimer != null) _win11RehideDelayTimer.Stop();
            if (_win11SafetyTimeoutTimer != null) _win11SafetyTimeoutTimer.Stop();
            if (_win11MenuHook != IntPtr.Zero)
            {
                TrayNativeMethods.UnhookWinEvent(_win11MenuHook);
                _win11MenuHook = IntPtr.Zero;
            }
            if (_win11FgHook != IntPtr.Zero)
            {
                TrayNativeMethods.UnhookWinEvent(_win11FgHook);
                _win11FgHook = IntPtr.Zero;
            }
        }

        private void StartMenuPositionClamp(SecondaryTrayItem item, TrayNativeMethods.POINT anchorPoint)
        {
            StopMenuPositionClamp();
            if (item.Pid == 0) return;

            var areas = TrayNativeMethods.GetWorkAreaFromPoint(anchorPoint);
            if (!areas.HasValue) return;

            _menuClampSessionId++;
            _menuClampTargetPid = item.Pid;
            _menuClampTargetMainHwnd = FindProcessMainWindow(item.Pid, item.ProcessName);
            _menuClampTargetOwnerHwnd = item.OwnerHwnd;
            _menuClampWorkArea = areas.Value.WorkArea;
            _menuClampSawMenu = false;
            _menuClampStartTick = TrayNativeMethods.GetMonotonicMs();
            _clampedMenuPositions.Clear();

            if (_menuClampHookDelegate == null)
            {
                _menuClampHookDelegate = OnMenuClampWinEvent;
            }

            const uint hookFlags = TrayNativeMethods.WINEVENT_OUTOFCONTEXT | TrayNativeMethods.WINEVENT_SKIPOWNPROCESS;
            _menuClampShowHook = TrayNativeMethods.SetWinEventHook(
                TrayNativeMethods.EVENT_OBJECT_SHOW,
                TrayNativeMethods.EVENT_OBJECT_SHOW,
                IntPtr.Zero,
                _menuClampHookDelegate,
                item.Pid,
                0,
                hookFlags);
            _menuClampLocHook = TrayNativeMethods.SetWinEventHook(
                TrayNativeMethods.EVENT_OBJECT_LOCATIONCHANGE,
                TrayNativeMethods.EVENT_OBJECT_LOCATIONCHANGE,
                IntPtr.Zero,
                _menuClampHookDelegate,
                item.Pid,
                0,
                hookFlags);
            _menuClampPopupHook = TrayNativeMethods.SetWinEventHook(
                TrayNativeMethods.EVENT_SYSTEM_MENUPOPUPSTART,
                TrayNativeMethods.EVENT_SYSTEM_MENUPOPUPEND,
                IntPtr.Zero,
                _menuClampHookDelegate,
                item.Pid,
                0,
                hookFlags);

            if (_menuClampTimeoutTimer == null)
            {
                _menuClampTimeoutTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
                {
                    Interval = TimeSpan.FromSeconds(10)
                };
                _menuClampTimeoutTimer.Tick += (s, e) => StopMenuPositionClamp();
            }
            _menuClampTimeoutTimer.Stop();
            _menuClampTimeoutTimer.Start();
        }

        private void StopMenuPositionClamp()
        {
            _menuClampSessionId++;
            if (_menuClampTimeoutTimer != null) _menuClampTimeoutTimer.Stop();
            if (_menuClampEndDelayTimer != null) _menuClampEndDelayTimer.Stop();

            if (_menuClampShowHook != IntPtr.Zero)
            {
                TrayNativeMethods.UnhookWinEvent(_menuClampShowHook);
                _menuClampShowHook = IntPtr.Zero;
            }
            if (_menuClampLocHook != IntPtr.Zero)
            {
                TrayNativeMethods.UnhookWinEvent(_menuClampLocHook);
                _menuClampLocHook = IntPtr.Zero;
            }
            if (_menuClampPopupHook != IntPtr.Zero)
            {
                TrayNativeMethods.UnhookWinEvent(_menuClampPopupHook);
                _menuClampPopupHook = IntPtr.Zero;
            }

            _menuClampTargetPid = 0;
            _menuClampTargetMainHwnd = IntPtr.Zero;
            _menuClampTargetOwnerHwnd = IntPtr.Zero;
            _menuClampSawMenu = false;
            _menuClampStartTick = 0;
            _clampedMenuPositions.Clear();
        }

        private void OnMenuClampWinEvent(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime)
        {
            if (_menuClampTargetPid == 0 || _isExiting()) return;

            if (eventType == TrayNativeMethods.EVENT_SYSTEM_MENUPOPUPEND)
            {
                if (_menuClampSawMenu || (TrayNativeMethods.GetMonotonicMs() - _menuClampStartTick) > 200)
                {
                    int endSessionId = _menuClampSessionId;
                    _dispatcher.BeginInvoke((Action)(() =>
                    {
                        if (endSessionId != _menuClampSessionId || _menuClampTargetPid == 0) return;

                        if (_menuClampEndDelayTimer == null)
                        {
                            _menuClampEndDelayTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
                            {
                                Interval = TimeSpan.FromMilliseconds(300)
                            };
                            _menuClampEndDelayTimer.Tick += (s, e) =>
                            {
                                _menuClampEndDelayTimer.Stop();
                                if (!HasAnyVisibleClampableMenuForTargetPid())
                                {
                                    StopMenuPositionClamp();
                                }
                            };
                        }
                        _menuClampEndDelayTimer.Stop();
                        _menuClampEndDelayTimer.Start();
                    }));
                }
                return;
            }

            if (idObject != TrayNativeMethods.OBJID_WINDOW || hwnd == IntPtr.Zero) return;

            if (eventType == TrayNativeMethods.EVENT_SYSTEM_MENUPOPUPSTART ||
                eventType == TrayNativeMethods.EVENT_OBJECT_SHOW ||
                eventType == TrayNativeMethods.EVENT_OBJECT_LOCATIONCHANGE)
            {
                int sessionId = _menuClampSessionId;
                TryClampPopupWindow(hwnd);

                if (eventType == TrayNativeMethods.EVENT_OBJECT_SHOW ||
                    eventType == TrayNativeMethods.EVENT_SYSTEM_MENUPOPUPSTART)
                {
                    ScheduleMenuClampRecheck(hwnd, sessionId, 35);
                    ScheduleMenuClampRecheck(hwnd, sessionId, 90);
                }
            }
        }

        private void ScheduleMenuClampRecheck(IntPtr hwnd, int sessionId, int delayMs)
        {
            Task.Delay(delayMs).ContinueWith(_ =>
            {
                if (sessionId != _menuClampSessionId || _isExiting()) return;
                _dispatcher.BeginInvoke((Action)(() =>
                {
                    if (sessionId != _menuClampSessionId || _isExiting()) return;
                    TryClampPopupWindow(hwnd);
                }));
            });
        }

        private bool IsClampableMenuWindow(IntPtr hwnd, out TrayNativeMethods.RECT rect, out string cls)
        {
            rect = default(TrayNativeMethods.RECT);
            cls = string.Empty;

            if (_menuClampTargetPid == 0 ||
                hwnd == IntPtr.Zero ||
                !TrayNativeMethods.IsWindow(hwnd) ||
                !TrayNativeMethods.IsWindowVisible(hwnd))
            {
                return false;
            }

            if (hwnd == _menuClampTargetMainHwnd || hwnd == _menuClampTargetOwnerHwnd)
            {
                return false;
            }

            uint winPid;
            TrayNativeMethods.GetWindowThreadProcessId(hwnd, out winPid);
            if (winPid != _menuClampTargetPid) return false;

            if (!TrayNativeMethods.GetWindowRect(hwnd, out rect)) return false;
            if (rect.Width < 60 || rect.Height < 36) return false;

            long workAreaSize = (long)Math.Max(1, _menuClampWorkArea.Width) * Math.Max(1, _menuClampWorkArea.Height);
            long winAreaSize = (long)rect.Width * rect.Height;
            if (winAreaSize > workAreaSize * 85 / 100) return false;

            cls = TrayNativeMethods.GetWindowClass(hwnd);
            int style = TrayNativeMethods.GetWindowLong(hwnd, TrayNativeMethods.GWL_STYLE);
            int exStyle = TrayNativeMethods.GetWindowLong(hwnd, TrayNativeMethods.GWL_EXSTYLE);

            bool classMatched =
                string.Equals(cls, "#32768", StringComparison.Ordinal) ||
                string.Equals(cls, "Xaml_WindowedPopupClass", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cls, "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase) ||
                TrayNativeMethods.ContainsIgnoreCase(cls, "Popup") ||
                TrayNativeMethods.ContainsIgnoreCase(cls, "DropShadow") ||
                TrayNativeMethods.ContainsIgnoreCase(cls, "Menu");

            bool styleMatched =
                ((uint)style & TrayNativeMethods.WS_POPUP) != 0 ||
                (exStyle & (TrayNativeMethods.WS_EX_TOPMOST | TrayNativeMethods.WS_EX_TOOLWINDOW)) != 0;

            return classMatched || styleMatched;
        }

        private void TryClampPopupWindow(IntPtr hwnd)
        {
            TrayNativeMethods.RECT rect;
            string cls;
            if (!IsClampableMenuWindow(hwnd, out rect, out cls)) return;

            _menuClampSawMenu = true;
            const int margin = 8;
            var rcWork = _menuClampWorkArea;

            if (rect.Bottom <= rcWork.Bottom - margin &&
                rect.Top >= rcWork.Top + margin &&
                rect.Left >= rcWork.Left + margin &&
                rect.Right <= rcWork.Right - margin)
            {
                return;
            }

            int maxLeft = Math.Max(rcWork.Left + margin, rcWork.Right - rect.Width - margin);
            int newX = TrayNativeMethods.ClampInt(rect.Left, rcWork.Left + margin, maxLeft);
            int newY = rect.Top;
            if (rect.Bottom > rcWork.Bottom - margin)
            {
                newY = Math.Max(rcWork.Top + margin, rcWork.Bottom - rect.Height - margin);
            }
            if (newY < rcWork.Top + margin)
            {
                newY = rcWork.Top + margin;
            }

            if (newX == rect.Left && newY == rect.Top) return;

            PointInt prev;
            if (_clampedMenuPositions.TryGetValue(hwnd, out prev) && prev.X == newX && prev.Y == newY)
            {
                return;
            }

            _clampedMenuPositions[hwnd] = new PointInt(newX, newY);

            bool isStdMenu = string.Equals(cls, "#32768", StringComparison.Ordinal);
            uint flags = TrayNativeMethods.SWP_NOSIZE | TrayNativeMethods.SWP_NOACTIVATE | TrayNativeMethods.SWP_ASYNCWINDOWPOS;
            IntPtr zOrder;
            if (isStdMenu)
            {
                flags |= TrayNativeMethods.SWP_NOZORDER;
                zOrder = IntPtr.Zero;
            }
            else
            {
                zOrder = TrayNativeMethods.HWND_TOPMOST;
            }

            try
            {
                TrayNativeMethods.SetWindowPos(hwnd, zOrder, newX, newY, 0, 0, flags);
            }
            catch
            {
            }
        }

        private bool HasAnyVisibleClampableMenuForTargetPid()
        {
            if (_menuClampTargetPid == 0) return false;
            bool found = false;
            TrayNativeMethods.EnumWindows((h, lParam) =>
            {
                TrayNativeMethods.RECT r;
                string c;
                if (IsClampableMenuWindow(h, out r, out c))
                {
                    found = true;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private static void SendRightClickInput()
        {
            var inputs = new TrayNativeMethods.INPUT[2];
            inputs[0].type = TrayNativeMethods.INPUT_MOUSE;
            inputs[0].mi.dwFlags = TrayNativeMethods.MOUSEEVENTF_RIGHTDOWN;
            inputs[1].type = TrayNativeMethods.INPUT_MOUSE;
            inputs[1].mi.dwFlags = TrayNativeMethods.MOUSEEVENTF_RIGHTUP;
            TrayNativeMethods.SendInput(2, inputs, Marshal.SizeOf(typeof(TrayNativeMethods.INPUT)));
        }

        private static bool IsCursorOverTaskbarArea()
        {
            TrayNativeMethods.POINT pt;
            TrayNativeMethods.GetCursorPos(out pt);
            string[] classes = new[]
            {
                "Shell_TrayWnd",
                "Shell_SecondaryTrayWnd",
                "NotifyIconOverflowWindow",
                "TopLevelWindowForOverflowXamlIsland"
            };
            foreach (string cls in classes)
            {
                IntPtr h = TrayNativeMethods.FindWindowW(cls, null);
                TrayNativeMethods.RECT r;
                if (h != IntPtr.Zero &&
                    TrayNativeMethods.IsWindowVisible(h) &&
                    TrayNativeMethods.GetWindowRect(h, out r) &&
                    r.Contains(pt, 8))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool HasActivePopupMenu()
        {
            IntPtr menu = TrayNativeMethods.FindWindowW("#32768", null);
            return menu != IntPtr.Zero && TrayNativeMethods.IsWindowVisible(menu);
        }

        private static IntPtr FindProcessMainWindow(uint pid, string processName)
        {
            IntPtr visibleBest = IntPtr.Zero;
            IntPtr hiddenBest = IntPtr.Zero;
            uint selfPid = TrayNativeMethods.CurrentProcessId;

            TrayNativeMethods.EnumWindows((hWnd, lParam) =>
            {
                uint winPid;
                TrayNativeMethods.GetWindowThreadProcessId(hWnd, out winPid);
                if (winPid == 0 || winPid == selfPid) return true;

                bool match = (pid != 0 && winPid == pid) ||
                             (!string.IsNullOrWhiteSpace(processName) &&
                              string.Equals(TrayNativeMethods.GetProcessExeName(winPid), processName, StringComparison.OrdinalIgnoreCase));
                if (!match) return true;

                int exStyle = TrayNativeMethods.GetWindowLong(hWnd, TrayNativeMethods.GWL_EXSTYLE);
                if ((exStyle & TrayNativeMethods.WS_EX_TOOLWINDOW) != 0) return true;

                string cls = TrayNativeMethods.GetWindowClass(hWnd);
                if (TrayNativeMethods.IsSystemIgnoredClass(cls)) return true;

                TrayNativeMethods.RECT rect;
                if (!TrayNativeMethods.GetWindowRect(hWnd, out rect)) return true;
                if (rect.Width < 120 || rect.Height < 80) return true;

                if (TrayNativeMethods.IsWindowVisible(hWnd))
                {
                    if (visibleBest == IntPtr.Zero) visibleBest = hWnd;
                }
                else if (hiddenBest == IntPtr.Zero && !string.IsNullOrWhiteSpace(TrayNativeMethods.GetWindowTitle(hWnd)))
                {
                    hiddenBest = hWnd;
                }
                return true;
            }, IntPtr.Zero);

            return visibleBest != IntPtr.Zero ? visibleBest : hiddenBest;
        }

        private static void LaunchApplication(string exePath, string displayName)
        {
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                MessageBox.Show(
                    string.Format("未找到「{0}」的可执行文件路径，请先手动启动一次。", displayName),
                    "ToneLux · 无法启动软件",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    string.Format("无法启动「{0}」：{1}", displayName, ex.Message),
                    "ToneLux · 启动失败",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        private static void TryTerminateProcess(uint pid)
        {
            try
            {
                using (var p = Process.GetProcessById((int)pid))
                {
                    p.Kill();
                }
            }
            catch
            {
            }
        }

        private static IntPtr MakeLParam(int loWord, int hiWord)
        {
            return new IntPtr((IntPtr.Size == 8)
                ? (((long)(hiWord & 0xFFFF) << 16) | (uint)(loWord & 0xFFFF))
                : (((hiWord << 16) | (loWord & 0xFFFF))));
        }

        public void Dispose()
        {
            _fallbackWatchTimer.Stop();
            CleanupWin11Hook();
            StopMenuPositionClamp();
        }
    }
}
