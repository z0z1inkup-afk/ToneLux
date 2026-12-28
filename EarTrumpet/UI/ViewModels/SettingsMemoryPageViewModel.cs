using EarTrumpet.DataModel.Memory;
using EarTrumpet.UI.Helpers;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace EarTrumpet.UI.ViewModels
{
    public sealed class MemoryIntervalOption
    {
        public int Minutes { get; set; }
        public string Label { get; set; }

        public override string ToString() => Label;
    }

    public sealed class MemoryWidgetOption<T>
    {
        public T Value { get; set; }
        public string Label { get; set; }

        public override string ToString() => Label;
    }

    public sealed class SettingsMemoryPageViewModel : SettingsPageViewModel, IDisposable
    {
        private readonly MemoryCleanerService _service;
        private readonly AppSettings _settings;
        private readonly Action<string, string, string, string, Action> _showConfirmDialog;
        private readonly DispatcherTimer _refreshTimer;
        private bool _isSyncingSilentSwitch;
        private bool _isTogglingSilentTask;
        private bool _isCleaning;
        private bool _disposed;

        public ObservableCollection<MemoryIntervalOption> IntervalOptions { get; } = new ObservableCollection<MemoryIntervalOption>
        {
            new MemoryIntervalOption { Minutes = 5, Label = "每 5 分钟" },
            new MemoryIntervalOption { Minutes = 10, Label = "每 10 分钟" },
            new MemoryIntervalOption { Minutes = 15, Label = "每 15 分钟" },
            new MemoryIntervalOption { Minutes = 30, Label = "每 30 分钟" },
            new MemoryIntervalOption { Minutes = 45, Label = "每 45 分钟" },
            new MemoryIntervalOption { Minutes = 60, Label = "每 1 小时" },
            new MemoryIntervalOption { Minutes = 120, Label = "每 2 小时" },
            new MemoryIntervalOption { Minutes = 240, Label = "每 4 小时" }
        };

        public ObservableCollection<MemoryWidgetOption<MemoryWidgetDisplayMode>> WidgetDisplayModeOptions { get; } = new ObservableCollection<MemoryWidgetOption<MemoryWidgetDisplayMode>>
        {
            new MemoryWidgetOption<MemoryWidgetDisplayMode> { Value = MemoryWidgetDisplayMode.Desktop, Label = "桌面悬浮" },
            new MemoryWidgetOption<MemoryWidgetDisplayMode> { Value = MemoryWidgetDisplayMode.Taskbar, Label = "任务栏贴合" }
        };

        public ObservableCollection<MemoryWidgetOption<MemoryWidgetStyle>> WidgetStyleOptions { get; } = new ObservableCollection<MemoryWidgetOption<MemoryWidgetStyle>>
        {
            new MemoryWidgetOption<MemoryWidgetStyle> { Value = MemoryWidgetStyle.Compact, Label = "极简胶囊" },
            new MemoryWidgetOption<MemoryWidgetStyle> { Value = MemoryWidgetStyle.Standard, Label = "标准卡片" },
            new MemoryWidgetOption<MemoryWidgetStyle> { Value = MemoryWidgetStyle.Detailed, Label = "详细面板" }
        };

        public ObservableCollection<MemoryWidgetOption<MemoryWidgetTheme>> WidgetThemeOptions { get; } = new ObservableCollection<MemoryWidgetOption<MemoryWidgetTheme>>
        {
            new MemoryWidgetOption<MemoryWidgetTheme> { Value = MemoryWidgetTheme.Auto, Label = "跟随系统" },
            new MemoryWidgetOption<MemoryWidgetTheme> { Value = MemoryWidgetTheme.Dark, Label = "深色" },
            new MemoryWidgetOption<MemoryWidgetTheme> { Value = MemoryWidgetTheme.Light, Label = "浅色" },
            new MemoryWidgetOption<MemoryWidgetTheme> { Value = MemoryWidgetTheme.Transparent, Label = "纯透明无底" }
        };

        public ObservableCollection<MemoryWidgetOption<MemoryTaskbarAnchor>> WidgetTaskbarAnchorOptions { get; } = new ObservableCollection<MemoryWidgetOption<MemoryTaskbarAnchor>>
        {
            new MemoryWidgetOption<MemoryTaskbarAnchor> { Value = MemoryTaskbarAnchor.TrayLeft, Label = "系统托盘左侧" },
            new MemoryWidgetOption<MemoryTaskbarAnchor> { Value = MemoryTaskbarAnchor.TaskbarLeft, Label = "任务栏左侧" }
        };

        public bool IsWidgetEnabled
        {
            get => _settings.MemoryWidget.IsEnabled;
            set
            {
                var cfg = _settings.MemoryWidget.Clone();
                if (cfg.IsEnabled != value)
                {
                    cfg.IsEnabled = value;
                    _settings.MemoryWidget = cfg;
                }
            }
        }

        public MemoryWidgetDisplayMode SelectedWidgetDisplayMode
        {
            get => _settings.MemoryWidget.DisplayMode;
            set
            {
                var cfg = _settings.MemoryWidget.Clone();
                if (cfg.DisplayMode != value)
                {
                    cfg.DisplayMode = value;
                    _settings.MemoryWidget = cfg;
                }
            }
        }

        public bool IsWidgetDesktopMode => _settings.MemoryWidget.DisplayMode == MemoryWidgetDisplayMode.Desktop;
        public bool IsWidgetTaskbarMode => _settings.MemoryWidget.DisplayMode == MemoryWidgetDisplayMode.Taskbar;

        public MemoryWidgetStyle SelectedWidgetStyle
        {
            get => _settings.MemoryWidget.Style;
            set
            {
                var cfg = _settings.MemoryWidget.Clone();
                if (cfg.Style != value)
                {
                    cfg.Style = value;
                    _settings.MemoryWidget = cfg;
                }
            }
        }

        public MemoryWidgetTheme SelectedWidgetTheme
        {
            get => _settings.MemoryWidget.Theme;
            set
            {
                var cfg = _settings.MemoryWidget.Clone();
                if (cfg.Theme != value)
                {
                    cfg.Theme = value;
                    _settings.MemoryWidget = cfg;
                }
            }
        }

        public bool IsWidgetOpacityEditable => _settings.MemoryWidget.Theme != MemoryWidgetTheme.Transparent;

        public int WidgetBackgroundOpacity
        {
            get => _settings.MemoryWidget.BackgroundOpacity;
            set
            {
                var cfg = _settings.MemoryWidget.Clone();
                if (cfg.BackgroundOpacity != value)
                {
                    cfg.BackgroundOpacity = value;
                    _settings.MemoryWidget = cfg;
                }
            }
        }

        public string WidgetBackgroundOpacityText => $"{WidgetBackgroundOpacity}%";

        public bool WidgetTopmostInDesktop
        {
            get => _settings.MemoryWidget.TopmostInDesktop;
            set
            {
                var cfg = _settings.MemoryWidget.Clone();
                if (cfg.TopmostInDesktop != value)
                {
                    cfg.TopmostInDesktop = value;
                    _settings.MemoryWidget = cfg;
                }
            }
        }

        public bool WidgetLockPosition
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

        public MemoryTaskbarAnchor SelectedWidgetTaskbarAnchor
        {
            get => _settings.MemoryWidget.TaskbarAnchor;
            set
            {
                var cfg = _settings.MemoryWidget.Clone();
                if (cfg.TaskbarAnchor != value)
                {
                    cfg.TaskbarAnchor = value;
                    _settings.MemoryWidget = cfg;
                }
            }
        }

        public int WidgetTaskbarOffsetX
        {
            get => _settings.MemoryWidget.TaskbarOffsetX;
            set
            {
                var cfg = _settings.MemoryWidget.Clone();
                if (cfg.TaskbarOffsetX != value)
                {
                    cfg.TaskbarOffsetX = value;
                    _settings.MemoryWidget = cfg;
                }
            }
        }

        public string WidgetTaskbarOffsetText => $"{WidgetTaskbarOffsetX} px";

        private int _physicalPercent;
        public int PhysicalPercent
        {
            get => _physicalPercent;
            private set { if (_physicalPercent != value) { _physicalPercent = value; RaisePropertyChanged(nameof(PhysicalPercent)); } }
        }

        private string _physicalPercentText = "0%";
        public string PhysicalPercentText
        {
            get => _physicalPercentText;
            private set { if (_physicalPercentText != value) { _physicalPercentText = value; RaisePropertyChanged(nameof(PhysicalPercentText)); } }
        }

        private string _physicalDetailText = "正在读取内存信息...";
        public string PhysicalDetailText
        {
            get => _physicalDetailText;
            private set { if (_physicalDetailText != value) { _physicalDetailText = value; RaisePropertyChanged(nameof(PhysicalDetailText)); } }
        }

        private string _physicalSeverity = "Normal";
        public string PhysicalSeverity
        {
            get => _physicalSeverity;
            private set { if (_physicalSeverity != value) { _physicalSeverity = value; RaisePropertyChanged(nameof(PhysicalSeverity)); } }
        }

        private int _pageFilePercent;
        public int PageFilePercent
        {
            get => _pageFilePercent;
            private set { if (_pageFilePercent != value) { _pageFilePercent = value; RaisePropertyChanged(nameof(PageFilePercent)); } }
        }

        private string _pageFilePercentText = "0%";
        public string PageFilePercentText
        {
            get => _pageFilePercentText;
            private set { if (_pageFilePercentText != value) { _pageFilePercentText = value; RaisePropertyChanged(nameof(PageFilePercentText)); } }
        }

        private string _pageFileDetailText = "正在读取虚拟内存...";
        public string PageFileDetailText
        {
            get => _pageFileDetailText;
            private set { if (_pageFileDetailText != value) { _pageFileDetailText = value; RaisePropertyChanged(nameof(PageFileDetailText)); } }
        }

        private string _pageFileSeverity = "Normal";
        public string PageFileSeverity
        {
            get => _pageFileSeverity;
            private set { if (_pageFileSeverity != value) { _pageFileSeverity = value; RaisePropertyChanged(nameof(PageFileSeverity)); } }
        }

        private int _systemCachePercent;
        public int SystemCachePercent
        {
            get => _systemCachePercent;
            private set { if (_systemCachePercent != value) { _systemCachePercent = value; RaisePropertyChanged(nameof(SystemCachePercent)); } }
        }

        private string _systemCachePercentText = "0%";
        public string SystemCachePercentText
        {
            get => _systemCachePercentText;
            private set { if (_systemCachePercentText != value) { _systemCachePercentText = value; RaisePropertyChanged(nameof(SystemCachePercentText)); } }
        }

        private string _systemCacheDetailText = "正在读取系统缓存...";
        public string SystemCacheDetailText
        {
            get => _systemCacheDetailText;
            private set { if (_systemCacheDetailText != value) { _systemCacheDetailText = value; RaisePropertyChanged(nameof(SystemCacheDetailText)); } }
        }

        private string _lastCleanSummaryText = "尚未执行内存清理";
        public string LastCleanSummaryText
        {
            get => _lastCleanSummaryText;
            private set { if (_lastCleanSummaryText != value) { _lastCleanSummaryText = value; RaisePropertyChanged(nameof(LastCleanSummaryText)); } }
        }

        private string _statusMessage = "就绪 · 实时监测无需管理员权限。";
        public string StatusMessage
        {
            get => _statusMessage;
            private set { if (_statusMessage != value) { _statusMessage = value; RaisePropertyChanged(nameof(StatusMessage)); } }
        }

        public bool IsCleaning
        {
            get => _isCleaning;
            private set
            {
                if (_isCleaning != value)
                {
                    _isCleaning = value;
                    RaisePropertyChanged(nameof(IsCleaning));
                    RaisePropertyChanged(nameof(CanClean));
                    RaisePropertyChanged(nameof(CleanButtonText));
                }
            }
        }

        public bool CanClean => !_isCleaning;
        public string CleanButtonText => _isCleaning ? "正在清理..." : "立即清理内存";

        public bool IsAdmin => _service.IsAdmin;
        public bool IsSilentTaskEnabled
        {
            get => _service.IsAdmin || _service.IsSilentTaskInstalled();
            set
            {
                if (_isSyncingSilentSwitch || _service.IsAdmin)
                {
                    return;
                }
                if (value == _service.IsSilentTaskInstalled())
                {
                    return;
                }
                HandleSilentTaskToggleAsync(value);
            }
        }

        public bool CanToggleSilentTask => !_service.IsAdmin && !_isTogglingSilentTask;

        public string PermissionBadgeText
        {
            get
            {
                if (_service.IsAdmin) return "管理员模式";
                if (_service.IsSilentTaskInstalled()) return "免 UAC 已启用";
                return "按需 UAC 授权";
            }
        }

        public string PermissionDescriptionText
        {
            get
            {
                if (_service.IsAdmin)
                {
                    return "ToneLux 当前以管理员权限运行，手动、快捷键与后台自动清理均可直接静默执行。";
                }
                if (_service.IsSilentTaskInstalled())
                {
                    return "已注册专用免 UAC 计划任务（ToneLux_MemoryCleaner），所有手动与自动清理均零弹窗静默执行。";
                }
                return "开启后授权一次即可创建固定用途计划任务，后续后台自动清理与手动清理不再弹出 UAC 确认框。";
            }
        }

        public bool AutoCleanPrivilegeHintVisible =>
            (AutoCleanOnThreshold || AutoCleanOnInterval) && !_service.CanRunSilently;

        public bool IsRegistryCacheSupported => MemoryNative.IsWindows81OrGreater();
        public bool IsCombineMemoryListsSupported => MemoryNative.IsWindows10OrGreater();

        private bool GetAreaFlag(MemoryCleanAreas area)
        {
            return (((MemoryCleanAreas)_settings.MemoryCleaner.CleanMask) & area) != 0;
        }

        private void SetAreaFlag(MemoryCleanAreas area, bool enabled, string propertyName)
        {
            var cfg = _settings.MemoryCleaner.Clone();
            if (enabled)
            {
                cfg.CleanMask |= (int)area;
            }
            else
            {
                cfg.CleanMask &= ~(int)area;
            }
            _settings.MemoryCleaner = cfg;
            RaisePropertyChanged(propertyName);
        }

        private void SetRiskAreaFlag(MemoryCleanAreas area, bool enabled, string propertyName, string areaName)
        {
            if (!enabled)
            {
                SetAreaFlag(area, false, propertyName);
                return;
            }

            if (GetAreaFlag(area))
            {
                return;
            }

            if (_showConfirmDialog != null)
            {
                _showConfirmDialog.Invoke(
                    "确认启用进阶清理区域？",
                    $"选中「{areaName}」可能导致清理瞬间电脑短暂无响应数秒至数分钟（后台自动清理默认不会执行该项）。确定要启用吗？",
                    "确认启用",
                    "取消",
                    () => SetAreaFlag(area, true, propertyName));
                // 保持当前 UI 未勾选状态，待用户确认后再刷新
                RaisePropertyChanged(propertyName);
            }
            else
            {
                SetAreaFlag(area, true, propertyName);
            }
        }

        public bool CleanWorkingSet
        {
            get => GetAreaFlag(MemoryCleanAreas.WorkingSet);
            set => SetAreaFlag(MemoryCleanAreas.WorkingSet, value, nameof(CleanWorkingSet));
        }

        public bool CleanSystemFileCache
        {
            get => GetAreaFlag(MemoryCleanAreas.SystemFileCache);
            set => SetAreaFlag(MemoryCleanAreas.SystemFileCache, value, nameof(CleanSystemFileCache));
        }

        public bool CleanModifiedFileCache
        {
            get => GetAreaFlag(MemoryCleanAreas.ModifiedFileCache);
            set => SetAreaFlag(MemoryCleanAreas.ModifiedFileCache, value, nameof(CleanModifiedFileCache));
        }

        public bool CleanStandbyLowPriority
        {
            get => GetAreaFlag(MemoryCleanAreas.StandbyListLowPriority);
            set => SetAreaFlag(MemoryCleanAreas.StandbyListLowPriority, value, nameof(CleanStandbyLowPriority));
        }

        public bool CleanRegistryCache
        {
            get => GetAreaFlag(MemoryCleanAreas.RegistryCache);
            set => SetAreaFlag(MemoryCleanAreas.RegistryCache, value, nameof(CleanRegistryCache));
        }

        public bool CleanCombineMemoryLists
        {
            get => GetAreaFlag(MemoryCleanAreas.CombineMemoryLists);
            set => SetAreaFlag(MemoryCleanAreas.CombineMemoryLists, value, nameof(CleanCombineMemoryLists));
        }

        public bool CleanStandbyList
        {
            get => GetAreaFlag(MemoryCleanAreas.StandbyList);
            set => SetRiskAreaFlag(MemoryCleanAreas.StandbyList, value, nameof(CleanStandbyList), "备用列表");
        }

        public bool CleanModifiedPageList
        {
            get => GetAreaFlag(MemoryCleanAreas.ModifiedPageList);
            set => SetRiskAreaFlag(MemoryCleanAreas.ModifiedPageList, value, nameof(CleanModifiedPageList), "已修改页面列表");
        }

        public bool AutoCleanOnThreshold
        {
            get => _settings.MemoryCleaner.AutoCleanOnThreshold;
            set
            {
                var cfg = _settings.MemoryCleaner.Clone();
                cfg.AutoCleanOnThreshold = value;
                _settings.MemoryCleaner = cfg;
                RaisePropertyChanged(nameof(AutoCleanOnThreshold));
                RaisePropertyChanged(nameof(AutoCleanPrivilegeHintVisible));
            }
        }

        public int ThresholdPercent
        {
            get => _settings.MemoryCleaner.ThresholdPercent;
            set
            {
                var cfg = _settings.MemoryCleaner.Clone();
                cfg.ThresholdPercent = value;
                _settings.MemoryCleaner = cfg;
                RaisePropertyChanged(nameof(ThresholdPercent));
                RaisePropertyChanged(nameof(ThresholdPercentText));
            }
        }

        public string ThresholdPercentText => $"{ThresholdPercent}%";

        public bool AutoCleanOnInterval
        {
            get => _settings.MemoryCleaner.AutoCleanOnInterval;
            set
            {
                var cfg = _settings.MemoryCleaner.Clone();
                cfg.AutoCleanOnInterval = value;
                _settings.MemoryCleaner = cfg;
                RaisePropertyChanged(nameof(AutoCleanOnInterval));
                RaisePropertyChanged(nameof(AutoCleanPrivilegeHintVisible));
            }
        }

        public MemoryIntervalOption SelectedIntervalOption
        {
            get
            {
                int current = _settings.MemoryCleaner.IntervalMinutes;
                return IntervalOptions.FirstOrDefault(o => o.Minutes == current) ?? IntervalOptions[3];
            }
            set
            {
                if (value != null && value.Minutes != _settings.MemoryCleaner.IntervalMinutes)
                {
                    var cfg = _settings.MemoryCleaner.Clone();
                    cfg.IntervalMinutes = value.Minutes;
                    _settings.MemoryCleaner = cfg;
                    RaisePropertyChanged(nameof(SelectedIntervalOption));
                }
            }
        }

        public bool AllowFreezeAreasInAutoClean
        {
            get => _settings.MemoryCleaner.AllowFreezeAreasInAutoClean;
            set
            {
                var cfg = _settings.MemoryCleaner.Clone();
                cfg.AllowFreezeAreasInAutoClean = value;
                _settings.MemoryCleaner = cfg;
                RaisePropertyChanged(nameof(AllowFreezeAreasInAutoClean));
            }
        }

        public bool ConfirmBeforeManualClean
        {
            get => _settings.MemoryCleaner.ConfirmBeforeManualClean;
            set
            {
                var cfg = _settings.MemoryCleaner.Clone();
                cfg.ConfirmBeforeManualClean = value;
                _settings.MemoryCleaner = cfg;
                RaisePropertyChanged(nameof(ConfirmBeforeManualClean));
            }
        }

        public bool ShowOsdAfterClean
        {
            get => _settings.MemoryCleaner.ShowOsdAfterClean;
            set
            {
                var cfg = _settings.MemoryCleaner.Clone();
                cfg.ShowOsdAfterClean = value;
                _settings.MemoryCleaner = cfg;
                RaisePropertyChanged(nameof(ShowOsdAfterClean));
            }
        }

        public ICommand CleanNowCommand { get; }
        public ICommand ResetDefaultAreasCommand { get; }
        public ICommand EnableSilentTaskCommand { get; }
        public ICommand ResetWidgetPositionCommand { get; }

        public SettingsMemoryPageViewModel(
            MemoryCleanerService service,
            AppSettings settings,
            Action<string, string, string, string, Action> showConfirmDialog) : base(null)
        {
            _service = service;
            _settings = settings;
            _showConfirmDialog = showConfirmDialog;

            Title = "内存清理";
            Glyph = "\xE950";

            CleanNowCommand = new RelayCommand(RequestManualClean);
            ResetDefaultAreasCommand = new RelayCommand(ResetDefaultAreas);
            EnableSilentTaskCommand = new RelayCommand(() => HandleSilentTaskToggleAsync(true));
            ResetWidgetPositionCommand = new RelayCommand(ResetWidgetPosition);

            _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            _refreshTimer.Tick += (_, __) => UpdateMemorySnapshot();

            _service.CleanCompleted += OnCleanCompleted;
            _settings.MemoryWidgetSettingsChanged += OnMemoryWidgetSettingsChanged;
            UpdateMemorySnapshot();
            UpdateLastCleanSummary();
        }

        public override void NavigatedTo()
        {
            UpdateMemorySnapshot();
            UpdateLastCleanSummary();
            RaisePermissionProperties();
            _refreshTimer.Start();
        }

        public override bool NavigatingFrom(NavigationCookie cookie)
        {
            _refreshTimer.Stop();
            return base.NavigatingFrom(cookie);
        }

        private void UpdateMemorySnapshot()
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                var snapshot = MemoryNative.GetMemorySnapshot();
                var cfg = _settings.MemoryCleaner;

                PhysicalPercent = snapshot.Physical.Percent;
                PhysicalPercentText = snapshot.Physical.Percent + "%";
                PhysicalDetailText = string.Format(
                    "已用 {0} · 空闲 {1} · 总计 {2}",
                    MemoryFormatHelper.FormatBytes(snapshot.Physical.UsedBytes),
                    MemoryFormatHelper.FormatBytes(snapshot.Physical.FreeBytes),
                    MemoryFormatHelper.FormatBytes(snapshot.Physical.TotalBytes));
                PhysicalSeverity = GetSeverity(snapshot.Physical.Percent, cfg.WarningLevelPercent, cfg.DangerLevelPercent);

                PageFilePercent = snapshot.PageFile.Percent;
                PageFilePercentText = snapshot.PageFile.Percent + "%";
                PageFileDetailText = string.Format(
                    "已用 {0} · 空闲 {1} · 总计 {2}",
                    MemoryFormatHelper.FormatBytes(snapshot.PageFile.UsedBytes),
                    MemoryFormatHelper.FormatBytes(snapshot.PageFile.FreeBytes),
                    MemoryFormatHelper.FormatBytes(snapshot.PageFile.TotalBytes));
                PageFileSeverity = GetSeverity(snapshot.PageFile.Percent, cfg.WarningLevelPercent, cfg.DangerLevelPercent);

                SystemCachePercent = snapshot.SystemCache.Percent;
                SystemCachePercentText = snapshot.SystemCache.Percent + "%";
                SystemCacheDetailText = string.Format(
                    "当前缓存 {0} · 占物理内存 {1}%",
                    MemoryFormatHelper.FormatBytes(snapshot.SystemCache.UsedBytes),
                    snapshot.SystemCache.Percent);
            }
            catch
            {
            }
        }

        private static string GetSeverity(int percent, int warn, int danger)
        {
            if (percent >= danger) return "Danger";
            if (percent >= warn) return "Warning";
            return "Normal";
        }

        private void UpdateLastCleanSummary()
        {
            var cfg = _settings.MemoryCleaner;
            if (cfg.TotalCleanCount <= 0 || cfg.LastCleanUnixTime <= 0)
            {
                LastCleanSummaryText = "尚未执行内存清理";
                return;
            }

            var lastTime = DateTimeOffset.FromUnixTimeSeconds(cfg.LastCleanUnixTime).ToLocalTime();
            string timeText = lastTime.Date == DateTime.Now.Date
                ? lastTime.ToString("HH:mm:ss")
                : lastTime.ToString("MM-dd HH:mm");

            LastCleanSummaryText = string.Format(
                "上次清理：{0} · 释放 {1} · 累计释放 {2}（共 {3} 次）",
                timeText,
                MemoryFormatHelper.FormatBytes(cfg.LastFreedBytes),
                MemoryFormatHelper.FormatBytes(cfg.TotalFreedBytes),
                cfg.TotalCleanCount);
        }

        private void RaisePermissionProperties()
        {
            _isSyncingSilentSwitch = true;
            RaisePropertyChanged(nameof(IsAdmin));
            RaisePropertyChanged(nameof(IsSilentTaskEnabled));
            RaisePropertyChanged(nameof(CanToggleSilentTask));
            RaisePropertyChanged(nameof(PermissionBadgeText));
            RaisePropertyChanged(nameof(PermissionDescriptionText));
            RaisePropertyChanged(nameof(AutoCleanPrivilegeHintVisible));
            _isSyncingSilentSwitch = false;
        }

        private async void HandleSilentTaskToggleAsync(bool enable)
        {
            if (_isTogglingSilentTask || _service.IsAdmin)
            {
                return;
            }

            _isTogglingSilentTask = true;
            RaisePropertyChanged(nameof(CanToggleSilentTask));
            StatusMessage = enable ? "正在创建免 UAC 静默清理任务..." : "正在移除免 UAC 静默清理任务...";

            try
            {
                var res = await _service.SetSilentTaskEnabledAsync(enable);
                StatusMessage = res.Item2;
            }
            finally
            {
                _isTogglingSilentTask = false;
                RaisePermissionProperties();
            }
        }

        private void RequestManualClean()
        {
            if (IsCleaning)
            {
                return;
            }

            var areas = ((MemoryCleanAreas)_settings.MemoryCleaner.CleanMask) & MemoryCleanAreaMasks.All;
            if (areas == MemoryCleanAreas.None)
            {
                StatusMessage = "请至少选择一个要清理的内存区域。";
                return;
            }

            if (_settings.MemoryCleaner.ConfirmBeforeManualClean && _showConfirmDialog != null)
            {
                string summary = MemoryFormatHelper.DescribeAreas(areas, "\n• ");
                _showConfirmDialog.Invoke(
                    "确认清理系统内存？",
                    "即将清理以下内存区域：\n• " + summary,
                    "立即清理",
                    "取消",
                    () => { var _ = ExecuteCleanNowAsync(); });
                return;
            }

            var task = ExecuteCleanNowAsync();
            GC.KeepAlive(task);
        }

        private async Task ExecuteCleanNowAsync()
        {
            IsCleaning = true;
            StatusMessage = "正在清理系统内存，请稍候...";
            try
            {
                var res = await _service.CleanAsync(MemoryCleanSource.Manual, allowUacPrompt: true);
                if (res.Success)
                {
                    StatusMessage = res.FreedBytes > 0
                        ? $"清理完成，已释放 {MemoryFormatHelper.FormatBytes(res.FreedBytes)}（当前占用 {res.AfterPhysicalPercent}%）。"
                        : $"清理完成（当前内存占用 {res.AfterPhysicalPercent}%）。";
                }
                else if (res.CancelledByUser)
                {
                    StatusMessage = "已取消管理员授权，未执行清理。";
                }
                else
                {
                    StatusMessage = "清理失败：" + res.ErrorMessage;
                }
            }
            finally
            {
                IsCleaning = false;
                UpdateMemorySnapshot();
                UpdateLastCleanSummary();
                RaisePermissionProperties();
            }
        }

        private void ResetDefaultAreas()
        {
            var cfg = _settings.MemoryCleaner.Clone();
            cfg.CleanMask = (int)MemoryCleanAreaMasks.DefaultSafe;
            _settings.MemoryCleaner = cfg;

            RaisePropertyChanged(nameof(CleanWorkingSet));
            RaisePropertyChanged(nameof(CleanSystemFileCache));
            RaisePropertyChanged(nameof(CleanModifiedFileCache));
            RaisePropertyChanged(nameof(CleanStandbyLowPriority));
            RaisePropertyChanged(nameof(CleanRegistryCache));
            RaisePropertyChanged(nameof(CleanCombineMemoryLists));
            RaisePropertyChanged(nameof(CleanStandbyList));
            RaisePropertyChanged(nameof(CleanModifiedPageList));
            StatusMessage = "已恢复默认安全清理区域（6 项）。";
        }

        private void OnCleanCompleted(MemoryCleanResult result, MemoryCleanSource source)
        {
            var dispatcher = Application.Current != null ? Application.Current.Dispatcher : null;
            if (dispatcher == null || dispatcher.HasShutdownStarted)
            {
                return;
            }

            var op = dispatcher.BeginInvoke(new Action(() =>
            {
                if (_disposed)
                {
                    return;
                }
                UpdateMemorySnapshot();
                UpdateLastCleanSummary();
                if (source == MemoryCleanSource.AutoThreshold || source == MemoryCleanSource.AutoInterval)
                {
                    if (result.Success)
                    {
                        StatusMessage = $"后台自动清理完成，已释放 {MemoryFormatHelper.FormatBytes(result.FreedBytes)}（当前占用 {result.AfterPhysicalPercent}%）。";
                    }
                }
            }));
            GC.KeepAlive(op);
        }

        private void ResetWidgetPosition()
        {
            var cfg = _settings.MemoryWidget.Clone();
            cfg.HasCustomDesktopPosition = false;
            cfg.TaskbarOffsetX = 0;
            _settings.MemoryWidget = cfg;
            StatusMessage = "已重置内存悬浮框位置。";
        }

        private void OnMemoryWidgetSettingsChanged()
        {
            var dispatcher = Application.Current != null ? Application.Current.Dispatcher : null;
            Action notify = () =>
            {
                if (_disposed) return;
                RaisePropertyChanged(nameof(IsWidgetEnabled));
                RaisePropertyChanged(nameof(SelectedWidgetDisplayMode));
                RaisePropertyChanged(nameof(IsWidgetDesktopMode));
                RaisePropertyChanged(nameof(IsWidgetTaskbarMode));
                RaisePropertyChanged(nameof(SelectedWidgetStyle));
                RaisePropertyChanged(nameof(SelectedWidgetTheme));
                RaisePropertyChanged(nameof(IsWidgetOpacityEditable));
                RaisePropertyChanged(nameof(WidgetBackgroundOpacity));
                RaisePropertyChanged(nameof(WidgetBackgroundOpacityText));
                RaisePropertyChanged(nameof(WidgetTopmostInDesktop));
                RaisePropertyChanged(nameof(WidgetLockPosition));
                RaisePropertyChanged(nameof(SelectedWidgetTaskbarAnchor));
                RaisePropertyChanged(nameof(WidgetTaskbarOffsetX));
                RaisePropertyChanged(nameof(WidgetTaskbarOffsetText));
            };

            if (dispatcher == null || dispatcher.CheckAccess())
            {
                notify();
            }
            else
            {
                var op = dispatcher.BeginInvoke(notify);
                GC.KeepAlive(op);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _refreshTimer.Stop();
            _service.CleanCompleted -= OnCleanCompleted;
            _settings.MemoryWidgetSettingsChanged -= OnMemoryWidgetSettingsChanged;
        }
    }
}
