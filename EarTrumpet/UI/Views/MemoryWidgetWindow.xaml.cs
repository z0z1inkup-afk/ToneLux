using EarTrumpet.DataModel.Memory;
using EarTrumpet.Extensions;
using EarTrumpet.Interop;
using EarTrumpet.UI.ViewModels;
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace EarTrumpet.UI.Views
{
    public partial class MemoryWidgetWindow : Window
    {
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;

        private readonly MemoryWidgetViewModel _viewModel;
        private readonly AppSettings _settings;
        private readonly DispatcherTimer _updateTimer;
        private bool _isInitialized;
        private bool _isShuttingDown;

        public MemoryWidgetWindow(MemoryWidgetViewModel viewModel, AppSettings settings)
        {
            InitializeComponent();
            _viewModel = viewModel;
            _settings = settings;
            DataContext = viewModel;

            _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            _updateTimer.Tick += UpdateTimer_Tick;

            SizeChanged += (_, __) =>
            {
                if (_isInitialized && !_isShuttingDown && _settings.MemoryWidget.IsEnabled)
                {
                    PositionWindow();
                }
            };

            SourceInitialized += (_, __) =>
            {
                var hwndSource = (HwndSource)PresentationSource.FromVisual(this);
                if (hwndSource != null)
                {
                    hwndSource.AddHook(WndProc);
                }
                this.ApplyExtendedWindowStyle(User32.WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
                this.EnableRoundedCornersIfApplicable();
            };

            _settings.MemoryWidgetSettingsChanged += OnWidgetSettingsChanged;
        }

        private void EnsureInitialized()
        {
            if (_isInitialized)
            {
                return;
            }
            _isInitialized = true;
            Opacity = 0;
            Show();
            this.ApplyExtendedWindowStyle(User32.WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
            this.EnableRoundedCornersIfApplicable();
            Hide();
            Opacity = 1;
        }

        public void ToggleVisibility()
        {
            var cfg = _settings.MemoryWidget.Clone();
            cfg.IsEnabled = !cfg.IsEnabled;
            _settings.MemoryWidget = cfg;
        }

        private void OnWidgetSettingsChanged()
        {
            if (_isShuttingDown)
            {
                return;
            }

            if (Dispatcher.CheckAccess())
            {
                ApplySettingsAndSyncVisibility();
            }
            else
            {
                var op = Dispatcher.BeginInvoke((Action)ApplySettingsAndSyncVisibility);
                GC.KeepAlive(op);
            }
        }

        public void ApplySettingsAndSyncVisibility()
        {
            if (_isShuttingDown)
            {
                return;
            }

            var cfg = _settings.MemoryWidget;
            _viewModel.RefreshAppearance();

            if (!cfg.IsEnabled)
            {
                _updateTimer.Stop();
                if (IsVisible)
                {
                    Hide();
                }
                return;
            }

            EnsureInitialized();
            _viewModel.RefreshMetrics();

            bool shouldTopmost = cfg.DisplayMode == MemoryWidgetDisplayMode.Taskbar || cfg.TopmostInDesktop;
            Topmost = shouldTopmost;

            if (cfg.DisplayMode == MemoryWidgetDisplayMode.Taskbar && IsForegroundFullscreenOnPrimary())
            {
                if (IsVisible)
                {
                    Hide();
                }
                _updateTimer.Start();
                return;
            }

            if (!IsVisible)
            {
                Show();
            }

            UpdateLayout();
            PositionWindow();
            _updateTimer.Start();
        }

        private void UpdateTimer_Tick(object sender, EventArgs e)
        {
            if (_isShuttingDown || !_settings.MemoryWidget.IsEnabled)
            {
                _updateTimer.Stop();
                return;
            }

            _viewModel.RefreshMetrics();

            if (_settings.MemoryWidget.DisplayMode == MemoryWidgetDisplayMode.Taskbar)
            {
                if (IsForegroundFullscreenOnPrimary())
                {
                    if (IsVisible)
                    {
                        Hide();
                    }
                    return;
                }

                if (!IsVisible)
                {
                    Show();
                }
                PositionWindow();
            }
        }

        private void PositionWindow()
        {
            var cfg = _settings.MemoryWidget;
            if (cfg.DisplayMode == MemoryWidgetDisplayMode.Taskbar)
            {
                PositionInTaskbar(cfg);
            }
            else
            {
                PositionOnDesktop(cfg);
            }
        }

        private void PositionOnDesktop(MemoryWidgetSettings cfg)
        {
            var screen = System.Windows.Forms.Screen.PrimaryScreen;
            var wa = screen.WorkingArea;
            double dpiX;
            double dpiY;
            if (!DisplayConfig.TryGetMonitorDpiScale(wa.Left + wa.Width / 2, wa.Top + wa.Height / 2, out dpiX, out dpiY))
            {
                dpiX = this.DpiX();
                dpiY = this.DpiY();
            }

            double targetLeft;
            double targetTop;
            if (cfg.HasCustomDesktopPosition)
            {
                targetLeft = cfg.DesktopLeft;
                targetTop = cfg.DesktopTop;
            }
            else
            {
                double wDip = ActualWidth > 0 ? ActualWidth : 232;
                double hDip = ActualHeight > 0 ? ActualHeight : 88;
                targetLeft = (wa.Right / dpiX) - wDip - 18;
                targetTop = (wa.Bottom / dpiY) - hDip - 18;
            }

            // 防止多屏断开后窗口跑出可见区域
            var vScreen = System.Windows.Forms.SystemInformation.VirtualScreen;
            double minLeft = vScreen.Left / dpiX;
            double maxLeft = (vScreen.Right / dpiX) - Math.Max(ActualWidth, 80);
            double minTop = vScreen.Top / dpiY;
            double maxTop = (vScreen.Bottom / dpiY) - Math.Max(ActualHeight, 30);

            if (targetLeft < minLeft) targetLeft = minLeft;
            if (targetLeft > maxLeft) targetLeft = maxLeft;
            if (targetTop < minTop) targetTop = minTop;
            if (targetTop > maxTop) targetTop = maxTop;

            Left = targetLeft;
            Top = targetTop;
        }

        private void PositionInTaskbar(MemoryWidgetSettings cfg)
        {
            IntPtr taskbarHwnd = User32.FindWindow("Shell_TrayWnd", null);
            if (taskbarHwnd == IntPtr.Zero)
            {
                return;
            }

            RECT tbRect;
            if (!User32.GetWindowRect(taskbarHwnd, out tbRect))
            {
                return;
            }

            int tbHeight = tbRect.Bottom - tbRect.Top;
            int tbWidth = tbRect.Right - tbRect.Left;
            if (tbHeight <= 0 || tbWidth <= 0)
            {
                return;
            }

            double dpiX;
            double dpiY;
            if (!DisplayConfig.TryGetMonitorDpiScale(tbRect.Left + tbWidth / 2, tbRect.Top + tbHeight / 2, out dpiX, out dpiY))
            {
                dpiX = this.DpiX();
                dpiY = this.DpiY();
            }

            double wDip = ActualWidth > 0 ? ActualWidth : 120;
            double hDip = ActualHeight > 0 ? ActualHeight : 32;
            int wPx = (int)Math.Round(wDip * dpiX);
            int hPx = (int)Math.Round(hDip * dpiY);

            int leftPx;
            if (cfg.TaskbarAnchor == MemoryTaskbarAnchor.TaskbarLeft)
            {
                leftPx = tbRect.Left + (int)Math.Round(10 * dpiX) + (int)Math.Round(cfg.TaskbarOffsetX * dpiX);
            }
            else
            {
                IntPtr trayNotifyHwnd = User32.FindWindowEx(taskbarHwnd, IntPtr.Zero, "TrayNotifyWnd", IntPtr.Zero);
                RECT trayRect;
                int anchorRight = (trayNotifyHwnd != IntPtr.Zero && User32.GetWindowRect(trayNotifyHwnd, out trayRect) && trayRect.Left > tbRect.Left)
                    ? trayRect.Left
                    : tbRect.Right - (int)Math.Round(180 * dpiX);

                leftPx = anchorRight - wPx - (int)Math.Round(6 * dpiX) + (int)Math.Round(cfg.TaskbarOffsetX * dpiX);
            }

            // 限制在主任务栏水平范围内
            if (leftPx < tbRect.Left + 2) leftPx = tbRect.Left + 2;
            if (leftPx + wPx > tbRect.Right - 2) leftPx = tbRect.Right - wPx - 2;

            int topPx = tbRect.Top + (tbHeight - hPx) / 2;

            IntPtr selfHwnd = this.GetHandle();
            if (selfHwnd != IntPtr.Zero)
            {
                User32.SetWindowPos(
                    selfHwnd,
                    User32.HWND_TOPMOST,
                    leftPx,
                    topPx,
                    0,
                    0,
                    User32.WindowPosFlags.SWP_NOSIZE | User32.WindowPosFlags.SWP_NOACTIVATE | User32.WindowPosFlags.SWP_SHOWWINDOW);
            }
        }

        private static bool IsForegroundFullscreenOnPrimary()
        {
            IntPtr fg = User32.GetForegroundWindow();
            if (fg == IntPtr.Zero)
            {
                return false;
            }

            IntPtr tb = User32.FindWindow("Shell_TrayWnd", null);
            if (fg == tb)
            {
                return false;
            }

            RECT rect;
            if (!User32.GetWindowRect(fg, out rect))
            {
                return false;
            }

            var bounds = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
            return rect.Left <= bounds.Left &&
                   rect.Top <= bounds.Top &&
                   rect.Right >= bounds.Right &&
                   rect.Bottom >= bounds.Bottom;
        }

        private void RootCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left)
            {
                return;
            }

            // 点击按钮时不触发双击清理或拖拽
            if (IsInsideButton(e.OriginalSource as DependencyObject))
            {
                return;
            }

            if (e.ClickCount == 2)
            {
                if (_viewModel.CleanNowCommand.CanExecute(null))
                {
                    _viewModel.CleanNowCommand.Execute(null);
                }
                e.Handled = true;
                return;
            }

            var cfg = _settings.MemoryWidget;
            if (cfg.DisplayMode != MemoryWidgetDisplayMode.Desktop || cfg.LockPosition)
            {
                return;
            }

            try
            {
                DragMove();
                var updated = _settings.MemoryWidget.Clone();
                updated.HasCustomDesktopPosition = true;
                updated.DesktopLeft = Left;
                updated.DesktopTop = Top;
                _settings.MemoryWidget = updated;
            }
            catch
            {
            }
        }

        private static bool IsInsideButton(DependencyObject element)
        {
            DependencyObject current = element;
            while (current != null)
            {
                if (current is Button)
                {
                    return true;
                }
                current = VisualTreeHelper.GetParent(current);
            }
            return false;
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_MOUSEACTIVATE)
            {
                handled = true;
                return new IntPtr(MA_NOACTIVATE);
            }
            return IntPtr.Zero;
        }

        public void ShutdownWidget()
        {
            _isShuttingDown = true;
            _updateTimer.Stop();
            _settings.MemoryWidgetSettingsChanged -= OnWidgetSettingsChanged;
            if (_isInitialized)
            {
                Close();
            }
        }
    }
}
