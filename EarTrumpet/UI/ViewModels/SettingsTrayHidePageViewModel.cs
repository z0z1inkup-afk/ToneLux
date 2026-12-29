using EarTrumpet.DataModel.TrayHide;
using EarTrumpet.UI.Helpers;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace EarTrumpet.UI.ViewModels
{
    public sealed class TrayIconListItemViewModel : BindableBase
    {
        private readonly Action<string, bool, string> _onToggle;
        private readonly Action<string> _onResetAntiFlicker;
        private bool _isSelected;
        private bool _isCurrentlyHidden;
        private bool _isAntiFlickerSuppressed;
        private string _failureReason;

        public string ProcessName { get; }
        public string DisplayName { get; }
        public string Tooltip { get; }
        public string ExePath { get; }
        public bool InOverflow { get; }
        public BitmapSource IconSource { get; }
        public bool HasIcon => IconSource != null;
        public bool HasNoIcon => IconSource == null;
        public string FallbackLetter { get; }
        public string LocationBadge => InOverflow ? "溢出区" : "外显区";
        public string DetailText => string.IsNullOrWhiteSpace(Tooltip) ||
                                    string.Equals(Tooltip, DisplayName, StringComparison.OrdinalIgnoreCase)
            ? ProcessName + ".exe"
            : Tooltip + " · " + ProcessName + ".exe";

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    RaisePropertyChanged(nameof(IsSelected));
                    if (_onToggle != null)
                    {
                        _onToggle(ProcessName, value, ExePath);
                    }
                }
            }
        }

        public bool IsCurrentlyHidden
        {
            get => _isCurrentlyHidden;
            set
            {
                if (_isCurrentlyHidden != value)
                {
                    _isCurrentlyHidden = value;
                    RaisePropertyChanged(nameof(IsCurrentlyHidden));
                }
            }
        }

        public bool IsAntiFlickerSuppressed
        {
            get => _isAntiFlickerSuppressed;
            set
            {
                if (_isAntiFlickerSuppressed != value)
                {
                    _isAntiFlickerSuppressed = value;
                    RaisePropertyChanged(nameof(IsAntiFlickerSuppressed));
                }
            }
        }

        public string FailureReason
        {
            get => _failureReason;
            set
            {
                if (_failureReason != value)
                {
                    _failureReason = value;
                    RaisePropertyChanged(nameof(FailureReason));
                    RaisePropertyChanged(nameof(HasFailureReason));
                }
            }
        }

        public bool HasFailureReason => !string.IsNullOrWhiteSpace(_failureReason);

        public ICommand ResetAntiFlickerCommand { get; }

        public TrayIconListItemViewModel(
            string processName,
            string displayName,
            string tooltip,
            string exePath,
            bool inOverflow,
            BitmapSource iconSource,
            bool isSelected,
            bool isCurrentlyHidden,
            bool isAntiFlickerSuppressed,
            string failureReason,
            Action<string, bool, string> onToggle,
            Action<string> onResetAntiFlicker)
        {
            ProcessName = processName;
            DisplayName = displayName;
            Tooltip = tooltip;
            ExePath = exePath;
            InOverflow = inOverflow;
            IconSource = iconSource;
            FallbackLetter = !string.IsNullOrEmpty(displayName)
                ? displayName.Substring(0, 1).ToUpperInvariant()
                : "?";
            _isSelected = isSelected;
            _isCurrentlyHidden = isCurrentlyHidden;
            _isAntiFlickerSuppressed = isAntiFlickerSuppressed;
            _failureReason = failureReason;
            _onToggle = onToggle;
            _onResetAntiFlicker = onResetAntiFlicker;

            ResetAntiFlickerCommand = new RelayCommand(() =>
            {
                if (_onResetAntiFlicker != null)
                {
                    _onResetAntiFlicker(ProcessName);
                }
            });
        }

        public void SyncSelectedSilent(bool selected)
        {
            if (_isSelected != selected)
            {
                _isSelected = selected;
                RaisePropertyChanged(nameof(IsSelected));
            }
        }
    }

    public sealed class TrayOfflineProcessViewModel
    {
        public string ProcessName { get; }
        public string DisplayName { get; }
        public string Subtitle { get; }
        public ICommand RemoveCommand { get; }

        public TrayOfflineProcessViewModel(string processName, string displayName, Action<string> onRemove)
        {
            ProcessName = processName;
            DisplayName = displayName;
            Subtitle = processName + ".exe · 当前未运行（启动后自动隐藏）";
            RemoveCommand = new RelayCommand(() =>
            {
                if (onRemove != null) onRemove(processName);
            });
        }
    }

    public sealed class SettingsTrayHidePageViewModel : SettingsPageViewModel, IDisposable
    {
        private readonly SystemTrayManager _manager;
        private readonly AppSettings _settings;
        private readonly Action _openSecondaryTray;
        private readonly List<TrayIconListItemViewModel> _allRunningItems = new List<TrayIconListItemViewModel>();
        private string _searchText = string.Empty;
        private bool _isScanning;
        private bool _disposed;

        public ObservableCollection<TrayIconListItemViewModel> RunningTrayItems { get; } =
            new ObservableCollection<TrayIconListItemViewModel>();

        public ObservableCollection<TrayOfflineProcessViewModel> ConfiguredOfflineItems { get; } =
            new ObservableCollection<TrayOfflineProcessViewModel>();

        public bool IsEnabled
        {
            get => _settings.TrayHide.Enabled;
            set
            {
                var cfg = _settings.TrayHide.Clone();
                if (cfg.Enabled != value)
                {
                    cfg.Enabled = value;
                    _settings.TrayHide = cfg;
                    RaiseStatusProperties();
                }
            }
        }

        public bool EnableResidentMonitor
        {
            get => _settings.TrayHide.EnableResidentMonitor;
            set
            {
                var cfg = _settings.TrayHide.Clone();
                if (cfg.EnableResidentMonitor != value)
                {
                    cfg.EnableResidentMonitor = value;
                    _settings.TrayHide = cfg;
                    RaiseStatusProperties();
                }
            }
        }

        public string SearchText
        {
            get => _searchText;
            set
            {
                if (_searchText != value)
                {
                    _searchText = value ?? string.Empty;
                    RaisePropertyChanged(nameof(SearchText));
                    ApplyFilter();
                }
            }
        }

        public bool IsScanning
        {
            get => _isScanning;
            private set
            {
                if (_isScanning != value)
                {
                    _isScanning = value;
                    RaisePropertyChanged(nameof(IsScanning));
                    RaisePropertyChanged(nameof(CanRefresh));
                    RaisePropertyChanged(nameof(RefreshButtonText));
                }
            }
        }

        public bool CanRefresh => !_isScanning;
        public string RefreshButtonText => _isScanning ? "扫描中..." : "刷新列表";

        public string PlatformBadgeText => SystemTrayManager.IsWin11Mode
            ? "Windows 11 · UIA 只读探测"
            : "Windows 10 · Toolbar 只读";

        public string StatusSummaryText
        {
            get
            {
                var cfg = _settings.TrayHide;
                if (!cfg.Enabled)
                {
                    return "已暂停隐藏；所有受管托盘图标均已放回系统托盘";
                }
                if (cfg.ProcessNames == null || cfg.ProcessNames.Count == 0)
                {
                    return "尚未勾选任何要隐藏的托盘软件";
                }

                int hiddenIcons = SystemTrayManager.HiddenIconCount;
                int hiddenProcs = SystemTrayManager.HiddenProcessCount;
                if (SystemTrayManager.IsTemporaryReleaseAllActive)
                {
                    return string.Format("已配置 {0} 个软件 · 当前处于「全部临时放出」状态", cfg.ProcessNames.Count);
                }

                string baseText = string.Format("已配置 {0} 个软件 · 当前已隐藏 {1} 个软件（{2} 个图标）",
                    cfg.ProcessNames.Count, hiddenProcs, hiddenIcons);

                var summary = SystemTrayManager.GetResidentMonitorSummary(cfg);
                if (summary.Enabled && summary.TotalExpected > 0)
                {
                    baseText += string.Format(" · 常驻就绪 {0}/{1}", summary.RunningCount, summary.TotalExpected);
                }
                return baseText;
            }
        }

        public string ToggleTempReleaseButtonText =>
            SystemTrayManager.IsTemporaryReleaseAllActive ? "立即收回全部" : "临时放出全部";

        public bool CanToggleTempRelease =>
            SystemTrayManager.IsTemporaryReleaseAllActive || SystemTrayManager.HiddenIconCount > 0;

        public bool CanRestoreAll =>
            (_settings.TrayHide.ProcessNames != null && _settings.TrayHide.ProcessNames.Count > 0) ||
            SystemTrayManager.HiddenIconCount > 0;

        public bool ElevationWarningVisible =>
            !TrayNativeMethods.IsCurrentProcessElevated() && SystemTrayManager.HasAnyElevatedBlockedFailure();

        public bool HasRunningItems => RunningTrayItems.Count > 0;
        public bool ShowEmptyRunningHint => !_isScanning && RunningTrayItems.Count == 0;
        public bool HasOfflineItems => ConfiguredOfflineItems.Count > 0;

        public ICommand OpenSecondaryTrayCommand { get; }
        public ICommand ToggleTempReleaseAllCommand { get; }
        public ICommand RestoreAllCommand { get; }
        public ICommand RefreshIconsCommand { get; }
        public ICommand RestartAsAdminCommand { get; }
        public HotkeyViewModel SecondaryTrayHotkey { get; }
        public HotkeyViewModel TrayTempReleaseHotkey { get; }

        public SettingsTrayHidePageViewModel(
            SystemTrayManager manager,
            AppSettings settings,
            Action openSecondaryTray) : base(null)
        {
            _manager = manager;
            _settings = settings;
            _openSecondaryTray = openSecondaryTray;

            Title = "托盘图标隐藏";
            Glyph = "\xED1A";

            OpenSecondaryTrayCommand = new RelayCommand(() =>
            {
                if (_openSecondaryTray != null) _openSecondaryTray();
            });
            ToggleTempReleaseAllCommand = new RelayCommand(() =>
            {
                if (_manager != null)
                {
                    _manager.ToggleTemporaryReleaseAll();
                    RaiseStatusProperties();
                }
            });
            RestoreAllCommand = new RelayCommand(() =>
            {
                var cfg = _settings.TrayHide.Clone();
                cfg.ProcessNames.Clear();
                _settings.TrayHide = cfg;
                if (_manager != null) _manager.RestoreAll();
                SyncItemStates();
                RaiseStatusProperties();
            });
            RefreshIconsCommand = new RelayCommand(() => _ = ScanIconsAsync());
            RestartAsAdminCommand = new RelayCommand(RestartElevated);
            SecondaryTrayHotkey = new HotkeyViewModel(settings.SecondaryTrayHotkey, h => settings.SecondaryTrayHotkey = h);
            TrayTempReleaseHotkey = new HotkeyViewModel(settings.TrayTempReleaseHotkey, h => settings.TrayTempReleaseHotkey = h);

            SystemTrayManager.HiddenStateChanged += OnHiddenStateChanged;
            _settings.TrayHideSettingsChanged += OnSettingsChanged;

            _ = ScanIconsAsync();
        }

        private void OnHiddenStateChanged()
        {
            RunOnUi(() =>
            {
                if (_disposed) return;
                SyncItemStates();
                RaiseStatusProperties();
            });
        }

        private void OnSettingsChanged()
        {
            RunOnUi(() =>
            {
                if (_disposed) return;
                RaisePropertyChanged(nameof(IsEnabled));
                RaisePropertyChanged(nameof(EnableResidentMonitor));
                SyncItemStates();
                RebuildOfflineItems();
                RaiseStatusProperties();
            });
        }

        private async Task ScanIconsAsync()
        {
            if (_isScanning || _disposed) return;
            IsScanning = true;

            try
            {
                var icons = await Task.Run(() => SystemTrayManager.EnumerateIcons(true));
                if (_disposed) return;

                var cfg = _settings.TrayHide;
                var selectedSet = new HashSet<string>(cfg.ProcessNames ?? new List<string>(), StringComparer.OrdinalIgnoreCase);

                var grouped = icons
                    .Where(i => !string.IsNullOrWhiteSpace(i.ProcessName))
                    .GroupBy(i => i.ProcessName, StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(g => selectedSet.Contains(g.Key))
                    .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

                _allRunningItems.Clear();
                foreach (var grp in grouped)
                {
                    var first = grp.OrderByDescending(x => x.IsHidden)
                                   .ThenByDescending(x => x.IconBgra != null)
                                   .First();

                    string exePath = !string.IsNullOrWhiteSpace(first.ExePath)
                        ? first.ExePath
                        : cfg.GetKnownExePath(first.ProcessName);
                    string friendly = TrayNativeMethods.ResolveAppFriendlyName(
                        first.ProcessName,
                        string.IsNullOrWhiteSpace(exePath) ? null : exePath);
                    var bmp = SecondaryTrayItem.CreateFrozenIconSource(first.IconWidth, first.IconHeight, first.IconBgra);

                    bool isHidden = grp.Any(x => x.IsHidden);
                    bool antiFlicker = SystemTrayManager.IsProcessAntiFlickerSuppressed(first.ProcessName);
                    string failReason = antiFlicker
                        ? SystemTrayManager.GetAntiFlickerReason(first.ProcessName)
                        : SystemTrayManager.GetLastModifyFailure(first.ProcessName);

                    _allRunningItems.Add(new TrayIconListItemViewModel(
                        first.ProcessName,
                        friendly,
                        first.DisplayText,
                        exePath,
                        grp.All(x => x.InOverflow),
                        bmp,
                        selectedSet.Contains(first.ProcessName),
                        isHidden,
                        antiFlicker,
                        failReason,
                        OnToggleProcess,
                        OnResetAntiFlicker));
                }

                ApplyFilter();
                RebuildOfflineItems();
                RaiseStatusProperties();
            }
            catch
            {
            }
            finally
            {
                if (!_disposed)
                {
                    IsScanning = false;
                    RaisePropertyChanged(nameof(ShowEmptyRunningHint));
                }
            }
        }

        private void ApplyFilter()
        {
            RunningTrayItems.Clear();
            string query = (_searchText ?? string.Empty).Trim();
            foreach (var item in _allRunningItems)
            {
                if (query.Length == 0 ||
                    TrayNativeMethods.ContainsIgnoreCase(item.DisplayName, query) ||
                    TrayNativeMethods.ContainsIgnoreCase(item.ProcessName, query) ||
                    TrayNativeMethods.ContainsIgnoreCase(item.Tooltip, query))
                {
                    RunningTrayItems.Add(item);
                }
            }
            RaisePropertyChanged(nameof(HasRunningItems));
            RaisePropertyChanged(nameof(ShowEmptyRunningHint));
        }

        private void RebuildOfflineItems()
        {
            ConfiguredOfflineItems.Clear();
            var cfg = _settings.TrayHide;
            if (cfg.ProcessNames == null)
            {
                RaisePropertyChanged(nameof(HasOfflineItems));
                return;
            }

            var runningSet = new HashSet<string>(_allRunningItems.Select(x => x.ProcessName), StringComparer.OrdinalIgnoreCase);
            foreach (string proc in cfg.ProcessNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            {
                if (runningSet.Contains(proc)) continue;
                string exe = cfg.GetKnownExePath(proc);
                string friendly = TrayNativeMethods.ResolveAppFriendlyName(proc, string.IsNullOrWhiteSpace(exe) ? null : exe);
                ConfiguredOfflineItems.Add(new TrayOfflineProcessViewModel(proc, friendly, RemoveOfflineProcess));
            }
            RaisePropertyChanged(nameof(HasOfflineItems));
        }

        private void SyncItemStates()
        {
            var cfg = _settings.TrayHide;
            var selectedSet = new HashSet<string>(cfg.ProcessNames ?? new List<string>(), StringComparer.OrdinalIgnoreCase);

            foreach (var item in _allRunningItems)
            {
                item.SyncSelectedSilent(selectedSet.Contains(item.ProcessName));
                bool antiFlicker = SystemTrayManager.IsProcessAntiFlickerSuppressed(item.ProcessName);
                item.IsAntiFlickerSuppressed = antiFlicker;
                item.FailureReason = antiFlicker
                    ? SystemTrayManager.GetAntiFlickerReason(item.ProcessName)
                    : SystemTrayManager.GetLastModifyFailure(item.ProcessName);
            }

            var hiddenProcs = new HashSet<string>(
                SystemTrayManager.GetSecondaryTrayItemsStatic(cfg)
                    .Where(x => x.IsRunning && !x.IsTemporarilyReleased)
                    .Select(x => x.ProcessName),
                StringComparer.OrdinalIgnoreCase);

            foreach (var item in _allRunningItems)
            {
                item.IsCurrentlyHidden = hiddenProcs.Contains(item.ProcessName);
            }
        }

        private void OnToggleProcess(string processName, bool hide, string exePath)
        {
            var cfg = _settings.TrayHide.Clone();
            string clean = TrayHideSettings.CleanProcessName(processName);
            if (clean.Length == 0) return;

            if (hide)
            {
                if (!cfg.ProcessNames.Contains(clean, StringComparer.OrdinalIgnoreCase))
                {
                    cfg.ProcessNames.Add(clean);
                }
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    cfg.SetKnownExePath(clean, exePath);
                }
            }
            else
            {
                cfg.ProcessNames.RemoveAll(n => string.Equals(n, clean, StringComparison.OrdinalIgnoreCase));
            }

            _settings.TrayHide = cfg;
            RaiseStatusProperties();
        }

        private void RemoveOfflineProcess(string processName)
        {
            OnToggleProcess(processName, false, null);
        }

        private void OnResetAntiFlicker(string processName)
        {
            SystemTrayManager.ResetAntiFlickerForProcess(processName);
            SyncItemStates();
            RaiseStatusProperties();
        }

        private void RaiseStatusProperties()
        {
            RaisePropertyChanged(nameof(StatusSummaryText));
            RaisePropertyChanged(nameof(ToggleTempReleaseButtonText));
            RaisePropertyChanged(nameof(CanToggleTempRelease));
            RaisePropertyChanged(nameof(CanRestoreAll));
            RaisePropertyChanged(nameof(ElevationWarningVisible));
        }

        private static void RestartElevated()
        {
            try
            {
                string exe = Process.GetCurrentProcess().MainModule.FileName;
                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    UseShellExecute = true,
                    Verb = "runas"
                });
                Application.Current.Shutdown();
            }
            catch
            {
                // 用户取消 UAC 提权
            }
        }

        public override bool NavigatingFrom(NavigationCookie cookie)
        {
            SecondaryTrayHotkey.CommitPendingChanges();
            TrayTempReleaseHotkey.CommitPendingChanges();
            return base.NavigatingFrom(cookie);
        }

        private static void RunOnUi(Action action)
        {
            var dispatcher = Application.Current != null ? Application.Current.Dispatcher : null;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                dispatcher.BeginInvoke(action);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            SecondaryTrayHotkey.CommitPendingChanges();
            TrayTempReleaseHotkey.CommitPendingChanges();
            SystemTrayManager.HiddenStateChanged -= OnHiddenStateChanged;
            _settings.TrayHideSettingsChanged -= OnSettingsChanged;
        }
    }
}
