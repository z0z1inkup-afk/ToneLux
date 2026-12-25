using EarTrumpet.DataModel.ContextMenu;
using EarTrumpet.UI.Helpers;
using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace EarTrumpet.UI.ViewModels
{
    public sealed class CustomContextMenuItemViewModel : BindableBase
    {
        private readonly Func<CustomContextMenuItemViewModel, bool, Task<bool>> _onToggle;
        private readonly Action<CustomContextMenuItemViewModel> _onEdit;
        private readonly Action<CustomContextMenuItemViewModel> _onDelete;

        private bool _isUpdatingToggle;
        private bool _iconLoaded;
        private ImageSource _icon;

        public CustomContextMenuDefinition Definition { get; }

        public string DisplayName => Definition.DisplayName;
        public string ScenesSummary => CustomContextMenuService.GetScenesSummary(Definition.Scenes);
        public string CommandPreview => string.IsNullOrWhiteSpace(Definition.Arguments)
            ? Definition.TargetExecutable
            : $"{Definition.TargetExecutable} {Definition.Arguments}";
        public bool RunAsAdmin => Definition.RunAsAdmin;
        public bool ShiftOnly => Definition.ShiftOnly;
        public bool ReplacesSystemTerminal => !string.IsNullOrWhiteSpace(Definition.ReplacedSystemClsid);

        public bool IsEnabled
        {
            get => Definition.IsEnabled;
            set
            {
                if (_isUpdatingToggle || Definition.IsEnabled == value)
                {
                    return;
                }
                HandleToggleAsync(value);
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

                string iconLoc = string.IsNullOrWhiteSpace(Definition.IconPath)
                    ? Definition.TargetExecutable
                    : Definition.IconPath;

                if (ContextMenuNative.TryGetCachedIcon(iconLoc, Definition.TargetExecutable, null, out ImageSource cached))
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
                        ImageSource loaded = ContextMenuNative.LoadWpfIcon(iconLoc, Definition.TargetExecutable, null);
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

        public ICommand EditCommand { get; }
        public ICommand DeleteCommand { get; }

        public CustomContextMenuItemViewModel(
            CustomContextMenuDefinition definition,
            Func<CustomContextMenuItemViewModel, bool, Task<bool>> onToggle,
            Action<CustomContextMenuItemViewModel> onEdit,
            Action<CustomContextMenuItemViewModel> onDelete)
        {
            Definition = definition;
            _onToggle = onToggle;
            _onEdit = onEdit;
            _onDelete = onDelete;

            EditCommand = new RelayCommand(() => _onEdit?.Invoke(this));
            DeleteCommand = new RelayCommand(() => _onDelete?.Invoke(this));
        }

        private async void HandleToggleAsync(bool targetState)
        {
            _isUpdatingToggle = true;
            try
            {
                bool ok = await _onToggle(this, targetState);
                if (!ok)
                {
                    RaisePropertyChanged(nameof(IsEnabled));
                    return;
                }
                RaisePropertyChanged(nameof(IsEnabled));
            }
            finally
            {
                _isUpdatingToggle = false;
            }
        }
    }
}
