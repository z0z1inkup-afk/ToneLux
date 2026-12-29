using EarTrumpet.DataModel.Audio;
using EarTrumpet.Interop.Helpers;
using EarTrumpet.UI.Helpers;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Windows;

namespace EarTrumpet.UI.ViewModels
{
    public class SwitchableAudioDeviceItemViewModel : BindableBase
    {
        private readonly Action<string, bool> _onChanged;
        private bool _isIncluded;

        public string Id { get; }
        public string DisplayName { get; }

        public bool IsIncluded
        {
            get => _isIncluded;
            set
            {
                if (_isIncluded != value)
                {
                    _isIncluded = value;
                    RaisePropertyChanged(nameof(IsIncluded));
                    _onChanged?.Invoke(Id, value);
                }
            }
        }

        public SwitchableAudioDeviceItemViewModel(string id, string displayName, bool isIncluded, Action<string, bool> onChanged)
        {
            Id = id;
            DisplayName = displayName;
            _isIncluded = isIncluded;
            _onChanged = onChanged;
        }
    }

    public class SettingsGeneralPageViewModel : SettingsPageViewModel, IDisposable
    {
        private readonly AppSettings _settings;
        private readonly IAudioDeviceManager _playbackManager;
        private bool _disposed;

        public bool RunAtStartup
        {
            get => StartupHelper.IsRunAtStartupEnabled();
            set
            {
                StartupHelper.SetRunAtStartup(value);
                RaisePropertyChanged(nameof(RunAtStartup));
            }
        }

        public bool ShowMediaFlyout
        {
            get => _settings.ShowMediaFlyout;
            set
            {
                if (_settings.ShowMediaFlyout != value)
                {
                    _settings.ShowMediaFlyout = value;
                    RaisePropertyChanged(nameof(ShowMediaFlyout));
                }
            }
        }

        public bool UseScrollWheelInTray
        {
            get => _settings.UseScrollWheelInTray;
            set
            {
                if (_settings.UseScrollWheelInTray != value)
                {
                    _settings.UseScrollWheelInTray = value;
                    RaisePropertyChanged(nameof(UseScrollWheelInTray));
                }
            }
        }

        public HotkeyViewModel OpenFlyoutHotkey { get; }
        public HotkeyViewModel SwitchPlaybackDeviceHotkey { get; }
        public ObservableCollection<SwitchableAudioDeviceItemViewModel> SwitchablePlaybackDevices { get; } =
            new ObservableCollection<SwitchableAudioDeviceItemViewModel>();
        public bool HasPlaybackDevices => SwitchablePlaybackDevices.Count > 0;

        public SettingsGeneralPageViewModel(AppSettings settings, IAudioDeviceManager playbackManager = null) : base(null)
        {
            _settings = settings;
            _playbackManager = playbackManager;
            Title = "常规";
            Glyph = "\xE713";

            OpenFlyoutHotkey = new HotkeyViewModel(settings.FlyoutHotkey, h => settings.FlyoutHotkey = h);
            SwitchPlaybackDeviceHotkey = new HotkeyViewModel(settings.SwitchPlaybackDeviceHotkey, h => settings.SwitchPlaybackDeviceHotkey = h);

            if (_playbackManager != null)
            {
                _playbackManager.Devices.CollectionChanged += OnPlaybackDevicesChanged;
            }
            RebuildPlaybackDevices();
        }

        public override bool NavigatingFrom(NavigationCookie cookie)
        {
            CommitAllHotkeys();
            return base.NavigatingFrom(cookie);
        }

        private void CommitAllHotkeys()
        {
            OpenFlyoutHotkey.CommitPendingChanges();
            SwitchPlaybackDeviceHotkey.CommitPendingChanges();
        }

        private void OnPlaybackDevicesChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            var dispatcher = Application.Current != null ? Application.Current.Dispatcher : null;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                RebuildPlaybackDevices();
            }
            else
            {
                dispatcher.BeginInvoke((Action)RebuildPlaybackDevices);
            }
        }

        private void RebuildPlaybackDevices()
        {
            if (_disposed) return;
            var excluded = _settings.ExcludedSwitchDeviceIds ?? new List<string>();
            SwitchablePlaybackDevices.Clear();
            if (_playbackManager != null && _playbackManager.Devices != null)
            {
                foreach (var dev in _playbackManager.Devices.OrderBy(d => d.DisplayName))
                {
                    SwitchablePlaybackDevices.Add(new SwitchableAudioDeviceItemViewModel(
                        dev.Id,
                        dev.DisplayName,
                        !excluded.Contains(dev.Id),
                        OnDeviceInclusionChanged));
                }
            }
            RaisePropertyChanged(nameof(HasPlaybackDevices));
        }

        private void OnDeviceInclusionChanged(string deviceId, bool isIncluded)
        {
            if (string.IsNullOrEmpty(deviceId)) return;

            var excluded = new List<string>(_settings.ExcludedSwitchDeviceIds ?? new List<string>());
            if (isIncluded)
            {
                excluded.RemoveAll(id => string.Equals(id, deviceId, StringComparison.OrdinalIgnoreCase));
            }
            else if (!excluded.Contains(deviceId))
            {
                excluded.Add(deviceId);
            }
            _settings.ExcludedSwitchDeviceIds = excluded;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CommitAllHotkeys();
            if (_playbackManager != null)
            {
                _playbackManager.Devices.CollectionChanged -= OnPlaybackDevicesChanged;
            }
        }
    }
}
