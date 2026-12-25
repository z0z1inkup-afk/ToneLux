using EarTrumpet.DataModel.ContextMenu;
using EarTrumpet.UI.Helpers;
using Microsoft.Win32;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace EarTrumpet.UI.ViewModels
{
    public sealed class ContextMenuItemViewModel : BindableBase
    {
        private readonly Func<ContextMenuItemViewModel, bool, System.Threading.Tasks.Task<bool>> _onToggle;
        private readonly Action<ContextMenuItemViewModel> _onDelete;
        private readonly Action<ContextMenuItemViewModel, string> _onExport;

        private bool _isExpanded;
        private bool _iconLoaded;
        private ImageSource _icon;
        private bool _isUpdatingToggle;

        public ContextMenuEntry Entry { get; }

        public string DisplayName => Entry.DisplayName;
        public string SubTitle => Entry.SubTitle;
        public ContextMenuCategory Category => Entry.Category;
        public bool IsProtected => Entry.IsProtected;
        public bool RequiresAdmin => Entry.RequiresAdmin;
        public bool CanDelete => !IsProtected;
        public bool IsOrphaned => Entry.IsOrphaned;
        public string OrphanReason => Entry.OrphanReason;
        public bool IsRegistryEntry => Entry.Kind != ContextMenuEntryKind.SendTo;
        public bool HasFilePath => !string.IsNullOrWhiteSpace(Entry.FilePath);
        public bool HasClsid => !string.IsNullOrWhiteSpace(Entry.Clsid);
        public string ClsidText => Entry.Clsid;
        public string FilePath => Entry.FilePath;
        public string FullLocationText => Entry.FullRegistryPath;
        public string SoftwareGroupName => Entry.SoftwareGroupName ?? string.Empty;
        public int AdditionalPathCount => Entry.AdditionalRegistrySubKeyPaths != null ? Entry.AdditionalRegistrySubKeyPaths.Count : 0;
        public bool HasMultiplePaths => AdditionalPathCount > 0;
        public string MultiplePathsSummary => HasMultiplePaths
            ? $"已聚合 {1 + AdditionalPathCount} 个注册表项（开关、删除与导出将自动同步全部格式）"
            : string.Empty;
        public string AssociatedTargetsPreview
        {
            get
            {
                if (Entry.AssociatedTargets == null || Entry.AssociatedTargets.Count <= 1)
                {
                    return string.Empty;
                }

                string sample = string.Join("、", Entry.AssociatedTargets.Take(12));
                return Entry.AssociatedTargets.Count > 12
                    ? $"{sample} 等共 {Entry.AssociatedTargets.Count} 种格式"
                    : $"{sample}（共 {Entry.AssociatedTargets.Count} 种格式）";
            }
        }
        public bool HasAssociatedTargetsPreview => !string.IsNullOrEmpty(AssociatedTargetsPreview);

        public string CategoryBadge
        {
            get
            {
                switch (Entry.Category)
                {
                    case ContextMenuCategory.Win11Modern: return "Win11 现代";
                    case ContextMenuCategory.File: return "文件";
                    case ContextMenuCategory.Folder: return "文件夹";
                    case ContextMenuCategory.Background: return "空白处";
                    case ContextMenuCategory.DriveAndAll: return "磁盘/对象";
                    case ContextMenuCategory.ShellNew: return "新建";
                    case ContextMenuCategory.SendTo: return "发送到";
                    case ContextMenuCategory.OpenWith: return "打开方式";
                    case ContextMenuCategory.FileTypeSpecific: return "特定格式";
                    default: return "其他";
                }
            }
        }

        public string ScopeBadge
        {
            get
            {
                switch (Entry.Hive)
                {
                    case ContextMenuHive.LocalMachine: return "系统级 (需授权)";
                    case ContextMenuHive.CurrentUser: return "用户级";
                    default: return "本地文件";
                }
            }
        }

        public ImageSource Icon
        {
            get
            {
                if (_icon != null)
                {
                    return _icon;
                }

                if (ContextMenuNative.TryGetCachedIcon(Entry.IconLocation, Entry.FilePath, Entry.FallbackExtension, out ImageSource cached))
                {
                    _iconLoaded = true;
                    _icon = cached;
                    return _icon;
                }

                if (!_iconLoaded)
                {
                    _iconLoaded = true;
                    Task.Run(() =>
                    {
                        ImageSource loaded = ContextMenuNative.LoadWpfIcon(Entry.IconLocation, Entry.FilePath, Entry.FallbackExtension);
                        if (loaded != null)
                        {
                            _icon = loaded;
                            var dispatcher = Application.Current?.Dispatcher;
                            if (dispatcher != null && !dispatcher.HasShutdownStarted)
                            {
                                dispatcher.BeginInvoke(new Action(() => RaisePropertyChanged(nameof(Icon))));
                            }
                        }
                    });
                }

                return _icon;
            }
        }

        public bool IsEnabled
        {
            get => Entry.IsEnabled;
            set
            {
                if (_isUpdatingToggle || Entry.IsEnabled == value)
                {
                    return;
                }

                HandleToggleAsync(value);
            }
        }

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded != value)
                {
                    _isExpanded = value;
                    RaisePropertyChanged(nameof(IsExpanded));
                }
            }
        }

        public ICommand ToggleExpandCommand { get; }
        public ICommand DeleteCommand { get; }
        public ICommand OpenRegeditCommand { get; }
        public ICommand OpenFileLocationCommand { get; }
        public ICommand ExportRegCommand { get; }

        public ContextMenuItemViewModel(
            ContextMenuEntry entry,
            Func<ContextMenuItemViewModel, bool, System.Threading.Tasks.Task<bool>> onToggle,
            Action<ContextMenuItemViewModel> onDelete,
            Action<ContextMenuItemViewModel, string> onExport)
        {
            Entry = entry;
            _onToggle = onToggle;
            _onDelete = onDelete;
            _onExport = onExport;

            ToggleExpandCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
            DeleteCommand = new RelayCommand(() => { if (!IsProtected) _onDelete?.Invoke(this); });
            OpenRegeditCommand = new RelayCommand(() => { if (IsRegistryEntry) ContextMenuNative.OpenInRegedit(Entry.FullRegistryPath); });
            OpenFileLocationCommand = new RelayCommand(() => { if (HasFilePath) ContextMenuNative.OpenFileLocation(Entry.FilePath); });
            ExportRegCommand = new RelayCommand(() => { if (IsRegistryEntry && Entry.Kind != ContextMenuEntryKind.Win11PackagedCom) ExecuteExportReg(); });
        }

        private async void HandleToggleAsync(bool targetState)
        {
            _isUpdatingToggle = true;
            try
            {
                bool accepted = await _onToggle(this, targetState);
                if (!accepted)
                {
                    RaisePropertyChanged(nameof(IsEnabled));
                    return;
                }

                RaisePropertyChanged(nameof(IsEnabled));
                RaisePropertyChanged(nameof(FullLocationText));
            }
            finally
            {
                _isUpdatingToggle = false;
            }
        }

        public void SyncStateFromEntry()
        {
            _isUpdatingToggle = true;
            try
            {
                RaisePropertyChanged(nameof(IsEnabled));
                RaisePropertyChanged(nameof(FullLocationText));
            }
            finally
            {
                _isUpdatingToggle = false;
            }
        }

        private void ExecuteExportReg()
        {
            var dlg = new SaveFileDialog
            {
                Title = "导出右键菜单注册表备份",
                Filter = "注册表文件 (*.reg)|*.reg",
                FileName = SanitizeFileName(Entry.DisplayName) + ".reg",
                DefaultExt = ".reg"
            };

            if (dlg.ShowDialog() == true)
            {
                _onExport?.Invoke(this, dlg.FileName);
            }
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return "context-menu-backup";
            }

            char[] invalid = Path.GetInvalidFileNameChars();
            var chars = name.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                if (Array.IndexOf(invalid, chars[i]) >= 0)
                {
                    chars[i] = '_';
                }
            }
            return new string(chars);
        }
    }
}
