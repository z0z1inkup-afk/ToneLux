using EarTrumpet.Interop.Helpers;
using EarTrumpet.UI.Helpers;
using System;
using System.Diagnostics;
using System.Windows.Input;

namespace EarTrumpet.UI.ViewModels
{
    public class SettingsAboutSystemPageViewModel : SettingsPageViewModel
    {
        private readonly Action _openDiagnostics;

        public string VersionText { get; }

        public ICommand OpenSoundsControlPanelCommand { get; }
        public ICommand OpenPlaybackDevicesCommand { get; }
        public ICommand OpenRecordingDevicesCommand { get; }
        public ICommand OpenLegacyMixerCommand { get; }
        public ICommand OpenRepoCommand { get; }
        public ICommand OpenDiagnosticsCommand { get; }
        public ICommand OpenEarTrumpetRefCommand { get; }
        public ICommand OpenNewtonsoftRefCommand { get; }
        public ICommand OpenTranslucentTbRefCommand { get; }

        public SettingsAboutSystemPageViewModel(Action openDiagnostics, AppSettings settings) : base(null)
        {
            _openDiagnostics = openDiagnostics;

            Title = "关于与系统";
            Glyph = "\xE946";
            VersionText = $"ToneLux {App.PackageVersion}";

            OpenSoundsControlPanelCommand = new RelayCommand(() => LegacyControlPanelHelper.Open("sounds"));
            OpenPlaybackDevicesCommand = new RelayCommand(() => LegacyControlPanelHelper.Open("playback"));
            OpenRecordingDevicesCommand = new RelayCommand(() => LegacyControlPanelHelper.Open("recording"));
            OpenLegacyMixerCommand = new RelayCommand(LegacyControlPanelHelper.StartLegacyAudioMixer);

            OpenRepoCommand = new RelayCommand(() => ProcessHelper.StartNoThrow("https://github.com/z0z1inkup-afk/ToneLux"));
            OpenDiagnosticsCommand = new RelayCommand(OpenDiagnostics);
            OpenEarTrumpetRefCommand = new RelayCommand(() => ProcessHelper.StartNoThrow("https://github.com/File-New-Project/EarTrumpet"));
            OpenNewtonsoftRefCommand = new RelayCommand(() => ProcessHelper.StartNoThrow("https://github.com/JamesNK/Newtonsoft.Json"));
            OpenTranslucentTbRefCommand = new RelayCommand(() => ProcessHelper.StartNoThrow("https://github.com/TranslucentTB/TranslucentTB"));
        }

        private void OpenDiagnostics()
        {
            if (Keyboard.IsKeyDown(Key.LeftShift) && Keyboard.IsKeyDown(Key.LeftCtrl))
            {
                Trace.WriteLine("SettingsAboutSystemPageViewModel OpenDiagnostics - CRASH");
                throw new Exception("This is an intentional crash.");
            }

            _openDiagnostics?.Invoke();
        }
    }
}
