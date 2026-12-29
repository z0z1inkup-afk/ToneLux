using EarTrumpet.DataModel.TrayHide;
using EarTrumpet.Interop.Helpers;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace EarTrumpet.UI.Views
{
    public sealed class SecondaryTraySlotViewModel
    {
        public SecondaryTrayItem Item { get; }
        public BitmapSource IconSource { get; }
        public Visibility HasIconVisibility => IconSource != null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility FallbackGlyphVisibility => IconSource == null ? Visibility.Visible : Visibility.Collapsed;
        public string FallbackLetter { get; }
        public string TooltipText { get; }
        public double ItemOpacity => Item.IsRunning ? 1.0 : 0.42;
        public Visibility TempReleasedVisibility => Item.IsTemporarilyReleased ? Visibility.Visible : Visibility.Collapsed;

        public SecondaryTraySlotViewModel(SecondaryTrayItem item)
        {
            Item = item;
            IconSource = SecondaryTrayItem.CreateFrozenIconSource(item.IconWidth, item.IconHeight, item.IconBgra);

            string baseName = !string.IsNullOrWhiteSpace(item.DisplayName) ? item.DisplayName : item.ProcessName;
            FallbackLetter = !string.IsNullOrEmpty(baseName) ? baseName.Substring(0, 1).ToUpperInvariant() : "?";

            if (!item.IsRunning)
            {
                TooltipText = string.Format("{0}\n未运行 · 左键点击启动", baseName);
            }
            else if (item.IsTemporarilyReleased)
            {
                TooltipText = string.Format("{0}\n{1}\n（当前已临时放出）", baseName, item.Tooltip);
            }
            else if (!string.IsNullOrWhiteSpace(item.Tooltip) &&
                     !string.Equals(item.Tooltip, baseName, StringComparison.OrdinalIgnoreCase))
            {
                TooltipText = string.Format("{0}\n{1}", baseName, item.Tooltip);
            }
            else
            {
                TooltipText = baseName;
            }
        }
    }

    public partial class SecondaryTrayWindow : Window
    {
        private readonly SystemTrayManager _trayManager;
        private readonly TrayIconActionService _actionService;
        private readonly Func<TrayHideSettings> _getSettings;
        private readonly Action _openSettingsPage;
        private readonly ObservableCollection<SecondaryTraySlotViewModel> _slots = new ObservableCollection<SecondaryTraySlotViewModel>();

        private bool _allowClose;
        private bool _isContextMenuOpen;

        public SecondaryTrayWindow(
            SystemTrayManager trayManager,
            TrayIconActionService actionService,
            Func<TrayHideSettings> getSettings,
            Action openSettingsPage)
        {
            InitializeComponent();

            _trayManager = trayManager;
            _actionService = actionService;
            _getSettings = getSettings;
            _openSettingsPage = openSettingsPage;

            IconGridControl.ItemsSource = _slots;
            RootBorder.CornerRadius = SystemTrayManager.IsWin11Mode ? new CornerRadius(10) : new CornerRadius(2);

            SystemTrayManager.HiddenStateChanged += OnHiddenStateChanged;
        }

        public void ToggleOrShow()
        {
            if (IsVisible)
            {
                HideFlyout();
                return;
            }

            RefreshView();
            PositionNearTaskbar();
            Show();
            Activate();
        }

        public void HideFlyout()
        {
            if (IsVisible)
            {
                Hide();
            }
        }

        public void ShutdownFlyout()
        {
            _allowClose = true;
            SystemTrayManager.HiddenStateChanged -= OnHiddenStateChanged;
            try
            {
                Close();
            }
            catch
            {
            }
        }

        private void OnHiddenStateChanged()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke((Action)OnHiddenStateChanged);
                return;
            }

            if (IsVisible)
            {
                RefreshView();
            }
        }

        private void RefreshView()
        {
            var settings = _getSettings != null ? _getSettings() : TrayHideSettings.CreateDefault();
            IReadOnlyList<SecondaryTrayItem> items = SystemTrayManager.GetSecondaryTrayItemsStatic(settings);

            _slots.Clear();
            foreach (var item in items)
            {
                _slots.Add(new SecondaryTraySlotViewModel(item));
            }

            CountBadgeText.Text = items.Count.ToString();
            bool isEmpty = items.Count == 0;
            EmptyStatePanel.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
            IconGridControl.Visibility = isEmpty ? Visibility.Collapsed : Visibility.Visible;
            HintBarText.Visibility = isEmpty ? Visibility.Collapsed : Visibility.Visible;

            bool tempReleasedAll = SystemTrayManager.IsTemporaryReleaseAllActive;
            ToggleReleaseButton.Content = tempReleasedAll ? "立即收回全部" : "临时放出全部";
            ToggleReleaseButton.IsEnabled = tempReleasedAll || SystemTrayManager.HiddenIconCount > 0;

            var summary = SystemTrayManager.GetResidentMonitorSummary(settings);
            if (summary.Enabled && summary.TotalExpected > 0)
            {
                MonitorBadgePanel.Visibility = Visibility.Visible;
                MonitorSummaryText.Text = string.Format("就绪 {0}/{1}", summary.RunningCount, summary.TotalExpected);
                bool allReady = summary.RunningCount >= summary.TotalExpected;
                MonitorDot.Fill = new SolidColorBrush(allReady
                    ? Color.FromRgb(16, 185, 129)
                    : Color.FromRgb(245, 158, 11));
            }
            else
            {
                MonitorBadgePanel.Visibility = Visibility.Collapsed;
            }
        }

        private void PositionNearTaskbar()
        {
            UpdateLayout();
            double dpiScale = WindowsTaskbar.Dpi > 0 ? WindowsTaskbar.Dpi / 96.0 : 1.0;
            var taskbar = WindowsTaskbar.Current;
            var screen = taskbar.ContainingScreen ?? System.Windows.Forms.Screen.PrimaryScreen;
            var bounds = screen.Bounds;

            double winWidthPx = (ActualWidth > 0 ? ActualWidth : Width) * dpiScale;
            double winHeightPx = (ActualHeight > 0 ? ActualHeight : 220) * dpiScale;

            TrayNativeMethods.POINT cursor;
            TrayNativeMethods.GetCursorPos(out cursor);

            double xPx;
            double yPx;
            double marginPx = 4 * dpiScale;

            switch (taskbar.Location)
            {
                case WindowsTaskbar.Position.Top:
                    xPx = cursor.X - winWidthPx / 2.0;
                    yPx = taskbar.Size.Bottom - marginPx;
                    break;
                case WindowsTaskbar.Position.Left:
                    xPx = taskbar.Size.Right - marginPx;
                    yPx = cursor.Y - winHeightPx / 2.0;
                    break;
                case WindowsTaskbar.Position.Right:
                    xPx = taskbar.Size.Left - winWidthPx + marginPx;
                    yPx = cursor.Y - winHeightPx / 2.0;
                    break;
                default:
                    xPx = bounds.Right - winWidthPx - 4 * dpiScale;
                    yPx = taskbar.Size.Top - winHeightPx + marginPx;
                    break;
            }

            if (xPx < bounds.Left) xPx = bounds.Left;
            if (xPx + winWidthPx > bounds.Right) xPx = bounds.Right - winWidthPx;
            if (yPx < bounds.Top) yPx = bounds.Top;
            if (yPx + winHeightPx > bounds.Bottom) yPx = bounds.Bottom - winHeightPx;

            Left = xPx / dpiScale;
            Top = yPx / dpiScale;
        }

        private void OnSlotLeftClick(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            var vm = btn != null ? btn.Tag as SecondaryTraySlotViewModel : null;
            if (vm == null || _actionService == null) return;

            _actionService.ExecuteLeftClick(vm.Item, HideFlyout);
        }

        private async void OnSlotRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            var btn = sender as Button;
            var vm = btn != null ? btn.Tag as SecondaryTraySlotViewModel : null;
            if (vm == null || _actionService == null) return;

            e.Handled = true;
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            {
                OpenSlotContextMenu(btn, vm.Item);
                return;
            }

            TrayNativeMethods.POINT pt;
            TrayNativeMethods.GetCursorPos(out pt);
            await _actionService.ExecuteRightClickAsync(vm.Item, pt.X, pt.Y, HideFlyout);
        }

        private void OnSlotMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Middle) return;

            var btn = sender as Button;
            var vm = btn != null ? btn.Tag as SecondaryTraySlotViewModel : null;
            if (vm == null || _actionService == null) return;

            e.Handled = true;
            OpenSlotContextMenu(btn, vm.Item);
        }

        private void OpenSlotContextMenu(FrameworkElement anchor, SecondaryTrayItem item)
        {
            var menu = _actionService.BuildMiddleClickMenu(item, HideFlyout);
            menu.PlacementTarget = anchor;
            menu.Opened += (s, args) => _isContextMenuOpen = true;
            menu.Closed += (s, args) =>
            {
                _isContextMenuOpen = false;
                if (IsVisible && !IsActive)
                {
                    HideFlyout();
                }
            };
            menu.IsOpen = true;
        }

        private void OnToggleReleaseAllClick(object sender, RoutedEventArgs e)
        {
            if (_trayManager == null) return;
            _trayManager.ToggleTemporaryReleaseAll();
            RefreshView();
        }

        private void OnManageClick(object sender, RoutedEventArgs e)
        {
            HideFlyout();
            if (_openSettingsPage != null)
            {
                _openSettingsPage();
            }
        }

        private void OnWindowDeactivated(object sender, EventArgs e)
        {
            if (!_isContextMenuOpen && !_allowClose)
            {
                HideFlyout();
            }
        }

        private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                HideFlyout();
            }
        }

        private void OnWindowClosing(object sender, CancelEventArgs e)
        {
            if (!_allowClose)
            {
                e.Cancel = true;
                Hide();
            }
        }
    }
}
