using EarTrumpet.DataModel.ContextMenu;
using EarTrumpet.UI.Helpers;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace EarTrumpet.UI.ViewModels
{
    public sealed class BulkObservableCollection<T> : ObservableCollection<T>
    {
        private bool _suppressNotification;

        public void ReplaceAll(IEnumerable<T> items)
        {
            _suppressNotification = true;
            try
            {
                Items.Clear();
                if (items != null)
                {
                    foreach (var item in items)
                    {
                        Items.Add(item);
                    }
                }
            }
            finally
            {
                _suppressNotification = false;
            }

            OnPropertyChanged(new PropertyChangedEventArgs("Count"));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }

        public void AddRange(IEnumerable<T> items)
        {
            if (items == null)
            {
                return;
            }

            bool added = false;
            _suppressNotification = true;
            try
            {
                foreach (var item in items)
                {
                    Items.Add(item);
                    added = true;
                }
            }
            finally
            {
                _suppressNotification = false;
            }

            if (added)
            {
                OnPropertyChanged(new PropertyChangedEventArgs("Count"));
                OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
                OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
            }
        }

        protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
        {
            if (!_suppressNotification)
            {
                base.OnCollectionChanged(e);
            }
        }

        protected override void OnPropertyChanged(PropertyChangedEventArgs e)
        {
            if (!_suppressNotification)
            {
                base.OnPropertyChanged(e);
            }
        }
    }
    public sealed class ContextMenuCategoryOption
    {
        public ContextMenuCategory Category { get; set; }
        public string Label { get; set; }

        public override string ToString() => Label;
    }

    public sealed class CustomContextMenuPositionOption
    {
        public CustomContextMenuPosition Position { get; set; }
        public string Label { get; set; }

        public override string ToString() => Label;
    }

    public sealed class SettingsContextMenuPageViewModel : SettingsPageViewModel, IDisposable
    {
        private readonly ContextMenuService _service;
        private readonly CustomContextMenuService _customService = new CustomContextMenuService();
        private readonly ContextMenuSoftwareAnalyzer _softwareAnalyzer = new ContextMenuSoftwareAnalyzer();
        private readonly Action<string, string, string, string, Action> _showConfirmDialog;
        private readonly Action<string, string, string, string, string, Action, Action> _showThreeButtonDialog;
        private const int AutoExpandMaxItems = 45;
        private const int FlatInitialChunkSize = 24;
        private const int FlatChunkSize = 32;
        private const int ExpandAllInitialCount = 3;
        private const int ExpandAllChunkSize = 2;

        private readonly List<ContextMenuItemViewModel> _allItems = new List<ContextMenuItemViewModel>();
        private readonly List<ContextMenuItemViewModel> _analyzedItems = new List<ContextMenuItemViewModel>();
        private List<ContextMenuItemViewModel> _filteredList = new List<ContextMenuItemViewModel>();
        private IReadOnlyList<ContextMenuBackupRecord> _backupHistoryCache = new ContextMenuBackupRecord[0];
        private bool _backupItemsDirty = true;
        private readonly DispatcherTimer _searchDebounceTimer;
        private CancellationTokenSource _scanCts;
        private Task _activeRefreshTask;
        private bool _hasLoadedOnce;
        private bool _wasFilterActive;
        private bool _isSearchComposing;
        private int _flatRenderVersion;
        private int _expandAllVersion;
        private bool _isSyncingWin11Switch;
        private bool _disposed;

        public ObservableCollection<ContextMenuCategoryOption> CategoryOptions { get; } = new ObservableCollection<ContextMenuCategoryOption>
        {
            new ContextMenuCategoryOption { Category = ContextMenuCategory.All, Label = "全部分类" },
            new ContextMenuCategoryOption { Category = ContextMenuCategory.OrphanedOnly, Label = "已失效 / 卸载残留" },
            new ContextMenuCategoryOption { Category = ContextMenuCategory.Win11Modern, Label = "Win11 现代菜单" },
            new ContextMenuCategoryOption { Category = ContextMenuCategory.File, Label = "文件 (*)" },
            new ContextMenuCategoryOption { Category = ContextMenuCategory.Folder, Label = "文件夹 (Folder / Directory)" },
            new ContextMenuCategoryOption { Category = ContextMenuCategory.Background, Label = "目录与桌面空白处" },
            new ContextMenuCategoryOption { Category = ContextMenuCategory.DriveAndAll, Label = "磁盘与所有对象" },
            new ContextMenuCategoryOption { Category = ContextMenuCategory.FileTypeSpecific, Label = "特定文件格式" },
            new ContextMenuCategoryOption { Category = ContextMenuCategory.ShellNew, Label = "新建菜单 (ShellNew)" },
            new ContextMenuCategoryOption { Category = ContextMenuCategory.SendTo, Label = "发送到 (SendTo)" },
            new ContextMenuCategoryOption { Category = ContextMenuCategory.OpenWith, Label = "打开方式 (Applications)" },
            new ContextMenuCategoryOption { Category = ContextMenuCategory.DisabledOnly, Label = "仅看已禁用" }
        };

        public BulkObservableCollection<ContextMenuItemViewModel> FilteredItems { get; } = new BulkObservableCollection<ContextMenuItemViewModel>();
        public BulkObservableCollection<ContextMenuSoftwareGroupViewModel> SoftwareGroups { get; } = new BulkObservableCollection<ContextMenuSoftwareGroupViewModel>();
        public BulkObservableCollection<ContextMenuBackupItemViewModel> BackupItems { get; } = new BulkObservableCollection<ContextMenuBackupItemViewModel>();
        public BulkObservableCollection<CustomContextMenuItemViewModel> CustomItems { get; } = new BulkObservableCollection<CustomContextMenuItemViewModel>();

        public ObservableCollection<CustomContextMenuPositionOption> CustomEditorPositionOptions { get; } = new ObservableCollection<CustomContextMenuPositionOption>
        {
            new CustomContextMenuPositionOption { Position = CustomContextMenuPosition.Default, Label = "默认位置" },
            new CustomContextMenuPositionOption { Position = CustomContextMenuPosition.Top, Label = "置顶 (Top)" },
            new CustomContextMenuPositionOption { Position = CustomContextMenuPosition.Bottom, Label = "置底 (Bottom)" }
        };

        private string _editingCustomItemId;
        private string _editingReplacedSystemClsid;
        private string _editingReplacedSystemName;

        public bool HasCustomItems => CustomItems.Count > 0;
        public bool IsSystemTerminalReplaced => CustomContextMenuService.IsSystemWindowsTerminalBlocked();
        public string CustomMenuSummaryText
        {
            get
            {
                if (CustomItems.Count == 0)
                {
                    return "添加常用右键菜单项（免 UAC 写入 HKCU，支持管理员运行、快捷预设与一键还原）。";
                }
                string suffix = IsSystemTerminalReplaced ? " · 已替换系统原版「在终端中打开」" : string.Empty;
                return $"已添加 {CustomItems.Count} 个自定义右键菜单项{suffix}";
            }
        }

        private bool _isCustomEditorOpen;
        public bool IsCustomEditorOpen
        {
            get => _isCustomEditorOpen;
            set
            {
                if (_isCustomEditorOpen != value)
                {
                    _isCustomEditorOpen = value;
                    RaisePropertyChanged(nameof(IsCustomEditorOpen));
                }
            }
        }

        public bool IsCustomEditorEditing => !string.IsNullOrEmpty(_editingCustomItemId);
        public string CustomEditorTitle => IsCustomEditorEditing ? "编辑自定义右键菜单项" : "添加自定义右键菜单项";

        private string _customEditorDisplayName = string.Empty;
        public string CustomEditorDisplayName
        {
            get => _customEditorDisplayName;
            set
            {
                if (_customEditorDisplayName != value)
                {
                    _customEditorDisplayName = value ?? string.Empty;
                    RaisePropertyChanged(nameof(CustomEditorDisplayName));
                }
            }
        }

        private string _customEditorTargetExe = string.Empty;
        public string CustomEditorTargetExe
        {
            get => _customEditorTargetExe;
            set
            {
                if (_customEditorTargetExe != value)
                {
                    _customEditorTargetExe = value ?? string.Empty;
                    RaisePropertyChanged(nameof(CustomEditorTargetExe));
                    RaisePropertyChanged(nameof(ShowCustomEditorReplaceTerminalOption));
                }
            }
        }

        private string _customEditorArguments = string.Empty;
        public string CustomEditorArguments
        {
            get => _customEditorArguments;
            set
            {
                if (_customEditorArguments != value)
                {
                    _customEditorArguments = value ?? string.Empty;
                    RaisePropertyChanged(nameof(CustomEditorArguments));
                }
            }
        }

        private string _customEditorIconPath = string.Empty;
        public string CustomEditorIconPath
        {
            get => _customEditorIconPath;
            set
            {
                if (_customEditorIconPath != value)
                {
                    _customEditorIconPath = value ?? string.Empty;
                    RaisePropertyChanged(nameof(CustomEditorIconPath));
                }
            }
        }

        private bool _customEditorSceneDirBg = true;
        public bool CustomEditorSceneDirBg
        {
            get => _customEditorSceneDirBg;
            set
            {
                if (_customEditorSceneDirBg != value)
                {
                    _customEditorSceneDirBg = value;
                    RaisePropertyChanged(nameof(CustomEditorSceneDirBg));
                    if (value && _customEditorSceneDesktopOnly)
                    {
                        _customEditorSceneDesktopOnly = false;
                        RaisePropertyChanged(nameof(CustomEditorSceneDesktopOnly));
                    }
                }
            }
        }

        private bool _customEditorSceneDesktopOnly;
        public bool CustomEditorSceneDesktopOnly
        {
            get => _customEditorSceneDesktopOnly;
            set
            {
                if (_customEditorSceneDesktopOnly != value)
                {
                    _customEditorSceneDesktopOnly = value;
                    RaisePropertyChanged(nameof(CustomEditorSceneDesktopOnly));
                    if (value && _customEditorSceneDirBg)
                    {
                        _customEditorSceneDirBg = false;
                        RaisePropertyChanged(nameof(CustomEditorSceneDirBg));
                    }
                }
            }
        }

        private bool _customEditorSceneDirectory;
        public bool CustomEditorSceneDirectory
        {
            get => _customEditorSceneDirectory;
            set
            {
                if (_customEditorSceneDirectory != value)
                {
                    _customEditorSceneDirectory = value;
                    RaisePropertyChanged(nameof(CustomEditorSceneDirectory));
                }
            }
        }

        private bool _customEditorSceneFile;
        public bool CustomEditorSceneFile
        {
            get => _customEditorSceneFile;
            set
            {
                if (_customEditorSceneFile != value)
                {
                    _customEditorSceneFile = value;
                    RaisePropertyChanged(nameof(CustomEditorSceneFile));
                }
            }
        }

        private bool _customEditorSceneDrive;
        public bool CustomEditorSceneDrive
        {
            get => _customEditorSceneDrive;
            set
            {
                if (_customEditorSceneDrive != value)
                {
                    _customEditorSceneDrive = value;
                    RaisePropertyChanged(nameof(CustomEditorSceneDrive));
                }
            }
        }

        private bool _customEditorRunAsAdmin;
        public bool CustomEditorRunAsAdmin
        {
            get => _customEditorRunAsAdmin;
            set
            {
                if (_customEditorRunAsAdmin != value)
                {
                    _customEditorRunAsAdmin = value;
                    RaisePropertyChanged(nameof(CustomEditorRunAsAdmin));
                }
            }
        }

        private bool _customEditorShiftOnly;
        public bool CustomEditorShiftOnly
        {
            get => _customEditorShiftOnly;
            set
            {
                if (_customEditorShiftOnly != value)
                {
                    _customEditorShiftOnly = value;
                    RaisePropertyChanged(nameof(CustomEditorShiftOnly));
                }
            }
        }

        private CustomContextMenuPositionOption _selectedCustomEditorPosition;
        public CustomContextMenuPositionOption SelectedCustomEditorPosition
        {
            get => _selectedCustomEditorPosition;
            set
            {
                if (_selectedCustomEditorPosition != value && value != null)
                {
                    _selectedCustomEditorPosition = value;
                    RaisePropertyChanged(nameof(SelectedCustomEditorPosition));
                }
            }
        }

        private bool _customEditorReplaceSystemTerminal;
        public bool CustomEditorReplaceSystemTerminal
        {
            get => _customEditorReplaceSystemTerminal;
            set
            {
                if (_customEditorReplaceSystemTerminal != value)
                {
                    _customEditorReplaceSystemTerminal = value;
                    RaisePropertyChanged(nameof(CustomEditorReplaceSystemTerminal));
                }
            }
        }

        public bool ShowCustomEditorReplaceTerminalOption =>
            CustomContextMenuService.IsWindowsTerminalTarget(_customEditorTargetExe) ||
            !string.IsNullOrWhiteSpace(_editingReplacedSystemClsid);

        private string _customEditorErrorText = string.Empty;
        public string CustomEditorErrorText
        {
            get => _customEditorErrorText;
            set
            {
                if (_customEditorErrorText != value)
                {
                    _customEditorErrorText = value ?? string.Empty;
                    RaisePropertyChanged(nameof(CustomEditorErrorText));
                    RaisePropertyChanged(nameof(HasCustomEditorError));
                }
            }
        }

        public bool HasCustomEditorError => !string.IsNullOrEmpty(_customEditorErrorText);

        private readonly HashSet<string> _manualExpandedGroupKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private bool _isGroupedBySoftware = true;
        public bool IsGroupedBySoftware
        {
            get => _isGroupedBySoftware;
            set
            {
                if (_isGroupedBySoftware != value)
                {
                    _isGroupedBySoftware = value;
                    _flatRenderVersion++;
                    _expandAllVersion++;
                    RaisePropertyChanged(nameof(IsGroupedBySoftware));
                    RaisePropertyChanged(nameof(IsFlatView));
                    RaisePropertyChanged(nameof(ViewModeButtonText));

                    if (_isGroupedBySoftware)
                    {
                        if (FilteredItems.Count > 0)
                        {
                            FilteredItems.Clear();
                        }
                    }
                    else
                    {
                        RenderFlatItemsChunked();
                    }
                }
            }
        }

        public bool IsFlatView => !_isGroupedBySoftware;
        public string ViewModeButtonText => _isGroupedBySoftware ? "平铺列表" : "按软件分组";

        private ContextMenuCategoryOption _selectedCategory;
        public ContextMenuCategoryOption SelectedCategory
        {
            get => _selectedCategory;
            set
            {
                if (_selectedCategory != value && value != null)
                {
                    _selectedCategory = value;
                    RaisePropertyChanged(nameof(SelectedCategory));
                    ApplyFilter();
                }
            }
        }

        public bool IsSearchComposing
        {
            get => _isSearchComposing;
            set
            {
                if (_isSearchComposing != value)
                {
                    _isSearchComposing = value;
                    if (!value && _searchDebounceTimer.IsEnabled)
                    {
                        // 选词上屏后缩短防抖等待并立即触发过滤
                        _searchDebounceTimer.Stop();
                        _searchDebounceTimer.Interval = TimeSpan.FromMilliseconds(30);
                        _searchDebounceTimer.Start();
                    }
                }
            }
        }

        private string _searchText = string.Empty;
        public string SearchText
        {
            get => _searchText;
            set
            {
                if (_searchText != value)
                {
                    _searchText = value ?? string.Empty;
                    RaisePropertyChanged(nameof(SearchText));
                    RaisePropertyChanged(nameof(HasSearchText));
                    _searchDebounceTimer.Stop();
                    if (string.IsNullOrEmpty(_searchText))
                    {
                        // 异步微延迟清空列表，确保当前帧输入框与退格光标立刻响应
                        _searchDebounceTimer.Interval = TimeSpan.FromMilliseconds(16);
                    }
                    else
                    {
                        _searchDebounceTimer.Interval = TimeSpan.FromMilliseconds(_isSearchComposing ? 320 : 110);
                    }
                    _searchDebounceTimer.Start();
                }
            }
        }

        public bool HasSearchText => !string.IsNullOrEmpty(_searchText);

        private bool _isLoading;
        public bool IsLoading
        {
            get => _isLoading;
            set
            {
                if (_isLoading != value)
                {
                    _isLoading = value;
                    RaisePropertyChanged(nameof(IsLoading));
                    RaisePropertyChanged(nameof(CanRefresh));
                    RaisePropertyChanged(nameof(RefreshButtonText));
                }
            }
        }

        private bool _isBusy;
        public bool IsBusy
        {
            get => _isBusy;
            set
            {
                if (_isBusy != value)
                {
                    _isBusy = value;
                    RaisePropertyChanged(nameof(IsBusy));
                    RaisePropertyChanged(nameof(CanRefresh));
                }
            }
        }

        public bool CanRefresh => !_isLoading && !_isBusy;
        public string RefreshButtonText => _isLoading ? "正在扫描..." : "重新扫描";

        private bool _needsExplorerRestart;
        public bool NeedsExplorerRestart
        {
            get => _needsExplorerRestart;
            set
            {
                if (_needsExplorerRestart != value)
                {
                    _needsExplorerRestart = value;
                    RaisePropertyChanged(nameof(NeedsExplorerRestart));
                }
            }
        }

        private bool _isBackupSectionExpanded;
        public bool IsBackupSectionExpanded
        {
            get => _isBackupSectionExpanded;
            set
            {
                if (_isBackupSectionExpanded != value)
                {
                    _isBackupSectionExpanded = value;
                    if (value && _backupItemsDirty)
                    {
                        MaterializeBackupItems();
                    }
                    RaisePropertyChanged(nameof(IsBackupSectionExpanded));
                    RaisePropertyChanged(nameof(BackupToggleButtonText));
                }
            }
        }

        public string BackupToggleButtonText => IsBackupSectionExpanded ? "收起历史" : "查看历史";

        private string _statusMessage = "点击进入页面后自动扫描本机右键菜单。";
        public string StatusMessage
        {
            get => _statusMessage;
            set
            {
                if (_statusMessage != value)
                {
                    _statusMessage = value;
                    RaisePropertyChanged(nameof(StatusMessage));
                }
            }
        }

        private string _summaryText = "尚未扫描";
        public string SummaryText
        {
            get => _summaryText;
            set
            {
                if (_summaryText != value)
                {
                    _summaryText = value;
                    RaisePropertyChanged(nameof(SummaryText));
                }
            }
        }

        public bool IsWindows11 { get; }

        private bool _isWin11ClassicMenuEnabled;
        public bool IsWin11ClassicMenuEnabled
        {
            get => _isWin11ClassicMenuEnabled;
            set
            {
                if (_isSyncingWin11Switch || _isWin11ClassicMenuEnabled == value)
                {
                    return;
                }
                HandleWin11ClassicToggleAsync(value);
            }
        }

        private int _pendingRestoreCount;
        public int PendingRestoreCount
        {
            get => _pendingRestoreCount;
            set
            {
                if (_pendingRestoreCount != value)
                {
                    _pendingRestoreCount = value;
                    RaisePropertyChanged(nameof(PendingRestoreCount));
                    RaisePropertyChanged(nameof(HasPendingRestores));
                    RaisePropertyChanged(nameof(BackupSummaryText));
                }
            }
        }

        public bool HasPendingRestores => _pendingRestoreCount > 0;

        public string BackupSummaryText =>
            _pendingRestoreCount > 0
                ? $"已自动记录 {_pendingRestoreCount} 条可还原更改（支持单条或一键全部还原）"
                : $"共 {_backupHistoryCache.Count} 条历史记录，当前全部处于原始/已还原状态";

        private int _orphanedCount;
        public int OrphanedCount
        {
            get => _orphanedCount;
            set
            {
                if (_orphanedCount != value)
                {
                    _orphanedCount = value;
                    RaisePropertyChanged(nameof(OrphanedCount));
                    RaisePropertyChanged(nameof(HasOrphanedItems));
                    RaisePropertyChanged(nameof(OrphanedBannerText));
                }
            }
        }

        public bool HasOrphanedItems => _orphanedCount > 0;

        public string OrphanedBannerText
        {
            get
            {
                if (_orphanedCount <= 0)
                {
                    return string.Empty;
                }

                var sampleNames = _allItems
                    .Where(i => i.IsOrphaned)
                    .Select(i => i.DisplayName)
                    .Distinct()
                    .Take(3)
                    .ToList();
                string samples = sampleNames.Count > 0 ? "（如 " + string.Join("、", sampleNames) + "）" : string.Empty;
                return $"检测到 {_orphanedCount} 个已卸载软件或失效的右键菜单残留{samples}，清理前会自动备份。";
            }
        }

        public bool IsFilteredEmpty => !IsLoading && _filteredList.Count == 0;

        private bool _isSoftwareFilterActive;
        public bool IsSoftwareFilterActive
        {
            get => _isSoftwareFilterActive;
            set
            {
                if (_isSoftwareFilterActive != value)
                {
                    _isSoftwareFilterActive = value;
                    RaisePropertyChanged(nameof(IsSoftwareFilterActive));
                    RaisePropertyChanged(nameof(SoftwareAnalysisSummary));
                    RaisePropertyChanged(nameof(HasAnalyzedEnabledItems));
                }
            }
        }

        private string _analyzedSoftwareName;
        public string AnalyzedSoftwareName
        {
            get => _analyzedSoftwareName;
            set
            {
                if (_analyzedSoftwareName != value)
                {
                    _analyzedSoftwareName = value;
                    RaisePropertyChanged(nameof(AnalyzedSoftwareName));
                    RaisePropertyChanged(nameof(SoftwareAnalysisSummary));
                }
            }
        }

        private string _analyzedSoftwarePath;
        public string AnalyzedSoftwarePath
        {
            get => _analyzedSoftwarePath;
            set
            {
                if (_analyzedSoftwarePath != value)
                {
                    _analyzedSoftwarePath = value;
                    RaisePropertyChanged(nameof(AnalyzedSoftwarePath));
                }
            }
        }

        public string SoftwareAnalysisSummary
        {
            get
            {
                if (!IsSoftwareFilterActive)
                {
                    return "选择任意软件的 .exe（或快捷方式），自动扫描并聚合该软件注册的全部右键菜单。";
                }

                int enabledCount = _analyzedItems.Count(i => i.IsEnabled);
                return $"已锁定「{AnalyzedSoftwareName}」· 命中 {_analyzedItems.Count} 项（已启用 {enabledCount} 项）";
            }
        }

        public bool HasAnalyzedEnabledItems =>
            IsSoftwareFilterActive && _analyzedItems.Any(i => i.IsEnabled && !i.IsProtected);

        public ICommand RefreshCommand { get; }
        public ICommand RestartExplorerCommand { get; }
        public ICommand ToggleBackupSectionCommand { get; }
        public ICommand RestoreAllCommand { get; }
        public ICommand OpenBackupFolderCommand { get; }
        public ICommand ClearSearchCommand { get; }
        public ICommand ShowOrphanedCommand { get; }
        public ICommand CleanupOrphanedCommand { get; }
        public ICommand AnalyzeSoftwareCommand { get; }
        public ICommand ClearSoftwareAnalysisCommand { get; }
        public ICommand DisableAnalyzedSoftwareCommand { get; }
        public ICommand ToggleViewModeCommand { get; }
        public ICommand ExpandAllGroupsCommand { get; }
        public ICommand CollapseAllGroupsCommand { get; }
        public ICommand OpenNewCustomEditorCommand { get; }
        public ICommand PresetAdminTerminalCommand { get; }
        public ICommand PresetAdminPowerShellCommand { get; }
        public ICommand PresetAdminCmdCommand { get; }
        public ICommand PresetNotepadCommand { get; }
        public ICommand PresetPickAppCommand { get; }
        public ICommand BrowseCustomTargetExeCommand { get; }
        public ICommand BrowseCustomIconCommand { get; }
        public ICommand SaveCustomItemCommand { get; }
        public ICommand CancelCustomEditorCommand { get; }

        public SettingsContextMenuPageViewModel(
            Action<string, string, string, string, Action> showConfirmDialog,
            Action<string, string, string, string, string, Action, Action> showThreeButtonDialog = null) : base(null)
        {
            _service = new ContextMenuService();
            _showConfirmDialog = showConfirmDialog;
            _showThreeButtonDialog = showThreeButtonDialog;
            _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _searchDebounceTimer.Tick += (_, __) =>
            {
                _searchDebounceTimer.Stop();
                if (!_disposed)
                {
                    ApplyFilter();
                }
            };

            Title = "右键菜单";
            Glyph = "\xE8FD";
            IsWindows11 = _service.IsWin11();
            _isWin11ClassicMenuEnabled = IsWindows11 && _service.IsWin11ClassicMenuEnabled();
            _selectedCategory = CategoryOptions[0];

            RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
            RestartExplorerCommand = new RelayCommand(ExecuteRestartExplorer);
            ToggleBackupSectionCommand = new RelayCommand(() => IsBackupSectionExpanded = !IsBackupSectionExpanded);
            RestoreAllCommand = new RelayCommand(ConfirmRestoreAll);
            OpenBackupFolderCommand = new RelayCommand(() => _service.OpenBackupFolder());
            ClearSearchCommand = new RelayCommand(() => SearchText = string.Empty);
            ShowOrphanedCommand = new RelayCommand(ShowOrphanedCategory);
            CleanupOrphanedCommand = new RelayCommand(ConfirmCleanupOrphaned);
            AnalyzeSoftwareCommand = new RelayCommand(PickAndAnalyzeSoftware);
            ClearSoftwareAnalysisCommand = new RelayCommand(ClearSoftwareAnalysis);
            DisableAnalyzedSoftwareCommand = new RelayCommand(ConfirmDisableAnalyzedSoftware);
            ToggleViewModeCommand = new RelayCommand(() => IsGroupedBySoftware = !IsGroupedBySoftware);
            ExpandAllGroupsCommand = new RelayCommand(ExpandAllGroups);
            CollapseAllGroupsCommand = new RelayCommand(CollapseAllGroups);

            _selectedCustomEditorPosition = CustomEditorPositionOptions[0];
            OpenNewCustomEditorCommand = new RelayCommand(OpenNewCustomEditor);
            PresetAdminTerminalCommand = new RelayCommand(() => ApplyCustomPreset(CustomContextMenuService.CreatePresetAdminTerminal(), replaceTerminalDefault: true));
            PresetAdminPowerShellCommand = new RelayCommand(() => ApplyCustomPreset(CustomContextMenuService.CreatePresetAdminPowerShell(), replaceTerminalDefault: false));
            PresetAdminCmdCommand = new RelayCommand(() => ApplyCustomPreset(CustomContextMenuService.CreatePresetAdminCmd(), replaceTerminalDefault: false));
            PresetNotepadCommand = new RelayCommand(() => ApplyCustomPreset(CustomContextMenuService.CreatePresetNotepad(), replaceTerminalDefault: false));
            PresetPickAppCommand = new RelayCommand(PickAppForCustomPreset);
            BrowseCustomTargetExeCommand = new RelayCommand(BrowseCustomTargetExe);
            BrowseCustomIconCommand = new RelayCommand(BrowseCustomIcon);
            SaveCustomItemCommand = new RelayCommand(() => _ = SaveCustomItemAsync());
            CancelCustomEditorCommand = new RelayCommand(CancelCustomEditor);

            ReloadCustomItems();
            StartBackgroundPrewarmAsync();
        }

        private async void StartBackgroundPrewarmAsync()
        {
            try
            {
                await Task.Delay(150);
                if (_disposed || _hasLoadedOnce || _activeRefreshTask != null)
                {
                    return;
                }
                _hasLoadedOnce = true;
                await RefreshAsync();
            }
            catch
            {
            }
        }

        public override void NavigatedTo()
        {
            if (!_hasLoadedOnce)
            {
                _hasLoadedOnce = true;
                if (_activeRefreshTask == null)
                {
                    var dispatcher = Application.Current != null ? Application.Current.Dispatcher : null;
                    if (dispatcher != null && !dispatcher.HasShutdownStarted)
                    {
                        var op = dispatcher.BeginInvoke(
                            DispatcherPriority.Background,
                            new Action(() =>
                            {
                                if (!_disposed && _activeRefreshTask == null)
                                {
                                    var _ = RefreshAsync();
                                }
                            }));
                        GC.KeepAlive(op);
                    }
                    else
                    {
                        var _ = RefreshAsync();
                    }
                }
            }
        }

        public Task RefreshAsync()
        {
            var task = RefreshInternalAsync();
            _activeRefreshTask = task;
            return task;
        }

        private async Task RefreshInternalAsync()
        {
            if (_disposed)
            {
                return;
            }

            if (_scanCts != null)
            {
                _scanCts.Cancel();
                _scanCts.Dispose();
            }
            _scanCts = new CancellationTokenSource();
            var ct = _scanCts.Token;

            IsLoading = true;
            StatusMessage = "正在扫描本机右键菜单与系统扩展...";

            try
            {
                var entries = await _service.ScanAsync(ct);
                if (ct.IsCancellationRequested || _disposed)
                {
                    return;
                }

                // 在后台线程完成 ViewModel 构造、搜索索引预热、分组图标预加载以及备份/自定义项读取
                var prep = await Task.Run(() =>
                {
                    var builtItems = new List<ContextMenuItemViewModel>(entries.Count);
                    var seenIconGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    for (int i = 0; i < entries.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var entry = entries[i];
                        var vm = new ContextMenuItemViewModel(
                            entry,
                            OnItemToggleAsync,
                            OnItemDeleteRequested,
                            OnItemExportRequested);
                        vm.EnsureSearchIndex();
                        builtItems.Add(vm);

                        string groupKey = string.IsNullOrWhiteSpace(entry.SoftwareGroupKey)
                            ? ContextMenuSoftwareAnalyzer.OtherGroupKey
                            : entry.SoftwareGroupKey;
                        if (seenIconGroups.Add(groupKey))
                        {
                            string iconLoc = !string.IsNullOrWhiteSpace(entry.SoftwareGroupIconLocation)
                                ? entry.SoftwareGroupIconLocation
                                : entry.IconLocation;
                            ContextMenuNative.LoadWpfIcon(iconLoc, entry.FilePath, entry.FallbackExtension);
                        }
                    }

                    bool win11Classic = IsWindows11 && _service.IsWin11ClassicMenuEnabled();

                    List<CustomContextMenuDefinition> customDefs;
                    try
                    {
                        customDefs = _customService.LoadAll();
                    }
                    catch
                    {
                        customDefs = new List<CustomContextMenuDefinition>();
                    }

                    IReadOnlyList<ContextMenuBackupRecord> history;
                    try
                    {
                        history = _service.GetBackupHistory();
                    }
                    catch
                    {
                        history = new ContextMenuBackupRecord[0];
                    }

                    return new
                    {
                        Items = builtItems,
                        Win11Classic = win11Classic,
                        CustomDefs = customDefs,
                        History = history
                    };
                }, ct);

                if (ct.IsCancellationRequested || _disposed)
                {
                    return;
                }

                // 先让出当前渲染帧，再一次性提交结果，确保切页动画与交互流畅
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (ct.IsCancellationRequested || _disposed)
                {
                    return;
                }

                _allItems.Clear();
                _allItems.AddRange(prep.Items);

                _isSyncingWin11Switch = true;
                _isWin11ClassicMenuEnabled = prep.Win11Classic;
                RaisePropertyChanged(nameof(IsWin11ClassicMenuEnabled));
                _isSyncingWin11Switch = false;

                if (IsSoftwareFilterActive && !string.IsNullOrWhiteSpace(AnalyzedSoftwarePath))
                {
                    var swRes = await _softwareAnalyzer.AnalyzeAsync(
                        AnalyzedSoftwarePath,
                        _allItems.Select(i => i.Entry),
                        ct);
                    if (!ct.IsCancellationRequested && !_disposed)
                    {
                        PopulateAnalyzedItems(swRes);
                    }
                }

                ApplyCustomDefinitions(prep.CustomDefs);
                ReloadBackupHistory(prep.History);
                ApplyFilter();
                StatusMessage = IsSoftwareFilterActive
                    ? $"已刷新「{AnalyzedSoftwareName}」的右键菜单分析，共命中 {_analyzedItems.Count} 项。"
                    : $"扫描完成，共发现 {_allItems.Count} 个右键菜单项目。";
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                StatusMessage = "扫描失败: " + ex.Message;
            }
            finally
            {
                IsLoading = false;
                RaisePropertyChanged(nameof(IsFilteredEmpty));
            }
        }

        private void ApplyFilter()
        {
            _flatRenderVersion++;
            _expandAllVersion++;

            var cat = SelectedCategory != null ? SelectedCategory.Category : ContextMenuCategory.All;
            string q = (_searchText ?? string.Empty).Trim();
            bool isFilterActive = !string.IsNullOrEmpty(q) || IsSoftwareFilterActive;

            // 仅在非筛选状态快照用户手动展开的分组，避免搜索自动展开污染记忆
            if (!_wasFilterActive)
            {
                SyncManualExpandedKeys();
            }
            _wasFilterActive = isFilterActive;

            IEnumerable<ContextMenuItemViewModel> query = IsSoftwareFilterActive ? _analyzedItems : _allItems;
            if (!IsSoftwareFilterActive)
            {
                if (cat == ContextMenuCategory.OrphanedOnly)
                {
                    query = query.Where(i => i.IsOrphaned);
                }
                else if (cat == ContextMenuCategory.DisabledOnly)
                {
                    query = query.Where(i => !i.IsEnabled);
                }
                else if (cat != ContextMenuCategory.All)
                {
                    query = query.Where(i => i.Category == cat);
                }
            }

            if (!string.IsNullOrEmpty(q))
            {
                string[] rawTerms = q.Split(new[] { ' ', '\t', '\u3000' }, StringSplitOptions.RemoveEmptyEntries);
                string[] effectiveTerms = rawTerms
                    .Where(t => !string.IsNullOrEmpty(ContextMenuRegistryHelper.NormalizeForSearch(t)))
                    .ToArray();
                if (effectiveTerms.Length == 0)
                {
                    effectiveTerms = rawTerms;
                }

                var preparedTerms = new PreparedSearchTerm[effectiveTerms.Length];
                for (int i = 0; i < effectiveTerms.Length; i++)
                {
                    preparedTerms[i] = PreparedSearchTerm.Create(effectiveTerms[i]);
                }

                var matched = new List<ContextMenuItemViewModel>();
                foreach (var item in query)
                {
                    bool allMatch = true;
                    for (int i = 0; i < preparedTerms.Length; i++)
                    {
                        if (!item.MatchesSearch(preparedTerms[i]))
                        {
                            allMatch = false;
                            break;
                        }
                    }
                    if (allMatch)
                    {
                        matched.Add(item);
                    }
                }
                _filteredList = matched;
            }
            else
            {
                _filteredList = query.ToList();
            }

            // 宽泛单字符搜索命中大量项时保持折叠，防止瞬间实例化数百个子项
            bool autoExpand = IsSoftwareFilterActive ||
                              (!string.IsNullOrEmpty(q) && _filteredList.Count <= AutoExpandMaxItems);

            if (IsGroupedBySoftware)
            {
                if (FilteredItems.Count > 0)
                {
                    FilteredItems.Clear();
                }
            }
            else
            {
                RenderFlatItemsChunked();
            }

            RebuildSoftwareGroups(_filteredList, autoExpand);
            UpdateSummaryText();
            RaisePropertyChanged(nameof(IsFilteredEmpty));
        }

        private void RenderFlatItemsChunked()
        {
            int version = ++_flatRenderVersion;
            if (_filteredList == null || _filteredList.Count == 0)
            {
                FilteredItems.Clear();
                return;
            }

            int initialCount = Math.Min(FlatInitialChunkSize, _filteredList.Count);
            FilteredItems.ReplaceAll(_filteredList.Take(initialCount));

            if (initialCount >= _filteredList.Count)
            {
                return;
            }

            int offset = initialCount;
            var dispatcher = Application.Current != null ? Application.Current.Dispatcher : null;
            if (dispatcher == null || dispatcher.HasShutdownStarted)
            {
                FilteredItems.AddRange(_filteredList.Skip(offset));
                return;
            }

            Action pump = null;
            pump = () =>
            {
                if (_disposed || version != _flatRenderVersion || IsGroupedBySoftware)
                {
                    return;
                }

                int count = Math.Min(FlatChunkSize, _filteredList.Count - offset);
                if (count > 0)
                {
                    FilteredItems.AddRange(_filteredList.GetRange(offset, count));
                    offset += count;
                }

                if (offset < _filteredList.Count)
                {
                    var op = dispatcher.BeginInvoke(DispatcherPriority.Background, pump);
                    GC.KeepAlive(op);
                }
            };

            var startOp = dispatcher.BeginInvoke(DispatcherPriority.Background, pump);
            GC.KeepAlive(startOp);
        }

        private void SyncManualExpandedKeys()
        {
            foreach (var g in SoftwareGroups)
            {
                if (g.IsExpanded)
                {
                    _manualExpandedGroupKeys.Add(g.GroupKey);
                }
                else
                {
                    _manualExpandedGroupKeys.Remove(g.GroupKey);
                }
            }
        }

        private void RebuildSoftwareGroups(List<ContextMenuItemViewModel> items, bool autoExpand)
        {
            var grouped = items
                .GroupBy(
                    i => string.IsNullOrWhiteSpace(i.Entry.SoftwareGroupKey)
                        ? ContextMenuSoftwareAnalyzer.OtherGroupKey
                        : i.Entry.SoftwareGroupKey,
                    StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    var list = g
                        .OrderBy(i => i.IsEnabled ? 0 : 1)
                        .ThenBy(i => i.Category)
                        .ThenBy(i => i.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                        .ToList();
                    var sample = list[0].Entry;
                    bool isSys = sample.IsSystemBuiltInGroup;
                    int groupOrder = GetGroupSortOrder(g.Key, isSys);
                    string subtitle = BuildGroupSubtitle(list, sample.SoftwareGroupSubtitle);
                    bool expanded = autoExpand || _manualExpandedGroupKeys.Contains(g.Key);

                    return new
                    {
                        SortOrder = groupOrder,
                        Count = list.Count,
                        Name = sample.SoftwareGroupName ?? "其他",
                        ViewModel = new ContextMenuSoftwareGroupViewModel(
                            g.Key,
                            sample.SoftwareGroupName,
                            subtitle,
                            isSys,
                            list,
                            expanded,
                            OnGroupToggleAsync)
                    };
                })
                .OrderBy(x => x.SortOrder)
                .ThenByDescending(x => x.Count)
                .ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(x => x.ViewModel)
                .ToList();

            SoftwareGroups.ReplaceAll(grouped);
        }

        private static int GetGroupSortOrder(string groupKey, bool isSystemGroup)
        {
            if (string.Equals(groupKey, ContextMenuSoftwareAnalyzer.CustomGroupKey, StringComparison.OrdinalIgnoreCase))
            {
                return -1;
            }
            if (!isSystemGroup)
            {
                return 0;
            }
            if (string.Equals(groupKey, ContextMenuSoftwareAnalyzer.OrphanedGroupKey, StringComparison.OrdinalIgnoreCase))
            {
                return 1;
            }
            if (string.Equals(groupKey, ContextMenuSoftwareAnalyzer.WindowsBuiltInGroupKey, StringComparison.OrdinalIgnoreCase))
            {
                return 2;
            }
            return 3;
        }

        private static string BuildGroupSubtitle(List<ContextMenuItemViewModel> items, string rawSubtitle)
        {
            var badges = items
                .Select(i => i.CategoryBadge)
                .Distinct(StringComparer.CurrentCultureIgnoreCase)
                .Take(4)
                .ToList();
            string scenePart = badges.Count > 0 ? "覆盖：" + string.Join("、", badges) : string.Empty;

            if (string.IsNullOrWhiteSpace(rawSubtitle))
            {
                return scenePart;
            }

            return string.IsNullOrEmpty(scenePart)
                ? rawSubtitle
                : scenePart + " · " + rawSubtitle;
        }

        private void UpdateSummaryText()
        {
            int disabledCount = _allItems.Count(i => !i.IsEnabled);
            int totalGroups = _allItems
                .Select(i => i.Entry.SoftwareGroupKey ?? ContextMenuSoftwareAnalyzer.OtherGroupKey)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();

            OrphanedCount = _allItems.Count(i => i.IsOrphaned);
            RaisePropertyChanged(nameof(OrphanedBannerText));
            RaisePropertyChanged(nameof(SoftwareAnalysisSummary));
            RaisePropertyChanged(nameof(HasAnalyzedEnabledItems));

            SummaryText = OrphanedCount > 0
                ? $"共 {totalGroups} 个软件 · {_allItems.Count} 项菜单 · 当前显示 {_filteredList.Count} 项 · 已禁用 {disabledCount} 项 · 失效残留 {OrphanedCount} 项"
                : $"共 {totalGroups} 个软件 · {_allItems.Count} 项菜单 · 当前显示 {_filteredList.Count} 项 · 已禁用 {disabledCount} 项";
        }

        private void ExpandAllGroups()
        {
            int version = ++_expandAllVersion;
            var pending = new List<ContextMenuSoftwareGroupViewModel>();

            foreach (var g in SoftwareGroups)
            {
                _manualExpandedGroupKeys.Add(g.GroupKey);
                if (!g.IsExpanded)
                {
                    pending.Add(g);
                }
            }

            int initial = Math.Min(ExpandAllInitialCount, pending.Count);
            for (int i = 0; i < initial; i++)
            {
                pending[i].IsExpanded = true;
            }

            if (initial >= pending.Count)
            {
                return;
            }

            int index = initial;
            var dispatcher = Application.Current != null ? Application.Current.Dispatcher : null;
            if (dispatcher == null || dispatcher.HasShutdownStarted)
            {
                for (int i = index; i < pending.Count; i++)
                {
                    pending[i].IsExpanded = true;
                }
                return;
            }

            Action pump = null;
            pump = () =>
            {
                if (_disposed || version != _expandAllVersion)
                {
                    return;
                }

                int end = Math.Min(index + ExpandAllChunkSize, pending.Count);
                for (int i = index; i < end; i++)
                {
                    pending[i].IsExpanded = true;
                }
                index = end;

                if (index < pending.Count)
                {
                    var op = dispatcher.BeginInvoke(DispatcherPriority.Background, pump);
                    GC.KeepAlive(op);
                }
            };

            var startOp = dispatcher.BeginInvoke(DispatcherPriority.Background, pump);
            GC.KeepAlive(startOp);
        }

        private void CollapseAllGroups()
        {
            _expandAllVersion++;
            _manualExpandedGroupKeys.Clear();
            foreach (var g in SoftwareGroups)
            {
                g.IsExpanded = false;
            }
        }

        private async Task<bool> OnGroupToggleAsync(ContextMenuSoftwareGroupViewModel group, bool targetEnable)
        {
            if (group == null)
            {
                return false;
            }

            var targets = group.Items
                .Where(i => !i.IsProtected && i.IsEnabled != targetEnable)
                .ToList();
            if (targets.Count == 0)
            {
                return false;
            }

            if (!targetEnable && targets.Count >= 2 && _showConfirmDialog != null)
            {
                _showConfirmDialog.Invoke(
                    "批量禁用软件右键菜单",
                    $"确定要禁用「{group.DisplayName}」下的 {targets.Count} 个右键菜单项吗？\n所有更改均会自动记录备份，随时可一键还原。",
                    "全部禁用",
                    "取消",
                    () => _ = ExecuteGroupToggleCoreAsync(group, targets, false));
                return false;
            }

            return await ExecuteGroupToggleCoreAsync(group, targets, targetEnable);
        }

        private async Task<bool> ExecuteGroupToggleCoreAsync(
            ContextMenuSoftwareGroupViewModel group,
            List<ContextMenuItemViewModel> targets,
            bool targetEnable)
        {
            IsBusy = true;
            try
            {
                var res = await _service.SetEntriesEnabledBatchAsync(targets.Select(t => t.Entry), targetEnable);
                StatusMessage = res.Message;
                if (res.NeedsExplorerRestart)
                {
                    NeedsExplorerRestart = true;
                }

                foreach (var item in targets)
                {
                    item.SyncStateFromEntry();
                }

                group.RefreshStats();
                ReloadBackupHistory();
                UpdateSummaryText();
                return res.Success;
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void RefreshGroupStatsForItem(ContextMenuItemViewModel vm)
        {
            if (vm == null)
            {
                return;
            }

            string key = vm.Entry.SoftwareGroupKey ?? ContextMenuSoftwareAnalyzer.OtherGroupKey;
            var group = SoftwareGroups.FirstOrDefault(g => string.Equals(g.GroupKey, key, StringComparison.OrdinalIgnoreCase));
            group?.RefreshStats();
        }

        private void ReloadBackupHistory(IReadOnlyList<ContextMenuBackupRecord> preloaded = null)
        {
            _backupHistoryCache = preloaded ?? _service.GetBackupHistory();
            _backupItemsDirty = true;
            PendingRestoreCount = _backupHistoryCache.Count(r => !r.IsRestored);
            RaisePropertyChanged(nameof(BackupSummaryText));

            if (IsBackupSectionExpanded)
            {
                MaterializeBackupItems();
            }
        }

        private void MaterializeBackupItems()
        {
            var list = new List<ContextMenuBackupItemViewModel>(_backupHistoryCache.Count);
            for (int i = 0; i < _backupHistoryCache.Count; i++)
            {
                list.Add(new ContextMenuBackupItemViewModel(_backupHistoryCache[i], OnRestoreSingleRequested));
            }
            BackupItems.ReplaceAll(list);
            _backupItemsDirty = false;
        }

        private async void HandleWin11ClassicToggleAsync(bool target)
        {
            IsBusy = true;
            try
            {
                var res = await _service.SetWin11ClassicMenuAsync(target);
                if (res.Success)
                {
                    _isSyncingWin11Switch = true;
                    _isWin11ClassicMenuEnabled = target;
                    RaisePropertyChanged(nameof(IsWin11ClassicMenuEnabled));
                    _isSyncingWin11Switch = false;

                    if (res.NeedsExplorerRestart)
                    {
                        NeedsExplorerRestart = true;
                    }
                    ReloadBackupHistory();
                    StatusMessage = res.Message;
                }
                else
                {
                    RaisePropertyChanged(nameof(IsWin11ClassicMenuEnabled));
                    StatusMessage = res.Message;
                }
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task<bool> OnItemToggleAsync(ContextMenuItemViewModel vm, bool targetEnable)
        {
            if (!targetEnable && vm.IsProtected && _showConfirmDialog != null)
            {
                ConfirmProtectedDisable(vm);
                return false;
            }

            return await ExecuteToggleCoreAsync(vm, targetEnable);
        }

        private void ConfirmProtectedDisable(ContextMenuItemViewModel vm)
        {
            _showConfirmDialog?.Invoke(
                "确认禁用系统核心右键项？",
                $"「{vm.DisplayName}」属于系统核心菜单项，禁用后可能影响部分打开行为。确定要禁用吗？（可随时在列表或备份中恢复）",
                "确认禁用",
                "取消",
                () => _ = ExecuteProtectedDisableConfirmedAsync(vm));
        }

        private async Task ExecuteProtectedDisableConfirmedAsync(ContextMenuItemViewModel vm)
        {
            bool ok = await ExecuteToggleCoreAsync(vm, false);
            if (ok)
            {
                vm.SyncStateFromEntry();
                RefreshGroupStatsForItem(vm);
            }
        }

        private async Task<bool> ExecuteToggleCoreAsync(ContextMenuItemViewModel vm, bool targetEnable)
        {
            IsBusy = true;
            try
            {
                var res = await _service.SetEntryEnabledAsync(vm.Entry, targetEnable);
                StatusMessage = res.Message;
                if (res.Success)
                {
                    if (res.NeedsExplorerRestart)
                    {
                        NeedsExplorerRestart = true;
                    }
                    ReloadBackupHistory();
                    RefreshGroupStatsForItem(vm);
                    UpdateSummaryText();
                    return true;
                }
                return false;
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void OnItemDeleteRequested(ContextMenuItemViewModel vm)
        {
            if (vm == null || vm.IsProtected)
            {
                return;
            }

            if (vm.Entry.Kind == ContextMenuEntryKind.Win11PackagedCom)
            {
                _showConfirmDialog?.Invoke(
                    "屏蔽右键菜单项",
                    $"确定要屏蔽「{vm.DisplayName}」吗？\nWin11 现代打包扩展由系统清单控制，将为您屏蔽该项（可随时恢复）。",
                    "确认屏蔽",
                    "取消",
                    () => _ = ExecuteDeleteConfirmedAsync(vm, createBackup: true));
                return;
            }

            if (_showThreeButtonDialog != null)
            {
                _showThreeButtonDialog.Invoke(
                    "彻底删除右键菜单项",
                    $"确定要删除「{vm.DisplayName}」吗？\n可选择删除前自动备份（支持一键还原），或直接删除不留备份。",
                    "自动备份并删除",
                    "取消",
                    "不备份直接删除",
                    () => _ = ExecuteDeleteConfirmedAsync(vm, createBackup: true),
                    () => _ = ExecuteDeleteConfirmedAsync(vm, createBackup: false));
                return;
            }

            _showConfirmDialog?.Invoke(
                "彻底删除右键菜单项",
                $"确定要删除「{vm.DisplayName}」吗？\n删除前会自动将完整注册表或原文件备份至本地，您可随时在「自动备份与还原」中一键恢复。",
                "自动备份并删除",
                "取消",
                () => _ = ExecuteDeleteConfirmedAsync(vm, createBackup: true));
        }

        private async Task ExecuteDeleteConfirmedAsync(ContextMenuItemViewModel vm, bool createBackup)
        {
            IsBusy = true;
            try
            {
                var res = await _service.DeleteEntryAsync(vm.Entry, createBackup);
                StatusMessage = res.Message;
                if (res.Success)
                {
                    if (res.NeedsExplorerRestart)
                    {
                        NeedsExplorerRestart = true;
                    }
                    if (vm.Entry.Kind != ContextMenuEntryKind.Win11PackagedCom)
                    {
                        _allItems.Remove(vm);
                        _analyzedItems.Remove(vm);
                        ApplyFilter();
                    }
                    else
                    {
                        vm.SyncStateFromEntry();
                        RefreshGroupStatsForItem(vm);
                    }
                    ReloadBackupHistory();
                }
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async void OnItemExportRequested(ContextMenuItemViewModel vm, string targetPath)
        {
            var res = await _service.ExportEntryRegAsync(vm.Entry, targetPath);
            StatusMessage = res.Message;
        }

        private async void OnRestoreSingleRequested(ContextMenuBackupItemViewModel backupVm)
        {
            if (backupVm == null || !backupVm.CanRestore)
            {
                return;
            }

            IsBusy = true;
            try
            {
                var res = await _service.RestoreRecordAsync(backupVm.Record);
                StatusMessage = res.Message;
                if (res.NeedsExplorerRestart)
                {
                    NeedsExplorerRestart = true;
                }
                if (res.Success)
                {
                    await RefreshAsync();
                }
                else
                {
                    ReloadBackupHistory();
                }
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void ConfirmRestoreAll()
        {
            if (PendingRestoreCount == 0)
            {
                StatusMessage = "当前没有可还原的自动备份记录。";
                return;
            }

            _showConfirmDialog?.Invoke(
                "一键全部还原",
                $"将按时间逆序还原全部 {PendingRestoreCount} 条未还原更改（包含已禁用的开关与已彻底删除的注册表/文件）。若包含系统级项，将合并请求一次管理员授权。",
                "立即还原",
                "取消",
                () => _ = ExecuteRestoreAllAsync());
        }

        private async Task ExecuteRestoreAllAsync()
        {
            IsBusy = true;
            try
            {
                var res = await _service.RestoreAllAsync();
                StatusMessage = res.Message;
                if (res.NeedsExplorerRestart)
                {
                    NeedsExplorerRestart = true;
                }
                await RefreshAsync();
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async void ExecuteRestartExplorer()
        {
            IsBusy = true;
            StatusMessage = "正在重启 Windows 资源管理器...";
            try
            {
                await Task.Run(() => _service.RestartExplorer());
                NeedsExplorerRestart = false;
                StatusMessage = "Windows 资源管理器已重启，更改已生效。";
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void ShowOrphanedCategory()
        {
            if (IsSoftwareFilterActive)
            {
                IsSoftwareFilterActive = false;
                _analyzedItems.Clear();
            }

            var opt = CategoryOptions.FirstOrDefault(o => o.Category == ContextMenuCategory.OrphanedOnly);
            if (opt != null)
            {
                SearchText = string.Empty;
                SelectedCategory = opt;
            }
        }

        private void ConfirmCleanupOrphaned()
        {
            var targets = _allItems
                .Where(i => i.IsOrphaned && !i.IsProtected && i.Entry.Kind != ContextMenuEntryKind.Win11PackagedCom)
                .ToList();

            if (targets.Count == 0)
            {
                StatusMessage = "当前没有可清理的失效残留项。";
                return;
            }

            var previewNames = targets.Select(t => t.DisplayName).Distinct().Take(5).ToList();
            string previewText = string.Join("、", previewNames);
            if (targets.Count > previewNames.Count)
            {
                previewText += $" 等共 {targets.Count} 项";
            }

            if (_showThreeButtonDialog != null)
            {
                _showThreeButtonDialog.Invoke(
                    "一键清理已卸载软件残留",
                    $"将清理以下已失效/丢失组件的右键菜单残留：{previewText}。\n可选择清理前自动备份（支持一键还原），或直接清理不留备份。",
                    "自动备份并清理",
                    "取消",
                    "不备份直接清理",
                    () => _ = ExecuteCleanupOrphanedAsync(targets.Select(t => t.Entry).ToList(), createBackup: true),
                    () => _ = ExecuteCleanupOrphanedAsync(targets.Select(t => t.Entry).ToList(), createBackup: false));
                return;
            }

            _showConfirmDialog?.Invoke(
                "一键清理已卸载软件残留",
                $"将清理以下已失效/丢失组件的右键菜单残留：{previewText}。\n清理前会自动备份完整 .reg 与文件，可随时在「自动备份与还原」中一键还原。",
                "自动备份并清理",
                "取消",
                () => _ = ExecuteCleanupOrphanedAsync(targets.Select(t => t.Entry).ToList(), createBackup: true));
        }

        private async Task ExecuteCleanupOrphanedAsync(List<ContextMenuEntry> targets, bool createBackup)
        {
            IsBusy = true;
            try
            {
                var res = await _service.CleanupOrphanedEntriesAsync(targets, createBackup);
                StatusMessage = res.Message;
                if (res.NeedsExplorerRestart)
                {
                    NeedsExplorerRestart = true;
                }
                await RefreshAsync();
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async void PickAndAnalyzeSoftware()
        {
            var dlg = new OpenFileDialog
            {
                Title = "选择要分析右键菜单的软件",
                Filter = "应用程序或快捷方式 (*.exe;*.lnk)|*.exe;*.lnk|所有文件 (*.*)|*.*",
                DereferenceLinks = false
            };

            if (dlg.ShowDialog() != true)
            {
                return;
            }

            IsLoading = true;
            IsBusy = true;
            StatusMessage = "正在分析软件及其关联的文件格式右键菜单...";

            try
            {
                _scanCts?.Cancel();
                _scanCts?.Dispose();
                _scanCts = new CancellationTokenSource();
                var ct = _scanCts.Token;

                var result = await _softwareAnalyzer.AnalyzeAsync(
                    dlg.FileName,
                    _allItems.Select(i => i.Entry),
                    ct);

                if (ct.IsCancellationRequested || _disposed)
                {
                    return;
                }

                AnalyzedSoftwareName = result.SoftwareName;
                AnalyzedSoftwarePath = result.ExePath;
                PopulateAnalyzedItems(result);
                IsSoftwareFilterActive = true;
                SearchText = string.Empty;
                ApplyFilter();

                StatusMessage = _analyzedItems.Count > 0
                    ? $"分析完成：「{result.SoftwareName}」共命中 {_analyzedItems.Count} 个右键菜单项。"
                    : $"分析完成：未发现「{result.SoftwareName}」注册的右键菜单项。";
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                StatusMessage = "软件分析失败: " + ex.Message;
            }
            finally
            {
                IsLoading = false;
                IsBusy = false;
                RaisePropertyChanged(nameof(IsFilteredEmpty));
            }
        }

        private void PopulateAnalyzedItems(SoftwareAnalysisResult result)
        {
            _analyzedItems.Clear();
            if (result?.MatchedEntries == null)
            {
                return;
            }

            foreach (var entry in result.MatchedEntries)
            {
                _analyzedItems.Add(new ContextMenuItemViewModel(
                    entry,
                    OnItemToggleAsync,
                    OnItemDeleteRequested,
                    OnItemExportRequested));
            }
        }

        private void ClearSoftwareAnalysis()
        {
            IsSoftwareFilterActive = false;
            AnalyzedSoftwareName = null;
            AnalyzedSoftwarePath = null;
            _analyzedItems.Clear();
            ApplyFilter();
            StatusMessage = $"已退出软件分析筛选，当前共 {_allItems.Count} 个右键菜单项目。";
        }

        private void ConfirmDisableAnalyzedSoftware()
        {
            var targets = _analyzedItems
                .Where(i => i.IsEnabled && !i.IsProtected)
                .ToList();

            if (targets.Count == 0)
            {
                StatusMessage = "当前软件下没有可禁用的启用项。";
                return;
            }

            _showConfirmDialog?.Invoke(
                "批量禁用软件右键菜单",
                $"确定要禁用「{AnalyzedSoftwareName}」的 {targets.Count} 个已启用右键菜单项吗？\n系统会自动记录所有更改，随时可一键还原。",
                "全部禁用",
                "取消",
                () => _ = ExecuteDisableAnalyzedSoftwareAsync(targets.Select(t => t.Entry).ToList()));
        }

        private async Task ExecuteDisableAnalyzedSoftwareAsync(List<ContextMenuEntry> targets)
        {
            IsBusy = true;
            try
            {
                var res = await _service.SetEntriesEnabledBatchAsync(targets, enable: false);
                StatusMessage = res.Message;
                if (res.NeedsExplorerRestart)
                {
                    NeedsExplorerRestart = true;
                }
                await RefreshAsync();
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void ReloadCustomItems()
        {
            try
            {
                ApplyCustomDefinitions(_customService.LoadAll());
            }
            catch
            {
                ApplyCustomDefinitions(null);
            }
        }

        private void ApplyCustomDefinitions(IReadOnlyList<CustomContextMenuDefinition> defs)
        {
            if (defs == null || defs.Count == 0)
            {
                CustomItems.Clear();
            }
            else
            {
                var built = new List<CustomContextMenuItemViewModel>(defs.Count);
                for (int i = 0; i < defs.Count; i++)
                {
                    built.Add(new CustomContextMenuItemViewModel(
                        defs[i],
                        OnCustomItemToggleAsync,
                        OnCustomItemEditRequested,
                        OnCustomItemDeleteRequested));
                }
                CustomItems.ReplaceAll(built);
            }

            RaisePropertyChanged(nameof(HasCustomItems));
            RaisePropertyChanged(nameof(IsSystemTerminalReplaced));
            RaisePropertyChanged(nameof(CustomMenuSummaryText));
        }

        private void OpenNewCustomEditor()
        {
            LoadDefinitionIntoEditor(new CustomContextMenuDefinition
            {
                Scenes = CustomContextMenuTargetScene.DirectoryBackground,
                Arguments = "\"%V\"",
                Position = CustomContextMenuPosition.Default,
                IsEnabled = true
            }, replaceTerminalDefault: false);
        }

        private void ApplyCustomPreset(CustomContextMenuDefinition preset, bool replaceTerminalDefault)
        {
            LoadDefinitionIntoEditor(preset, replaceTerminalDefault);
        }

        private void PickAppForCustomPreset()
        {
            var dlg = new OpenFileDialog
            {
                Title = "选择要添加到右键菜单的程序",
                Filter = "可执行程序 (*.exe)|*.exe|所有文件 (*.*)|*.*",
                CheckFileExists = true
            };
            if (dlg.ShowDialog() == true)
            {
                var preset = CustomContextMenuService.CreatePresetFromExe(dlg.FileName);
                LoadDefinitionIntoEditor(preset, replaceTerminalDefault: false);
            }
        }

        private void BrowseCustomTargetExe()
        {
            var dlg = new OpenFileDialog
            {
                Title = "选择目标程序 (.exe)",
                Filter = "可执行程序 (*.exe)|*.exe|所有文件 (*.*)|*.*",
                CheckFileExists = true
            };
            if (dlg.ShowDialog() == true)
            {
                CustomEditorTargetExe = dlg.FileName;
                if (string.IsNullOrWhiteSpace(CustomEditorIconPath))
                {
                    CustomEditorIconPath = dlg.FileName + ",0";
                }
            }
        }

        private void BrowseCustomIcon()
        {
            var dlg = new OpenFileDialog
            {
                Title = "选择图标来源文件",
                Filter = "图标与程序 (*.ico;*.exe;*.dll)|*.ico;*.exe;*.dll|所有文件 (*.*)|*.*",
                CheckFileExists = true
            };
            if (dlg.ShowDialog() == true)
            {
                string ext = System.IO.Path.GetExtension(dlg.FileName);
                CustomEditorIconPath = string.Equals(ext, ".ico", StringComparison.OrdinalIgnoreCase)
                    ? dlg.FileName
                    : dlg.FileName + ",0";
            }
        }

        private void LoadDefinitionIntoEditor(CustomContextMenuDefinition def, bool replaceTerminalDefault)
        {
            _editingCustomItemId = def.Id;
            _editingReplacedSystemClsid = def.ReplacedSystemClsid;
            _editingReplacedSystemName = def.ReplacedSystemName;

            CustomEditorDisplayName = def.DisplayName ?? string.Empty;
            CustomEditorTargetExe = def.TargetExecutable ?? string.Empty;
            CustomEditorArguments = def.Arguments ?? string.Empty;
            CustomEditorIconPath = def.IconPath ?? string.Empty;

            bool hasDirBg = (def.Scenes & CustomContextMenuTargetScene.DirectoryBackground) != 0;
            _customEditorSceneDirBg = hasDirBg;
            _customEditorSceneDesktopOnly = !hasDirBg && (def.Scenes & CustomContextMenuTargetScene.DesktopBackgroundOnly) != 0;
            _customEditorSceneDirectory = (def.Scenes & CustomContextMenuTargetScene.Directory) != 0;
            _customEditorSceneFile = (def.Scenes & CustomContextMenuTargetScene.File) != 0;
            _customEditorSceneDrive = (def.Scenes & CustomContextMenuTargetScene.Drive) != 0;

            RaisePropertyChanged(nameof(CustomEditorSceneDirBg));
            RaisePropertyChanged(nameof(CustomEditorSceneDesktopOnly));
            RaisePropertyChanged(nameof(CustomEditorSceneDirectory));
            RaisePropertyChanged(nameof(CustomEditorSceneFile));
            RaisePropertyChanged(nameof(CustomEditorSceneDrive));

            CustomEditorRunAsAdmin = def.RunAsAdmin;
            CustomEditorShiftOnly = def.ShiftOnly;
            SelectedCustomEditorPosition = CustomEditorPositionOptions.FirstOrDefault(o => o.Position == def.Position)
                                           ?? CustomEditorPositionOptions[0];

            CustomEditorReplaceSystemTerminal = !string.IsNullOrWhiteSpace(def.ReplacedSystemClsid) ||
                                                replaceTerminalDefault;

            CustomEditorErrorText = string.Empty;
            RaisePropertyChanged(nameof(IsCustomEditorEditing));
            RaisePropertyChanged(nameof(CustomEditorTitle));
            RaisePropertyChanged(nameof(ShowCustomEditorReplaceTerminalOption));
            IsCustomEditorOpen = true;
        }

        private void CancelCustomEditor()
        {
            IsCustomEditorOpen = false;
            CustomEditorErrorText = string.Empty;
            _editingCustomItemId = null;
            _editingReplacedSystemClsid = null;
            _editingReplacedSystemName = null;
        }

        private async Task SaveCustomItemAsync()
        {
            CustomContextMenuTargetScene scenes = CustomContextMenuTargetScene.None;
            if (CustomEditorSceneDirBg) scenes |= CustomContextMenuTargetScene.DirectoryBackground;
            else if (CustomEditorSceneDesktopOnly) scenes |= CustomContextMenuTargetScene.DesktopBackgroundOnly;
            if (CustomEditorSceneDirectory) scenes |= CustomContextMenuTargetScene.Directory;
            if (CustomEditorSceneFile) scenes |= CustomContextMenuTargetScene.File;
            if (CustomEditorSceneDrive) scenes |= CustomContextMenuTargetScene.Drive;

            var def = new CustomContextMenuDefinition
            {
                Id = _editingCustomItemId,
                DisplayName = (CustomEditorDisplayName ?? string.Empty).Trim(),
                TargetExecutable = (CustomEditorTargetExe ?? string.Empty).Trim(),
                Arguments = (CustomEditorArguments ?? string.Empty).Trim(),
                IconPath = (CustomEditorIconPath ?? string.Empty).Trim(),
                Scenes = scenes,
                RunAsAdmin = CustomEditorRunAsAdmin,
                ShiftOnly = CustomEditorShiftOnly,
                Position = SelectedCustomEditorPosition?.Position ?? CustomContextMenuPosition.Default,
                IsEnabled = true,
                ReplacedSystemClsid = _editingReplacedSystemClsid,
                ReplacedSystemName = _editingReplacedSystemName
            };

            if (!string.IsNullOrEmpty(_editingCustomItemId))
            {
                var prev = CustomItems.FirstOrDefault(c => string.Equals(c.Definition.Id, _editingCustomItemId, StringComparison.OrdinalIgnoreCase));
                if (prev != null)
                {
                    def.IsEnabled = prev.Definition.IsEnabled;
                }
            }

            IsBusy = true;
            try
            {
                var res = await _customService.SaveAsync(def, CustomEditorReplaceSystemTerminal, _service.BackupStore);
                if (!res.Success)
                {
                    CustomEditorErrorText = res.Message;
                    return;
                }

                StatusMessage = res.Message;
                if (res.NeedsExplorerRestart)
                {
                    NeedsExplorerRestart = true;
                }

                CancelCustomEditor();
                ReloadCustomItems();
                ReloadBackupHistory();
                await RefreshAsync();
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task<bool> OnCustomItemToggleAsync(CustomContextMenuItemViewModel item, bool targetState)
        {
            var res = await _customService.SetEnabledAsync(item.Definition, targetState);
            StatusMessage = res.Message;
            if (!res.Success)
            {
                return false;
            }
            await RefreshAsync();
            return true;
        }

        private void OnCustomItemEditRequested(CustomContextMenuItemViewModel item)
        {
            if (item?.Definition == null)
            {
                return;
            }
            LoadDefinitionIntoEditor(item.Definition, replaceTerminalDefault: false);
        }

        private void OnCustomItemDeleteRequested(CustomContextMenuItemViewModel item)
        {
            if (item?.Definition == null)
            {
                return;
            }

            bool replacesTerminal = !string.IsNullOrWhiteSpace(item.Definition.ReplacedSystemClsid);
            if (_showConfirmDialog != null)
            {
                if (replacesTerminal)
                {
                    _showConfirmDialog(
                        "删除自定义右键菜单",
                        $"确定要删除「{item.DisplayName}」吗？\n\n同时将自动恢复系统原版「{item.Definition.ReplacedSystemName ?? "在终端中打开"}」（重启资源管理器后生效）。",
                        "删除并恢复原版",
                        "取消",
                        () => _ = ExecuteDeleteCustomItemAsync(item, restoreReplacedSystem: true));
                }
                else
                {
                    _showConfirmDialog(
                        "删除自定义右键菜单",
                        $"确定要删除自定义右键菜单「{item.DisplayName}」吗？\n\n删除后将从注册表移除该自定义菜单项。",
                        "确认删除",
                        "取消",
                        () => _ = ExecuteDeleteCustomItemAsync(item, restoreReplacedSystem: false));
                }
                return;
            }

            _ = ExecuteDeleteCustomItemAsync(item, restoreReplacedSystem: replacesTerminal);
        }

        private async Task ExecuteDeleteCustomItemAsync(CustomContextMenuItemViewModel item, bool restoreReplacedSystem)
        {
            IsBusy = true;
            try
            {
                var res = await _customService.DeleteAsync(item.Definition, restoreReplacedSystem);
                StatusMessage = res.Message;
                if (res.NeedsExplorerRestart)
                {
                    NeedsExplorerRestart = true;
                }
                if (string.Equals(_editingCustomItemId, item.Definition.Id, StringComparison.OrdinalIgnoreCase))
                {
                    CancelCustomEditor();
                }
                ReloadCustomItems();
                await RefreshAsync();
            }
            finally
            {
                IsBusy = false;
            }
        }

        public void Dispose()
        {
            _disposed = true;
            _flatRenderVersion++;
            _expandAllVersion++;
            _searchDebounceTimer.Stop();
            if (_scanCts != null)
            {
                _scanCts.Cancel();
                _scanCts.Dispose();
                _scanCts = null;
            }
        }
    }
}
