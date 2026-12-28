using EarTrumpet.DataModel.ContextMenu;
using EarTrumpet.UI.Helpers;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace EarTrumpet.UI.ViewModels
{
    public sealed class ContextMenuSoftwareGroupViewModel : BindableBase
    {
        private readonly Func<ContextMenuSoftwareGroupViewModel, bool, Task<bool>> _onGroupToggle;
        private readonly string _iconLocation;
        private readonly string _fallbackFilePath;
        private readonly string _fallbackExtension;

        private bool _isExpanded;
        private bool _iconLoaded;
        private ImageSource _icon;
        private bool _isUpdatingToggle;

        private int _enabledCount;
        private int _orphanedCount;
        private bool _hasToggleableItems;
        private bool _isAnyToggleableEnabled;

        public string GroupKey { get; }
        public string DisplayName { get; }
        public string Subtitle { get; }
        public bool IsSystemGroup { get; }

        public ObservableCollection<ContextMenuItemViewModel> Items { get; }

        public int TotalCount => Items.Count;
        public int EnabledCount => _enabledCount;
        public int OrphanedCount => _orphanedCount;
        public bool HasOrphaned => _orphanedCount > 0;
        public string CountBadgeText => TotalCount + " 项";
        public string EnabledBadgeText => $"启用 {_enabledCount}/{TotalCount}";
        public string OrphanedBadgeText => $"残留 {_orphanedCount} 项";
        public bool HasToggleableItems => _hasToggleableItems;

        public bool IsAnyToggleableEnabled
        {
            get => _isAnyToggleableEnabled;
            set
            {
                if (_isUpdatingToggle || !_hasToggleableItems || _isAnyToggleableEnabled == value)
                {
                    return;
                }

                HandleGroupToggleAsync(value);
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

        public ImageSource Icon
        {
            get
            {
                if (_icon != null)
                {
                    return _icon;
                }

                ImageSource cached;
                if (ContextMenuNative.TryGetCachedIcon(_iconLocation, _fallbackFilePath, _fallbackExtension, out cached))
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
                    _iconLocation,
                    _fallbackFilePath,
                    _fallbackExtension).ConfigureAwait(false);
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

        public ICommand ToggleExpandCommand { get; }

        public ContextMenuSoftwareGroupViewModel(
            string groupKey,
            string displayName,
            string subtitle,
            bool isSystemGroup,
            IEnumerable<ContextMenuItemViewModel> items,
            bool initialExpanded,
            Func<ContextMenuSoftwareGroupViewModel, bool, Task<bool>> onGroupToggle)
        {
            GroupKey = groupKey;
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? "未知软件" : displayName;
            Subtitle = subtitle ?? string.Empty;
            IsSystemGroup = isSystemGroup;
            _onGroupToggle = onGroupToggle;
            _isExpanded = initialExpanded;

            Items = new ObservableCollection<ContextMenuItemViewModel>(items ?? Enumerable.Empty<ContextMenuItemViewModel>());
            RecalculateStats();

            ContextMenuEntry iconSourceEntry = null;
            for (int i = 0; i < Items.Count; i++)
            {
                var e = Items[i].Entry;
                if (!string.IsNullOrWhiteSpace(e.SoftwareGroupIconLocation) ||
                    !string.IsNullOrWhiteSpace(e.IconLocation) ||
                    !string.IsNullOrWhiteSpace(e.FilePath) ||
                    !string.IsNullOrWhiteSpace(e.FallbackExtension))
                {
                    iconSourceEntry = e;
                    break;
                }
            }

            if (iconSourceEntry != null)
            {
                _iconLocation = !string.IsNullOrWhiteSpace(iconSourceEntry.SoftwareGroupIconLocation)
                    ? iconSourceEntry.SoftwareGroupIconLocation
                    : iconSourceEntry.IconLocation;
                _fallbackFilePath = iconSourceEntry.FilePath;
                _fallbackExtension = iconSourceEntry.FallbackExtension;
            }

            ToggleExpandCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
        }

        private void RecalculateStats()
        {
            int enabled = 0;
            int orphaned = 0;
            bool hasToggleable = false;
            bool anyToggleableEnabled = false;

            for (int i = 0; i < Items.Count; i++)
            {
                var item = Items[i];
                bool itemEnabled = item.IsEnabled;
                if (itemEnabled)
                {
                    enabled++;
                }
                if (item.IsOrphaned)
                {
                    orphaned++;
                }
                if (!item.IsProtected)
                {
                    hasToggleable = true;
                    if (itemEnabled)
                    {
                        anyToggleableEnabled = true;
                    }
                }
            }

            _enabledCount = enabled;
            _orphanedCount = orphaned;
            _hasToggleableItems = hasToggleable;
            _isAnyToggleableEnabled = anyToggleableEnabled;
        }

        private async void HandleGroupToggleAsync(bool targetState)
        {
            _isUpdatingToggle = true;
            try
            {
                if (_onGroupToggle != null)
                {
                    await _onGroupToggle(this, targetState);
                }
                RefreshStats();
            }
            finally
            {
                _isUpdatingToggle = false;
            }
        }

        public void RefreshStats()
        {
            bool prevUpdating = _isUpdatingToggle;
            _isUpdatingToggle = true;
            try
            {
                RecalculateStats();
                RaisePropertyChanged(nameof(TotalCount));
                RaisePropertyChanged(nameof(EnabledCount));
                RaisePropertyChanged(nameof(OrphanedCount));
                RaisePropertyChanged(nameof(HasOrphaned));
                RaisePropertyChanged(nameof(CountBadgeText));
                RaisePropertyChanged(nameof(EnabledBadgeText));
                RaisePropertyChanged(nameof(OrphanedBadgeText));
                RaisePropertyChanged(nameof(HasToggleableItems));
                RaisePropertyChanged(nameof(IsAnyToggleableEnabled));
            }
            finally
            {
                _isUpdatingToggle = prevUpdating;
            }
        }
    }
}
