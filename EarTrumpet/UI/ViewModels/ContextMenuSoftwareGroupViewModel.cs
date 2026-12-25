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

        public string GroupKey { get; }
        public string DisplayName { get; }
        public string Subtitle { get; }
        public bool IsSystemGroup { get; }

        public ObservableCollection<ContextMenuItemViewModel> Items { get; }

        public int TotalCount => Items.Count;
        public int EnabledCount => Items.Count(i => i.IsEnabled);
        public int OrphanedCount => Items.Count(i => i.IsOrphaned);
        public bool HasOrphaned => OrphanedCount > 0;
        public string CountBadgeText => TotalCount + " 项";
        public string EnabledBadgeText => $"启用 {EnabledCount}/{TotalCount}";
        public string OrphanedBadgeText => $"残留 {OrphanedCount} 项";
        public bool HasToggleableItems => Items.Any(i => !i.IsProtected);

        public bool IsAnyToggleableEnabled
        {
            get => Items.Any(i => !i.IsProtected && i.IsEnabled);
            set
            {
                if (_isUpdatingToggle || !HasToggleableItems || IsAnyToggleableEnabled == value)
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

                if (ContextMenuNative.TryGetCachedIcon(_iconLocation, _fallbackFilePath, _fallbackExtension, out ImageSource cached))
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
                        ImageSource loaded = ContextMenuNative.LoadWpfIcon(_iconLocation, _fallbackFilePath, _fallbackExtension);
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

            var iconSourceEntry = Items
                .Select(i => i.Entry)
                .FirstOrDefault(e => !string.IsNullOrWhiteSpace(e.SoftwareGroupIconLocation) ||
                                     !string.IsNullOrWhiteSpace(e.IconLocation) ||
                                     !string.IsNullOrWhiteSpace(e.FilePath) ||
                                     !string.IsNullOrWhiteSpace(e.FallbackExtension));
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
