using EarTrumpet.DataModel;
using EarTrumpet.DataModel.Memory;
using EarTrumpet.UI.Helpers;
using System;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace EarTrumpet.UI.ViewModels
{
    public sealed class MemoryWidgetViewModel : BindableBase, IDisposable
    {
        private static readonly Brush s_normalAccent = CreateFrozenBrush(0xFF, 0x2F, 0xB8, 0x6E);
        private static readonly Brush s_warningAccent = CreateFrozenBrush(0xFF, 0xF0, 0xA0, 0x20);
        private static readonly Brush s_dangerAccent = CreateFrozenBrush(0xFF, 0xFF, 0x5F, 0x56);
        private static readonly Brush s_darkPrimaryText = CreateFrozenBrush(0xF2, 0xFF, 0xFF, 0xFF);
        private static readonly Brush s_darkSecondaryText = CreateFrozenBrush(0xB8, 0xD8, 0xD8, 0xD8);
        private static readonly Brush s_darkTrack = CreateFrozenBrush(0x30, 0xFF, 0xFF, 0xFF);
        private static readonly Brush s_darkButtonBg = CreateFrozenBrush(0x18, 0xFF, 0xFF, 0xFF);
        private static readonly Brush s_lightPrimaryText = CreateFrozenBrush(0xF0, 0x1A, 0x1A, 0x1A);
        private static readonly Brush s_lightSecondaryText = CreateFrozenBrush(0xC0, 0x4E, 0x4E, 0x4E);
        private static readonly Brush s_lightTrack = CreateFrozenBrush(0x28, 0x00, 0x00, 0x00);
        private static readonly Brush s_lightButtonBg = CreateFrozenBrush(0x14, 0x00, 0x00, 0x00);

        private readonly MemoryCleanerService _service;
        private readonly AppSettings _settings;
        private readonly Action _openSettingsAction;
        private bool _disposed;

        private int _physicalPercent;
        private string _physicalPercentText = "0%";
        private string _physicalShortUsedText = "0G";
        private string _physicalUsagePairText = "0 / 0 GB";
        private Brush _physicalAccentBrush = s_normalAccent;

        private int _pageFilePercent;
        private string _pageFilePercentText = "0%";
        private string _pageFileUsagePairText = "0 / 0 GB";
        private Brush _pageFileAccentBrush = s_normalAccent;

        private int _systemCachePercent;
        private string _systemCachePercentText = "0%";
        private string _systemCacheUsedText = "0 GB";

        private string _tooltipText = "ToneLux 内存监控（双击立即清理）";
        private bool _isCleaning;

        private Brush _panelBackgroundBrush = Brushes.Transparent;
        private Brush _panelBorderBrush = Brushes.Transparent;
        private Brush _primaryTextBrush = s_darkPrimaryText;
        private Brush _secondaryTextBrush = s_darkSecondaryText;
        private Brush _trackBackgroundBrush = s_darkTrack;
        private Brush _actionButtonBgBrush = s_darkButtonBg;

        public int PhysicalPercent => _physicalPercent;
        public string PhysicalPercentText => _physicalPercentText;
        public string PhysicalShortUsedText => _physicalShortUsedText;
        public string PhysicalUsagePairText => _physicalUsagePairText;
        public Brush PhysicalAccentBrush => _physicalAccentBrush;

        public int PageFilePercent => _pageFilePercent;
        public string PageFilePercentText => _pageFilePercentText;
        public string PageFileUsagePairText => _pageFileUsagePairText;
        public Brush PageFileAccentBrush => _pageFileAccentBrush;

        public int SystemCachePercent => _systemCachePercent;
        public string SystemCachePercentText => _systemCachePercentText;
        public string SystemCacheUsedText => _systemCacheUsedText;

        public string TooltipText => _tooltipText;
        public bool IsCleaning => _isCleaning;

        public Brush PanelBackgroundBrush => _panelBackgroundBrush;
        public Brush PanelBorderBrush => _panelBorderBrush;
        public Brush PrimaryTextBrush => _primaryTextBrush;
        public Brush SecondaryTextBrush => _secondaryTextBrush;
        public Brush TrackBackgroundBrush => _trackBackgroundBrush;
        public Brush ActionButtonBgBrush => _actionButtonBgBrush;

        public bool IsTaskbarMode => _settings.MemoryWidget.DisplayMode == MemoryWidgetDisplayMode.Taskbar;
        public bool IsDesktopMode => _settings.MemoryWidget.DisplayMode == MemoryWidgetDisplayMode.Desktop;
        public bool IsLockPosition
        {
            get => _settings.MemoryWidget.LockPosition;
            set
            {
                var cfg = _settings.MemoryWidget.Clone();
                if (cfg.LockPosition != value)
                {
                    cfg.LockPosition = value;
                    _settings.MemoryWidget = cfg;
                }
            }
        }

        public bool IsStyleCompact => _settings.MemoryWidget.Style == MemoryWidgetStyle.Compact;
        public bool IsStyleStandard => _settings.MemoryWidget.Style == MemoryWidgetStyle.Standard;
        public bool IsStyleDetailed => _settings.MemoryWidget.Style == MemoryWidgetStyle.Detailed;

        public bool ShowTaskbarCompactView => IsTaskbarMode && _settings.MemoryWidget.Style == MemoryWidgetStyle.Compact;
        public bool ShowTaskbarDualLineView => IsTaskbarMode && _settings.MemoryWidget.Style != MemoryWidgetStyle.Compact;
        public bool ShowDesktopCompactView => IsDesktopMode && _settings.MemoryWidget.Style == MemoryWidgetStyle.Compact;
        public bool ShowDesktopStandardView => IsDesktopMode && _settings.MemoryWidget.Style == MemoryWidgetStyle.Standard;
        public bool ShowDesktopDetailedView => IsDesktopMode && _settings.MemoryWidget.Style == MemoryWidgetStyle.Detailed;

        public string ToggleDisplayModeMenuText => IsTaskbarMode ? "切换至桌面悬浮" : "切换至任务栏贴合";
        public CornerRadius PanelCornerRadius => IsTaskbarMode ? new CornerRadius(5) : new CornerRadius(8);

        public ICommand CleanNowCommand { get; }
        public ICommand ToggleDisplayModeCommand { get; }
        public ICommand SetStyleCompactCommand { get; }
        public ICommand SetStyleStandardCommand { get; }
        public ICommand SetStyleDetailedCommand { get; }
        public ICommand ToggleLockPositionCommand { get; }
        public ICommand OpenSettingsCommand { get; }
        public ICommand HideWidgetCommand { get; }

        public MemoryWidgetViewModel(MemoryCleanerService service, AppSettings settings, Action openSettingsAction)
        {
            _service = service;
            _settings = settings;
            _openSettingsAction = openSettingsAction;

            CleanNowCommand = new RelayCommand(() => { var _ = CleanNowAsync(); });
            ToggleDisplayModeCommand = new RelayCommand(ToggleDisplayMode);
            SetStyleCompactCommand = new RelayCommand(() => SetStyle(MemoryWidgetStyle.Compact));
            SetStyleStandardCommand = new RelayCommand(() => SetStyle(MemoryWidgetStyle.Standard));
            SetStyleDetailedCommand = new RelayCommand(() => SetStyle(MemoryWidgetStyle.Detailed));
            ToggleLockPositionCommand = new RelayCommand(() => IsLockPosition = !IsLockPosition);
            OpenSettingsCommand = new RelayCommand(() => _openSettingsAction?.Invoke());
            HideWidgetCommand = new RelayCommand(HideWidget);

            if (UI.Themes.Manager.Current != null)
            {
                UI.Themes.Manager.Current.ThemeChanged += OnSystemThemeChanged;
            }

            RefreshAppearance();
            RefreshMetrics();
        }

        private async System.Threading.Tasks.Task CleanNowAsync()
        {
            if (_isCleaning)
            {
                return;
            }

            _isCleaning = true;
            RaisePropertyChanged(nameof(IsCleaning));
            try
            {
                await _service.CleanAsync(MemoryCleanSource.Manual, allowUacPrompt: true);
            }
            finally
            {
                _isCleaning = false;
                RaisePropertyChanged(nameof(IsCleaning));
                RefreshMetrics();
            }
        }

        private void ToggleDisplayMode()
        {
            var cfg = _settings.MemoryWidget.Clone();
            cfg.DisplayMode = cfg.DisplayMode == MemoryWidgetDisplayMode.Taskbar
                ? MemoryWidgetDisplayMode.Desktop
                : MemoryWidgetDisplayMode.Taskbar;
            _settings.MemoryWidget = cfg;
        }

        private void SetStyle(MemoryWidgetStyle style)
        {
            var cfg = _settings.MemoryWidget.Clone();
            cfg.Style = style;
            _settings.MemoryWidget = cfg;
        }

        private void HideWidget()
        {
            var cfg = _settings.MemoryWidget.Clone();
            cfg.IsEnabled = false;
            _settings.MemoryWidget = cfg;
        }

        private void OnSystemThemeChanged()
        {
            var dispatcher = Application.Current != null ? Application.Current.Dispatcher : null;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                RefreshAppearance();
            }
            else
            {
                var op = dispatcher.BeginInvoke((Action)RefreshAppearance);
                GC.KeepAlive(op);
            }
        }

        public void RefreshAppearance()
        {
            if (_disposed)
            {
                return;
            }

            var widget = _settings.MemoryWidget;
            bool isLightTheme;
            if (widget.Theme == MemoryWidgetTheme.Light)
            {
                isLightTheme = true;
            }
            else if (widget.Theme == MemoryWidgetTheme.Dark)
            {
                isLightTheme = false;
            }
            else if (widget.Theme == MemoryWidgetTheme.Transparent)
            {
                isLightTheme = SystemSettings.IsSystemLightTheme;
            }
            else
            {
                isLightTheme = widget.DisplayMode == MemoryWidgetDisplayMode.Taskbar
                    ? SystemSettings.IsSystemLightTheme
                    : SystemSettings.IsLightTheme;
            }

            int opacityPercent = widget.Theme == MemoryWidgetTheme.Transparent ? 0 : widget.BackgroundOpacity;
            byte alpha = (byte)Math.Max(0, Math.Min(255, Math.Round(opacityPercent * 2.55)));

            if (alpha == 0)
            {
                _panelBackgroundBrush = Brushes.Transparent;
                _panelBorderBrush = Brushes.Transparent;
            }
            else
            {
                _panelBackgroundBrush = isLightTheme
                    ? CreateFrozenBrush(alpha, 0xF5, 0xF5, 0xF5)
                    : CreateFrozenBrush(alpha, 0x1E, 0x1E, 0x1E);
                byte borderAlpha = (byte)Math.Max(0, Math.Min(90, opacityPercent));
                _panelBorderBrush = opacityPercent <= 5
                    ? Brushes.Transparent
                    : (isLightTheme
                        ? CreateFrozenBrush(borderAlpha, 0x00, 0x00, 0x00)
                        : CreateFrozenBrush(borderAlpha, 0xFF, 0xFF, 0xFF));
            }

            _primaryTextBrush = isLightTheme ? s_lightPrimaryText : s_darkPrimaryText;
            _secondaryTextBrush = isLightTheme ? s_lightSecondaryText : s_darkSecondaryText;
            _trackBackgroundBrush = isLightTheme ? s_lightTrack : s_darkTrack;
            _actionButtonBgBrush = isLightTheme ? s_lightButtonBg : s_darkButtonBg;

            RaisePropertyChanged(nameof(PanelBackgroundBrush));
            RaisePropertyChanged(nameof(PanelBorderBrush));
            RaisePropertyChanged(nameof(PrimaryTextBrush));
            RaisePropertyChanged(nameof(SecondaryTextBrush));
            RaisePropertyChanged(nameof(TrackBackgroundBrush));
            RaisePropertyChanged(nameof(ActionButtonBgBrush));
            RaisePropertyChanged(nameof(IsTaskbarMode));
            RaisePropertyChanged(nameof(IsDesktopMode));
            RaisePropertyChanged(nameof(IsLockPosition));
            RaisePropertyChanged(nameof(IsStyleCompact));
            RaisePropertyChanged(nameof(IsStyleStandard));
            RaisePropertyChanged(nameof(IsStyleDetailed));
            RaisePropertyChanged(nameof(ShowTaskbarCompactView));
            RaisePropertyChanged(nameof(ShowTaskbarDualLineView));
            RaisePropertyChanged(nameof(ShowDesktopCompactView));
            RaisePropertyChanged(nameof(ShowDesktopStandardView));
            RaisePropertyChanged(nameof(ShowDesktopDetailedView));
            RaisePropertyChanged(nameof(ToggleDisplayModeMenuText));
            RaisePropertyChanged(nameof(PanelCornerRadius));
        }

        public void RefreshMetrics()
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                var snap = MemoryNative.GetMemorySnapshot();
                var cleanCfg = _settings.MemoryCleaner;

                _physicalPercent = snap.Physical.Percent;
                _physicalPercentText = snap.Physical.Percent + "%";
                _physicalShortUsedText = FormatShortGigabytes(snap.Physical.UsedBytes);
                _physicalUsagePairText = string.Format(
                    "{0} / {1}",
                    MemoryFormatHelper.FormatBytes(snap.Physical.UsedBytes),
                    MemoryFormatHelper.FormatBytes(snap.Physical.TotalBytes));
                _physicalAccentBrush = ResolveAccentBrush(snap.Physical.Percent, cleanCfg.WarningLevelPercent, cleanCfg.DangerLevelPercent);

                _pageFilePercent = snap.PageFile.Percent;
                _pageFilePercentText = snap.PageFile.Percent + "%";
                _pageFileUsagePairText = string.Format(
                    "{0} / {1}",
                    MemoryFormatHelper.FormatBytes(snap.PageFile.UsedBytes),
                    MemoryFormatHelper.FormatBytes(snap.PageFile.TotalBytes));
                _pageFileAccentBrush = ResolveAccentBrush(snap.PageFile.Percent, cleanCfg.WarningLevelPercent, cleanCfg.DangerLevelPercent);

                _systemCachePercent = snap.SystemCache.Percent;
                _systemCachePercentText = snap.SystemCache.Percent + "%";
                _systemCacheUsedText = FormatShortGigabytes(snap.SystemCache.UsedBytes);

                _tooltipText = string.Format(
                    "物理内存：{0}%（{1}）\n虚拟内存：{2}%（{3}）\n系统缓存：{4}（{5}%）\n双击或右键可立即清理内存",
                    _physicalPercent,
                    _physicalUsagePairText,
                    _pageFilePercent,
                    _pageFileUsagePairText,
                    MemoryFormatHelper.FormatBytes(snap.SystemCache.UsedBytes),
                    _systemCachePercent);

                RaisePropertyChanged(nameof(PhysicalPercent));
                RaisePropertyChanged(nameof(PhysicalPercentText));
                RaisePropertyChanged(nameof(PhysicalShortUsedText));
                RaisePropertyChanged(nameof(PhysicalUsagePairText));
                RaisePropertyChanged(nameof(PhysicalAccentBrush));
                RaisePropertyChanged(nameof(PageFilePercent));
                RaisePropertyChanged(nameof(PageFilePercentText));
                RaisePropertyChanged(nameof(PageFileUsagePairText));
                RaisePropertyChanged(nameof(PageFileAccentBrush));
                RaisePropertyChanged(nameof(SystemCachePercent));
                RaisePropertyChanged(nameof(SystemCachePercentText));
                RaisePropertyChanged(nameof(SystemCacheUsedText));
                RaisePropertyChanged(nameof(TooltipText));
            }
            catch
            {
            }
        }

        private static Brush ResolveAccentBrush(int percent, int warn, int danger)
        {
            if (percent >= danger) return s_dangerAccent;
            if (percent >= warn) return s_warningAccent;
            return s_normalAccent;
        }

        private static string FormatShortGigabytes(ulong bytes)
        {
            const double oneGB = 1024.0 * 1024.0 * 1024.0;
            const double oneMB = 1024.0 * 1024.0;
            if (bytes >= (ulong)oneGB)
            {
                return (bytes / oneGB).ToString("0.0", CultureInfo.InvariantCulture) + "G";
            }
            return (bytes / oneMB).ToString("0", CultureInfo.InvariantCulture) + "M";
        }

        private static Brush CreateFrozenBrush(byte a, byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            brush.Freeze();
            return brush;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            if (UI.Themes.Manager.Current != null)
            {
                UI.Themes.Manager.Current.ThemeChanged -= OnSystemThemeChanged;
            }
        }
    }
}
