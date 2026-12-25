using EarTrumpet.Extensions;
using EarTrumpet.Interop;
using EarTrumpet.Interop.Helpers;
using EarTrumpet.UI.ViewModels;
using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;

namespace EarTrumpet.UI.Views
{
    public partial class MediaFlyoutWindow : Window
    {
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;
        private bool _isOpen;
        private bool _isInitialized;
        private bool _isShowing;
        private bool _hookAttached;

        public MediaFlyoutViewModel ViewModel { get; }
        public Rect ScreenBoundsPx { get; private set; }
        public bool ShouldShow => (App.Settings?.ShowMediaFlyout ?? true) && ViewModel.HasSession;

        public MediaFlyoutWindow(MediaFlyoutViewModel viewModel)
        {
            ViewModel = viewModel;
            DataContext = viewModel;
            InitializeComponent();

            SourceInitialized += (_, __) =>
            {
                this.ApplyExtendedWindowStyle(User32.WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
                this.EnableRoundedCornersIfApplicable();
                if (!_hookAttached && HwndSource.FromVisual(this) is HwndSource source)
                {
                    source.AddHook(WndProc);
                    _hookAttached = true;
                }
            };

            Themes.Manager.Current.ThemeChanged += () =>
            {
                if (_isOpen && _isShowing)
                {
                    AccentPolicyLibrary.EnableAcrylic(
                        this,
                        Themes.Manager.Current.ResolveRef(this, "AcrylicColor_Flyout"),
                        User32.AccentFlags.None);
                }
            };
        }

        public void Initialize()
        {
            if (_isInitialized) return;
            _isInitialized = true;
            Opacity = 0;
            Show();
            this.ApplyExtendedWindowStyle(User32.WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
            this.EnableRoundedCornersIfApplicable();
            User32.ShowWindow(this.GetHandle(), User32.SW_HIDE);
            Opacity = 1;
        }

        public void SyncWithFlyout(
            double flyoutTop,
            double flyoutLeft,
            double flyoutWidth,
            bool isFlyoutOpen,
            double workingAreaTop = 0,
            bool placeBelow = false,
            double flyoutHeight = 0,
            double workingAreaBottom = 0)
        {
            try
            {
                _isOpen = isFlyoutOpen;

                if (!isFlyoutOpen || !ShouldShow)
                {
                    ScreenBoundsPx = Rect.Empty;
                    if (_isShowing)
                    {
                        AccentPolicyLibrary.DisableAcrylic(this);
                        User32.ShowWindow(this.GetHandle(), User32.SW_HIDE);
                        _isShowing = false;
                    }
                    return;
                }

                if (!_isInitialized)
                {
                    Initialize();
                }

                double dpiY;
                if (!DisplayConfig.TryGetMonitorDpiScale((int)(flyoutLeft + flyoutWidth / 2.0), (int)(flyoutTop + Math.Max(1.0, flyoutHeight / 2.0)), out _, out dpiY))
                {
                    dpiY = this.DpiY();
                }
                double cardHeightPx = Height * dpiY;
                double gapPx = 8 * dpiY;
                double cardTop;
                if (placeBelow)
                {
                    cardTop = flyoutTop + flyoutHeight + gapPx;
                    if (workingAreaBottom > 0 && cardTop + cardHeightPx > workingAreaBottom)
                    {
                        cardTop = Math.Max(workingAreaTop, workingAreaBottom - cardHeightPx);
                    }
                }
                else
                {
                    cardTop = flyoutTop - cardHeightPx - gapPx;
                    double minTop = Math.Max(4 * dpiY, workingAreaTop);
                    if (cardTop < minTop)
                    {
                        cardTop = minTop;
                    }
                }

                ScreenBoundsPx = new Rect(flyoutLeft, cardTop, flyoutWidth, cardHeightPx);
                User32.SetWindowPos(
                    this.GetHandle(),
                    User32.HWND_TOPMOST,
                    (int)flyoutLeft,
                    (int)cardTop,
                    (int)flyoutWidth,
                    (int)cardHeightPx,
                    User32.WindowPosFlags.SWP_NOACTIVATE | User32.WindowPosFlags.SWP_SHOWWINDOW);
                _isShowing = true;

                AccentPolicyLibrary.EnableAcrylic(
                    this,
                    Themes.Manager.Current.ResolveRef(this, "AcrylicColor_Flyout"),
                    User32.AccentFlags.None);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"MediaFlyoutWindow SyncWithFlyout failed: {ex}");
            }
        }

        public void BringToTopmostNoActivate()
        {
            if (!_isOpen || !_isShowing || !ShouldShow) return;
            try
            {
                User32.SetWindowPos(
                    this.GetHandle(),
                    User32.HWND_TOPMOST,
                    0, 0, 0, 0,
                    User32.WindowPosFlags.SWP_NOMOVE | User32.WindowPosFlags.SWP_NOSIZE | User32.WindowPosFlags.SWP_NOACTIVATE);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"MediaFlyoutWindow BringToTopmostNoActivate failed: {ex}");
            }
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
    }
}
