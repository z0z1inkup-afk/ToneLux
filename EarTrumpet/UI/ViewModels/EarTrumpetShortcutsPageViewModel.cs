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

    internal class EarTrumpetShortcutsPageViewModel : SettingsPageViewModel, IDisposable
    {
        private static readonly string s_hotkeyNoneText = new HotkeyData().ToString();

        private readonly AppSettings _settings;
        private readonly IAudioDeviceManager _playbackManager;
        private readonly IAudioDeviceManager _recordingManager;
        private bool _disposed;

        public HotkeyViewModel OpenFlyoutHotkey { get; }
        public string DefaultHotKey => s_hotkeyNoneText;

        public HotkeyViewModel OpenMixerHotkey { get; }
        public string DefaultMixerHotKey => s_hotkeyNoneText;

        public HotkeyViewModel OpenSettingsHotkey { get; }
        public string DefaultSettingsHotKey => s_hotkeyNoneText;

        public HotkeyViewModel AbsoluteVolumeUpHotkey { get; }
        public string DefaultAbsoluteVolumeUpHotkey => s_hotkeyNoneText;

        public HotkeyViewModel AbsoluteVolumeDownHotkey { get; }
        public string DefaultAbsoluteVolumeDownHotkey => s_hotkeyNoneText;

        public HotkeyViewModel SwitchPlaybackDeviceHotkey { get; }
        public string DefaultSwitchPlaybackDeviceHotkey => s_hotkeyNoneText;

        public HotkeyViewModel SwitchRecordingDeviceHotkey { get; }
        public string DefaultSwitchRecordingDeviceHotkey => s_hotkeyNoneText;

        public HotkeyViewModel BrightnessUpHotkey { get; }
        public string DefaultBrightnessUpHotkey => s_hotkeyNoneText;

        public HotkeyViewModel BrightnessDownHotkey { get; }
        public string DefaultBrightnessDownHotkey => s_hotkeyNoneText;

        public ObservableCollection<SwitchableAudioDeviceItemViewModel> SwitchablePlaybackDevices { get; } = new ObservableCollection<SwitchableAudioDeviceItemViewModel>();
        public ObservableCollection<SwitchableAudioDeviceItemViewModel> SwitchableRecordingDevices { get; } = new ObservableCollection<SwitchableAudioDeviceItemViewModel>();

        public bool HasPlaybackDevices => SwitchablePlaybackDevices.Count > 0;
        public bool HasRecordingDevices => SwitchableRecordingDevices.Count > 0;

        public EarTrumpetShortcutsPageViewModel(
            AppSettings settings,
            IAudioDeviceManager playbackManager = null,
            IAudioDeviceManager recordingManager = null) : base(null)
        {
            _settings = settings;
            _playbackManager = playbackManager;
            _recordingManager = recordingManager;

            Title = Properties.Resources.ShortcutsPageText;
            Glyph = "\xE765";

            OpenFlyoutHotkey = new HotkeyViewModel(settings.FlyoutHotkey, (newHotkey) => settings.FlyoutHotkey = newHotkey);
            OpenMixerHotkey = new HotkeyViewModel(settings.MixerHotkey, (newHotkey) => settings.MixerHotkey = newHotkey);
            OpenSettingsHotkey = new HotkeyViewModel(settings.SettingsHotkey, (newHotkey) => settings.SettingsHotkey = newHotkey);
            AbsoluteVolumeUpHotkey = new HotkeyViewModel(settings.AbsoluteVolumeUpHotkey, (newHotkey) => settings.AbsoluteVolumeUpHotkey = newHotkey);
            AbsoluteVolumeDownHotkey = new HotkeyViewModel(settings.AbsoluteVolumeDownHotkey, (newHotkey) => settings.AbsoluteVolumeDownHotkey = newHotkey);
            SwitchPlaybackDeviceHotkey = new HotkeyViewModel(settings.SwitchPlaybackDeviceHotkey, (newHotkey) => settings.SwitchPlaybackDeviceHotkey = newHotkey);
            SwitchRecordingDeviceHotkey = new HotkeyViewModel(settings.SwitchRecordingDeviceHotkey, (newHotkey) => settings.SwitchRecordingDeviceHotkey = newHotkey);
            BrightnessUpHotkey = new HotkeyViewModel(settings.BrightnessUpHotkey, (newHotkey) => settings.BrightnessUpHotkey = newHotkey);
            BrightnessDownHotkey = new HotkeyViewModel(settings.BrightnessDownHotkey, (newHotkey) => settings.BrightnessDownHotkey = newHotkey);

            if (_playbackManager != null)
            {
                _playbackManager.Devices.CollectionChanged += OnPlaybackDevicesChanged;
            }
            if (_recordingManager != null)
            {
                _recordingManager.Devices.CollectionChanged += OnRecordingDevicesChanged;
            }

            RebuildDeviceLists();
        }

        public override bool NavigatingFrom(NavigationCookie cookie)
        {
            CommitAllHotkeys();
            return base.NavigatingFrom(cookie);
        }

        private void CommitAllHotkeys()
        {
            OpenFlyoutHotkey.CommitPendingChanges();
            OpenMixerHotkey.CommitPendingChanges();
            OpenSettingsHotkey.CommitPendingChanges();
            AbsoluteVolumeUpHotkey.CommitPendingChanges();
            AbsoluteVolumeDownHotkey.CommitPendingChanges();
            SwitchPlaybackDeviceHotkey.CommitPendingChanges();
            SwitchRecordingDeviceHotkey.CommitPendingChanges();
            BrightnessUpHotkey.CommitPendingChanges();
            BrightnessDownHotkey.CommitPendingChanges();
        }

        private void OnPlaybackDevicesChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            RunOnUiThread(RebuildPlaybackDevices);
        }

        private void OnRecordingDevicesChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            RunOnUiThread(RebuildRecordingDevices);
        }

        private void RebuildDeviceLists()
        {
            RebuildPlaybackDevices();
            RebuildRecordingDevices();
        }

        private void RebuildPlaybackDevices()
        {
            if (_disposed) return;
            var excluded = _settings.ExcludedSwitchDeviceIds ?? new List<string>();
            SwitchablePlaybackDevices.Clear();
            if (_playbackManager?.Devices != null)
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

        private void RebuildRecordingDevices()
        {
            if (_disposed) return;
            var excluded = _settings.ExcludedSwitchDeviceIds ?? new List<string>();
            SwitchableRecordingDevices.Clear();
            if (_recordingManager?.Devices != null)
            {
                foreach (var dev in _recordingManager.Devices.OrderBy(d => d.DisplayName))
                {
                    SwitchableRecordingDevices.Add(new SwitchableAudioDeviceItemViewModel(
                        dev.Id,
                        dev.DisplayName,
                        !excluded.Contains(dev.Id),
                        OnDeviceInclusionChanged));
                }
            }
            RaisePropertyChanged(nameof(HasRecordingDevices));
        }

        private void OnDeviceInclusionChanged(string deviceId, bool isIncluded)
        {
            if (string.IsNullOrEmpty(deviceId)) return;

            var excluded = new List<string>(_settings.ExcludedSwitchDeviceIds ?? new List<string>());
            if (isIncluded)
            {
                excluded.RemoveAll(id => string.Equals(id, deviceId, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                if (!excluded.Contains(deviceId))
                {
                    excluded.Add(deviceId);
                }
            }
            _settings.ExcludedSwitchDeviceIds = excluded;
        }

        private static void RunOnUiThread(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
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

            CommitAllHotkeys();

            if (_playbackManager != null)
            {
                _playbackManager.Devices.CollectionChanged -= OnPlaybackDevicesChanged;
            }
            if (_recordingManager != null)
            {
                _recordingManager.Devices.CollectionChanged -= OnRecordingDevicesChanged;
            }
        }
    }
}
