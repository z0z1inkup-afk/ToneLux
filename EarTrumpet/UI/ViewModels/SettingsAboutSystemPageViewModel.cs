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

        public ICommand OpenRepoCommand { get; }
        public ICommand OpenDiagnosticsCommand { get; }
        public ICommand OpenEarTrumpetRefCommand { get; }
        public ICommand OpenTranslucentTbRefCommand { get; }
        public ICommand OpenMemReductRefCommand { get; }
        public ICommand OpenEdgeStudioRefCommand { get; }
        public ICommand OpenNewtonsoftRefCommand { get; }

        public SettingsAboutSystemPageViewModel(Action openDiagnostics, AppSettings settings) : base(null)
        {
            _openDiagnostics = openDiagnostics;

            Title = "关于与系统";
            Glyph = "\xE946";
            VersionText = $"ToneLux {App.PackageVersion}";

            OpenRepoCommand = new RelayCommand(() => ProcessHelper.StartNoThrow("https://github.com/z0z1inkup-afk/ToneLux"));
            OpenDiagnosticsCommand = new RelayCommand(OpenDiagnostics);
            OpenEarTrumpetRefCommand = new RelayCommand(() => ProcessHelper.StartNoThrow("https://github.com/File-New-Project/EarTrumpet"));
            OpenTranslucentTbRefCommand = new RelayCommand(() => ProcessHelper.StartNoThrow("https://github.com/TranslucentTB/TranslucentTB"));
            OpenMemReductRefCommand = new RelayCommand(() => ProcessHelper.StartNoThrow("https://github.com/henrypp/memreduct"));
            OpenEdgeStudioRefCommand = new RelayCommand(() => ProcessHelper.StartNoThrow("https://github.com/z0z1inkup-afk/EdgeStudio"));
            OpenNewtonsoftRefCommand = new RelayCommand(() => ProcessHelper.StartNoThrow("https://github.com/JamesNK/Newtonsoft.Json"));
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
