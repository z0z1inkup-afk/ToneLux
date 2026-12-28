using EarTrumpet.DataModel.ContextMenu;
using EarTrumpet.UI.Helpers;
using Microsoft.Win32;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace EarTrumpet.UI.ViewModels
{
    internal struct PreparedSearchToken
    {
        public readonly string Raw;
        public readonly string Normalized;
        public readonly string Compact;

        public PreparedSearchToken(string raw, string normalized, string compact)
        {
            Raw = raw;
            Normalized = normalized;
            Compact = compact;
        }
    }

    internal struct PreparedSearchTerm
    {
        public readonly PreparedSearchToken Primary;
        public readonly PreparedSearchToken[] SubTokens;

        private PreparedSearchTerm(PreparedSearchToken primary, PreparedSearchToken[] subTokens)
        {
            Primary = primary;
            SubTokens = subTokens;
        }

        public static PreparedSearchTerm Create(string rawTerm)
        {
            string normTerm = ContextMenuRegistryHelper.NormalizeForSearch(rawTerm);
            string compactTerm = ContextMenuRegistryHelper.RemoveAllWhitespace(normTerm);
            var primary = new PreparedSearchToken(rawTerm, normTerm, compactTerm);

            var subTokenList = ContextMenuRegistryHelper.SplitCjkBoundaryTokens(normTerm);
            PreparedSearchToken[] subTokens = null;
            if (subTokenList != null && subTokenList.Count >= 2)
            {
                subTokens = new PreparedSearchToken[subTokenList.Count];
                for (int i = 0; i < subTokenList.Count; i++)
                {
                    string sub = subTokenList[i];
                    string subNorm = ContextMenuRegistryHelper.NormalizeForSearch(sub);
                    string subCompact = ContextMenuRegistryHelper.RemoveAllWhitespace(subNorm);
                    subTokens[i] = new PreparedSearchToken(sub, subNorm, subCompact);
                }
            }

            return new PreparedSearchTerm(primary, subTokens);
        }
    }

    public sealed class ContextMenuItemViewModel : BindableBase
    {
        private readonly Func<ContextMenuItemViewModel, bool, Task<bool>> _onToggle;
        private readonly Action<ContextMenuItemViewModel> _onDelete;
        private readonly Action<ContextMenuItemViewModel, string> _onExport;

        private bool _isExpanded;
        private bool _iconLoaded;
        private ImageSource _icon;
        private bool _isUpdatingToggle;

        private string _searchRawBlob;
        private string _searchNormBlob;
        private string _searchCompactBlob;

        private ICommand _toggleExpandCommand;
        private ICommand _deleteCommand;
        private ICommand _openRegeditCommand;
        private ICommand _openFileLocationCommand;
        private ICommand _exportRegCommand;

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

                ImageSource cached;
                if (ContextMenuNative.TryGetCachedIcon(Entry.IconLocation, Entry.FilePath, Entry.FallbackExtension, out cached))
                {
                    _iconLoaded = true;
                    _icon = cached;
                    return _icon;
                }

                if (!_iconLoaded)
                {
                    _iconLoaded = true;
                    LoadIconAsync();
                }

                return _icon;
            }
        }

        private async void LoadIconAsync()
        {
            try
            {
                ImageSource loaded = await ContextMenuNative.LoadWpfIconAsync(
                    Entry.IconLocation,
                    Entry.FilePath,
                    Entry.FallbackExtension).ConfigureAwait(false);
                if (loaded != null)
                {
                    _icon = loaded;
                    var dispatcher = Application.Current != null ? Application.Current.Dispatcher : null;
                    if (dispatcher != null && !dispatcher.HasShutdownStarted)
                    {
                        var op = dispatcher.BeginInvoke(
                            DispatcherPriority.Background,
                            new Action(() => RaisePropertyChanged(nameof(Icon))));
                        GC.KeepAlive(op);
                    }
                }
            }
            catch
            {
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

        public ICommand ToggleExpandCommand =>
            _toggleExpandCommand ?? (_toggleExpandCommand = new RelayCommand(() => IsExpanded = !IsExpanded));

        public ICommand DeleteCommand =>
            _deleteCommand ?? (_deleteCommand = new RelayCommand(() => { if (!IsProtected && _onDelete != null) _onDelete(this); }));

        public ICommand OpenRegeditCommand =>
            _openRegeditCommand ?? (_openRegeditCommand = new RelayCommand(() => { if (IsRegistryEntry) ContextMenuNative.OpenInRegedit(Entry.FullRegistryPath); }));

        public ICommand OpenFileLocationCommand =>
            _openFileLocationCommand ?? (_openFileLocationCommand = new RelayCommand(() => { if (HasFilePath) ContextMenuNative.OpenFileLocation(Entry.FilePath); }));

        public ICommand ExportRegCommand =>
            _exportRegCommand ?? (_exportRegCommand = new RelayCommand(() => { if (IsRegistryEntry && Entry.Kind != ContextMenuEntryKind.Win11PackagedCom) ExecuteExportReg(); }));

        public ContextMenuItemViewModel(
            ContextMenuEntry entry,
            Func<ContextMenuItemViewModel, bool, Task<bool>> onToggle,
            Action<ContextMenuItemViewModel> onDelete,
            Action<ContextMenuItemViewModel, string> onExport)
        {
            Entry = entry;
            _onToggle = onToggle;
            _onDelete = onDelete;
            _onExport = onExport;
        }

        internal void EnsureSearchIndex()
        {
            if (_searchRawBlob != null)
            {
                return;
            }

            var rawSb = new StringBuilder(192);
            var normSb = new StringBuilder(192);
            var compactSb = new StringBuilder(192);

            AppendSearchField(rawSb, normSb, compactSb, DisplayName);
            AppendSearchField(rawSb, normSb, compactSb, SoftwareGroupName);
            AppendSearchField(rawSb, normSb, compactSb, SubTitle);
            AppendSearchField(rawSb, normSb, compactSb, Entry.SearchKeywords);
            AppendSearchField(rawSb, normSb, compactSb, FullLocationText);
            AppendSearchField(rawSb, normSb, compactSb, FilePath);
            AppendSearchField(rawSb, normSb, compactSb, ClsidText);

            if (Entry.AssociatedTargets != null)
            {
                for (int i = 0; i < Entry.AssociatedTargets.Count; i++)
                {
                    AppendSearchField(rawSb, normSb, compactSb, Entry.AssociatedTargets[i]);
                }
            }

            _searchRawBlob = rawSb.ToString();
            _searchNormBlob = normSb.ToString();
            _searchCompactBlob = compactSb.ToString();
        }

        private static void AppendSearchField(StringBuilder rawSb, StringBuilder normSb, StringBuilder compactSb, string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            if (rawSb.Length > 0)
            {
                rawSb.Append('\n');
            }
            rawSb.Append(value);

            string norm = ContextMenuRegistryHelper.NormalizeForSearch(value);
            if (!string.IsNullOrEmpty(norm))
            {
                if (normSb.Length > 0)
                {
                    normSb.Append('\n');
                }
                normSb.Append(norm);

                string compact = ContextMenuRegistryHelper.RemoveAllWhitespace(norm);
                if (!string.IsNullOrEmpty(compact))
                {
                    if (compactSb.Length > 0)
                    {
                        compactSb.Append('\n');
                    }
                    compactSb.Append(compact);
                }
            }
        }

        internal bool MatchesSearch(PreparedSearchTerm term)
        {
            EnsureSearchIndex();

            if (MatchesToken(term.Primary))
            {
                return true;
            }

            if (term.SubTokens != null && term.SubTokens.Length >= 2)
            {
                for (int i = 0; i < term.SubTokens.Length; i++)
                {
                    if (!MatchesToken(term.SubTokens[i]))
                    {
                        return false;
                    }
                }
                return true;
            }

            return false;
        }

        private bool MatchesToken(PreparedSearchToken token)
        {
            if (!string.IsNullOrEmpty(token.Raw) &&
                _searchRawBlob.IndexOf(token.Raw, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            if (!string.IsNullOrEmpty(token.Normalized) &&
                _searchNormBlob.IndexOf(token.Normalized, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            if (!string.IsNullOrEmpty(token.Compact) &&
                _searchCompactBlob.IndexOf(token.Compact, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            return false;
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

                InvalidateSearchIndex();
                RaisePropertyChanged(nameof(IsEnabled));
                RaisePropertyChanged(nameof(FullLocationText));
            }
            finally
            {
                _isUpdatingToggle = false;
            }
        }

        private void InvalidateSearchIndex()
        {
            _searchRawBlob = null;
            _searchNormBlob = null;
            _searchCompactBlob = null;
        }

        public void SyncStateFromEntry()
        {
            _isUpdatingToggle = true;
            try
            {
                InvalidateSearchIndex();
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

            if (dlg.ShowDialog() == true && _onExport != null)
            {
                _onExport(this, dlg.FileName);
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
