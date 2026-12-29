using EarTrumpet.DataModel.Audio;
using EarTrumpet.DataModel.Brightness;
using EarTrumpet.DataModel.ContextMenu;
using EarTrumpet.DataModel.Media;
using EarTrumpet.DataModel.Memory;
using EarTrumpet.DataModel.Taskbar;
using EarTrumpet.DataModel.TrayHide;
using EarTrumpet.DataModel.WindowsAudio;
using EarTrumpet.Diagnosis;
using EarTrumpet.Extensibility;
using EarTrumpet.Extensibility.Hosting;
using EarTrumpet.Extensions;
using EarTrumpet.Interop;
using EarTrumpet.Interop.Helpers;
using EarTrumpet.UI.Helpers;
using EarTrumpet.UI.ViewModels;
using EarTrumpet.UI.Views;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace EarTrumpet
{
    public partial class App
    {
        public static bool IsShuttingDown { get; private set; }
        public static bool HasIdentity { get; private set; }
        public static bool HasDevIdentity { get; private set; }
        public static string PackageName { get; private set; }
        public static Version PackageVersion { get; private set; }
        public static TimeSpan Duration => s_appTimer.Elapsed;

        public FlyoutWindow FlyoutWindow { get; private set; }
        public DeviceCollectionViewModel CollectionViewModel { get; private set; }

        private static readonly Stopwatch s_appTimer = Stopwatch.StartNew();
        private FlyoutViewModel _flyoutViewModel;

        private ShellNotifyIcon _trayIcon;
        private WindowHolder _mixerWindow;
        private WindowHolder _settingsWindow;
        private ErrorReporter _errorReporter;
        private IAudioDeviceManager _playbackDeviceManager;
        private IAudioDeviceManager _recordingDeviceManager;
        private DeviceSwitchOsdWindow _deviceSwitchOsd;
        private SmtcMediaService _smtcMediaService;
        private MediaFlyoutWindow _mediaFlyoutWindow;
        private BrightnessManager _brightnessManager;
        private TaskbarTransparencyManager _taskbarTransparencyManager;
        private MemoryCleanerService _memoryCleanerService;
        private MemoryWidgetViewModel _memoryWidgetViewModel;
        private MemoryWidgetWindow _memoryWidgetWindow;
        private SystemTrayManager _systemTrayManager;
        private TrayIconActionService _trayIconActionService;
        private SecondaryTrayWindow _secondaryTrayWindow;

        public static AppSettings Settings { get; private set; }

        private void OnAppStartup(object sender, StartupEventArgs e)
        {
            // 看门狗模式必须在单实例 Mutex 之前处理
            if (TrayWindowRestoreHelper.TryHandleWatchdogCli(e.Args, out int watchdogExitCode))
            {
                Shutdown(watchdogExitCode);
                return;
            }
            if (ContextMenuService.TryHandleElevatedCli(e.Args, out int cliExitCode))
            {
                Shutdown(cliExitCode);
                return;
            }
            if (MemoryCleanerService.TryHandleElevatedCli(e.Args, out int memCliExitCode))
            {
                Shutdown(memCliExitCode);
                return;
            }

            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

            Exit += (_, __) => IsShuttingDown = true;
            HasIdentity = PackageHelper.CheckHasIdentity();
            HasDevIdentity = PackageHelper.HasDevIdentity();
            PackageVersion = PackageHelper.GetVersion(HasIdentity);
            PackageName = PackageHelper.GetFamilyName(HasIdentity);

            Settings = new AppSettings();
            _errorReporter = new ErrorReporter(Settings);

            if (SingleInstanceAppMutex.TakeExclusivity())
            {
                Exit += (_, __) => SingleInstanceAppMutex.ReleaseExclusivity();

                try
                {
                    ContinueStartup();
                }
                catch (Exception ex) when (IsCriticalFontLoadFailure(ex))
                {
                    ErrorReporter.LogWarning(ex);
                    OnCriticalFontLoadFailure();
                }
            }
            else
            {
                Shutdown();
            }
        }

        private void ContinueStartup()
        {
            ((UI.Themes.Manager)Resources["ThemeManager"]).Load();

            var deviceManager = WindowsAudioFactory.Create(AudioDeviceKind.Playback);
            _playbackDeviceManager = deviceManager;
            deviceManager.Loaded += (_, __) => CompleteStartup();
            CollectionViewModel = new DeviceCollectionViewModel(deviceManager, Settings);

            _trayIcon = new ShellNotifyIcon(new TaskbarIconSource(CollectionViewModel, Settings));
            Exit += (_, __) => _trayIcon.IsVisible = false;
            CollectionViewModel.TrayPropertyChanged += () => _trayIcon.SetTooltip(CollectionViewModel.GetTrayToolTip());

            _smtcMediaService = new SmtcMediaService();
            var mediaViewModel = new MediaFlyoutViewModel(_smtcMediaService);
            _mediaFlyoutWindow = new MediaFlyoutWindow(mediaViewModel);

            _brightnessManager = new BrightnessManager();
            Exit += (_, __) => _brightnessManager?.Dispose();

            _flyoutViewModel = new FlyoutViewModel(
                CollectionViewModel,
                () => _trayIcon.SetFocus(),
                Settings,
                () =>
                {
                    if (_mediaFlyoutWindow != null && User32.GetForegroundWindow() == _mediaFlyoutWindow.GetHandle())
                    {
                        Dispatcher.BeginInvoke((Action)(() =>
                        {
                            if (FlyoutWindow != null && _flyoutViewModel.State == FlyoutViewState.Open)
                            {
                                User32.SetForegroundWindow(FlyoutWindow.GetHandle());
                                FlyoutWindow.Activate();
                            }
                        }));
                        return true;
                    }
                    return false;
                },
                _brightnessManager);
            FlyoutWindow = new FlyoutWindow(_flyoutViewModel, _mediaFlyoutWindow);
            // Initialize the FlyoutWindow last because its Show/Hide cycle will pump messages, causing UI frames
            // to be executed, breaking the assumption that startup is complete.
            FlyoutWindow.Initialize();
            _mediaFlyoutWindow.Initialize();
        }

        private void CompleteStartup()
        {
            AddonManager.Load(shouldLoadInternalAddons: HasDevIdentity);
            Exit += (_, __) => AddonManager.Shutdown();
#if DEBUG
            DebugHelpers.Add();
#endif
            _mixerWindow = new WindowHolder(CreateMixerExperience);
            _settingsWindow = new WindowHolder(CreateSettingsExperience);
            _recordingDeviceManager = WindowsAudioFactory.Create(AudioDeviceKind.Recording);
            _deviceSwitchOsd = new DeviceSwitchOsdWindow(Settings);
            _deviceSwitchOsd.Initialize();
            _ = _brightnessManager.InitializeAsync();
            _ = _smtcMediaService.InitializeAsync();
            Settings.ShowMediaFlyoutChanged += enabled =>
            {
                if (enabled)
                {
                    _ = _smtcMediaService?.RefreshMediaInfoAsync();
                }
            };

            Settings.FlyoutHotkeyTyped += () => _flyoutViewModel.OpenFlyout(InputType.Keyboard);
            Settings.SwitchPlaybackDeviceHotkeyTyped += () => CycleDefaultDevice(_playbackDeviceManager, isRecording: false);
            Settings.BrightnessUpHotkeyTyped += () => AdjustBrightnessByHotkey(Settings.BrightnessStep);
            Settings.BrightnessDownHotkeyTyped += () => AdjustBrightnessByHotkey(-Settings.BrightnessStep);
            Settings.RegisterHotkeys();
            StartupHelper.SyncStartupPathIfEnabled();

            _taskbarTransparencyManager = new TaskbarTransparencyManager(Settings);
            Exit += (_, __) => _taskbarTransparencyManager?.Dispose();
            SessionEnding += (_, __) => _taskbarTransparencyManager?.Dispose();
            _taskbarTransparencyManager.Start();

            _memoryCleanerService = new MemoryCleanerService(Settings);
            _memoryCleanerService.CleanCompleted += OnMemoryCleanCompleted;
            Settings.MemoryCleanHotkeyTyped += () => _ = _memoryCleanerService?.CleanAsync(MemoryCleanSource.Hotkey, allowUacPrompt: true);
            Exit += (_, __) => _memoryCleanerService?.Dispose();
            _memoryCleanerService.Start();

            _memoryWidgetViewModel = new MemoryWidgetViewModel(
                _memoryCleanerService,
                Settings,
                () => OpenSettingsPage<SettingsMemoryPageViewModel>());
            _memoryWidgetWindow = new MemoryWidgetWindow(_memoryWidgetViewModel, Settings);
            Settings.MemoryWidgetHotkeyTyped += () => _memoryWidgetWindow?.ToggleVisibility();
            Exit += (_, __) =>
            {
                _memoryWidgetWindow?.ShutdownWidget();
                _memoryWidgetViewModel?.Dispose();
            };
            _memoryWidgetWindow.ApplySettingsAndSyncVisibility();

            // 托盘图标隐藏：启动残留自愈 + 核心引擎 + 二级收纳面板 + 任务栏重建自愈
            TrayWindowRestoreHelper.TryRecoverStaleSnapshotOnStartup();
            _systemTrayManager = new SystemTrayManager(Dispatcher, () => Settings.TrayHide);
            _trayIconActionService = new TrayIconActionService(
                Dispatcher,
                RemoveProcessFromTrayHide,
                () => IsShuttingDown);
            _secondaryTrayWindow = new SecondaryTrayWindow(
                _systemTrayManager,
                _trayIconActionService,
                () => Settings.TrayHide,
                OpenSettingsPage<SettingsTrayHidePageViewModel>);
            _trayIcon.TaskbarCreated += (_, __) => SystemTrayManager.NotifyTaskbarCreated();
            Settings.TrayHideSettingsChanged += () => _systemTrayManager?.Reconcile();
            Settings.SecondaryTrayHotkeyTyped += () => _secondaryTrayWindow?.ToggleOrShow();
            Settings.TrayTempReleaseHotkeyTyped += () => _systemTrayManager?.ToggleTemporaryReleaseAll();
            Action shutdownTrayHide = () =>
            {
                _secondaryTrayWindow?.ShutdownFlyout();
                _trayIconActionService?.Dispose();
                _systemTrayManager?.RestoreAllHiddenTrayIconsSync();
                _systemTrayManager?.Dispose();
            };
            Exit += (_, __) => shutdownTrayHide();
            SessionEnding += (_, __) => shutdownTrayHide();
            _systemTrayManager.Reconcile();
            SystemTrayManager.TriggerBackgroundIconCacheWarmup();

            _trayIcon.PrimaryInvoke += (_, type) => _flyoutViewModel.OpenFlyout(type);
            _trayIcon.SecondaryInvoke += (_, args) => _trayIcon.ShowContextMenu(GetTrayContextMenuItems(), args.Point);
            _trayIcon.TertiaryInvoke += (_, __) => CollectionViewModel.Default?.ToggleMute.Execute(null);
            _trayIcon.Scrolled += trayIconScrolled;
            _trayIcon.SetTooltip(CollectionViewModel.GetTrayToolTip());
            _trayIcon.IsVisible = true;

            DisplayFirstRunExperience();
        }

        private void trayIconScrolled(object _, int wheelDelta)
        {
            if (Settings.UseScrollWheelInTray && (!Settings.UseGlobalMouseWheelHook || _flyoutViewModel.State == FlyoutViewState.Hidden))
            {
                var hWndTray = WindowsTaskbar.GetTrayToolbarWindowHwnd();
                var hWndTooltip = User32.SendMessage(hWndTray, User32.TB_GETTOOLTIPS, IntPtr.Zero, IntPtr.Zero);
                User32.SendMessage(hWndTooltip, User32.TTM_POPUP, IntPtr.Zero, IntPtr.Zero);
                
                CollectionViewModel.Default?.IncrementVolume(Math.Sign(wheelDelta) * 2);
                if (Settings.ShowOsdOnVolumeAdjust && _flyoutViewModel.State == FlyoutViewState.Hidden && _playbackDeviceManager?.Default != null)
                {
                    _deviceSwitchOsd?.ShowForDevice(_playbackDeviceManager.Default, isRecording: false);
                }
            }
        }

        private void DisplayFirstRunExperience()
        {
            if (!Settings.HasShownFirstRun
#if DEBUG
                || Keyboard.IsKeyDown(Key.LeftCtrl)
#endif
                )
            {
                Trace.WriteLine($"App DisplayFirstRunExperience Showing welcome dialog");
                Settings.HasShownFirstRun = true;

                var dialog = new DialogWindow { DataContext = new WelcomeViewModel(Settings) };
                dialog.Show();
                dialog.RaiseWindow();
            }
        }

        private bool IsCriticalFontLoadFailure(Exception ex)
        {
            return ex.StackTrace.Contains("MS.Internal.Text.TextInterface.FontFamily.GetFirstMatchingFont") ||
                   ex.StackTrace.Contains("MS.Internal.Text.Line.Format");
        }

        private void OnCriticalFontLoadFailure()
        {
            Trace.WriteLine($"App OnCriticalFontLoadFailure");

            new Thread(() =>
            {
                if (MessageBox.Show(
                    EarTrumpet.Properties.Resources.CriticalFailureFontLookupHelpText,
                    EarTrumpet.Properties.Resources.CriticalFailureDialogHeaderText,
                    MessageBoxButton.OKCancel,
                    MessageBoxImage.Error,
                    MessageBoxResult.OK) == MessageBoxResult.OK)
                {
                    Trace.WriteLine($"App OnCriticalFontLoadFailure OK");
                    ProcessHelper.StartNoThrow("https://github.com/z0z1inkup-afk/ToneLux");
                }
                Environment.Exit(0);
            }).Start();

            // Stop execution because callbacks to the UI thread will likely cause another cascading font error.
            new AutoResetEvent(false).WaitOne();
        }

        private void RemoveProcessFromTrayHide(string processName)
        {
            string clean = TrayHideSettings.CleanProcessName(processName);
            if (clean.Length == 0) return;

            var updated = Settings.TrayHide.Clone();
            updated.ProcessNames.RemoveAll(n => string.Equals(n, clean, StringComparison.OrdinalIgnoreCase));
            Settings.TrayHide = updated;
            _systemTrayManager?.RestoreForProcess(0, clean, false);
        }

        private void OpenSettingsPage<TPage>() where TPage : SettingsPageViewModel
        {
            _settingsWindow.OpenOrBringToFront(win =>
            {
                (win.DataContext as SettingsViewModel)?.SelectPageByType<TPage>();
            });
        }

        private IEnumerable<ContextMenuItem> GetTrayContextMenuItems()
        {
            var ret = new List<ContextMenuItem>();

            // 1. 输出设备（<= 4 个时直接平铺以便秒切，> 4 个时折叠为子菜单）
            var outputItems = CollectionViewModel.AllDevices.OrderBy(x => x.DisplayName).Select(dev => new ContextMenuItem
            {
                DisplayName = dev.DisplayName,
                IsChecked = dev.Id == CollectionViewModel.Default?.Id,
                Command = new RelayCommand(() => dev.MakeDefaultDevice()),
            }).ToList();

            if (!outputItems.Any())
            {
                ret.Add(new ContextMenuHeader { DisplayName = "输出设备" });
                ret.Add(new ContextMenuItem
                {
                    DisplayName = EarTrumpet.Properties.Resources.ContextMenuNoDevices,
                    IsEnabled = false,
                });
            }
            else if (outputItems.Count <= 4)
            {
                ret.Add(new ContextMenuHeader { DisplayName = "输出设备" });
                ret.AddRange(outputItems);
            }
            else
            {
                ret.Add(new ContextMenuItem
                {
                    DisplayName = "输出设备",
                    IconGlyph = "\xE7F5",
                    Children = outputItems
                });
            }

            // 2. 输入设备（存在可用设备且 <= 4 个时直接在输出设备下方平铺显示，> 4 个时折叠为子菜单）
            var inputItems = _recordingDeviceManager?.Devices?
                .OrderBy(x => x.DisplayName)
                .Select(dev => new ContextMenuItem
                {
                    DisplayName = dev.DisplayName,
                    IsChecked = dev.Id == _recordingDeviceManager.Default?.Id,
                    Command = new RelayCommand(() =>
                    {
                        if (_recordingDeviceManager != null)
                        {
                            _recordingDeviceManager.Default = dev;
                        }
                    }),
                })
                .ToList();

            if (inputItems != null && inputItems.Any())
            {
                ret.Add(new ContextMenuSeparator());
                if (inputItems.Count <= 4)
                {
                    ret.Add(new ContextMenuHeader { DisplayName = "输入设备" });
                    ret.AddRange(inputItems);
                }
                else
                {
                    ret.Add(new ContextMenuItem
                    {
                        DisplayName = "输入设备",
                        IconGlyph = "\xE720",
                        Children = inputItems
                    });
                }
            }

            // 3. 功能与快捷设置（直达常用开关与二级设置页）
            bool tbEnabled = Settings.TaskbarTransparency?.IsEnabled ?? false;
            var taskbarChildren = new List<ContextMenuItem>
            {
                new ContextMenuItem
                {
                    DisplayName = "启用任务栏透明",
                    IsChecked = tbEnabled,
                    Command = new RelayCommand(() =>
                    {
                        var updated = (Settings.TaskbarTransparency ?? TaskbarTransparencySettings.CreateDefault()).Clone();
                        updated.IsEnabled = !updated.IsEnabled;
                        Settings.TaskbarTransparency = updated;
                    })
                },
                new ContextMenuItem
                {
                    DisplayName = "强制刷新任务栏",
                    IconGlyph = "\xE72C",
                    IsEnabled = tbEnabled,
                    Command = new RelayCommand(() => _taskbarTransparencyManager?.ForceRefresh())
                },
                new ContextMenuSeparator(),
                new ContextMenuItem
                {
                    DisplayName = "任务栏透明设置",
                    IconGlyph = "\xE713",
                    Command = new RelayCommand(OpenSettingsPage<SettingsTaskbarPageViewModel>)
                }
            };

            var cmChildren = new List<ContextMenuItem>();
            if (ContextMenuNative.IsWindows11())
            {
                bool isClassic = ContextMenuRegistryHelper.IsWin11ClassicMenuEnabled();
                cmChildren.Add(new ContextMenuItem
                {
                    DisplayName = "Win11 经典右键菜单",
                    IsChecked = isClassic,
                    Command = new RelayCommand(async () =>
                    {
                        var result = await new ContextMenuService().SetWin11ClassicMenuAsync(!isClassic);
                        if (result.Success)
                        {
                            var choice = MessageBox.Show(
                                $"{result.Message}\n\n是否现在重启资源管理器以立即生效？",
                                "ToneLux",
                                MessageBoxButton.YesNo,
                                MessageBoxImage.Question);
                            if (choice == MessageBoxResult.Yes)
                            {
                                ContextMenuNative.RestartExplorer();
                            }
                        }
                        else
                        {
                            MessageBox.Show(
                                result.Message,
                                "ToneLux",
                                MessageBoxButton.OK,
                                MessageBoxImage.Error);
                        }
                    })
                });
            }
            cmChildren.Add(new ContextMenuItem
            {
                DisplayName = "重启资源管理器",
                IconGlyph = "\xE72C",
                Command = new RelayCommand(ContextMenuNative.RestartExplorer)
            });
            cmChildren.Add(new ContextMenuSeparator());
            cmChildren.Add(new ContextMenuItem
            {
                DisplayName = "右键菜单与自定义项设置",
                IconGlyph = "\xE713",
                Command = new RelayCommand(OpenSettingsPage<SettingsContextMenuPageViewModel>)
            });

            var memSnapshot = MemoryNative.GetMemorySnapshot();
            var memChildren = new List<ContextMenuItem>
            {
                new ContextMenuHeader
                {
                    DisplayName = $"物理内存 {memSnapshot.Physical.Percent}%（{MemoryFormatHelper.FormatBytes(memSnapshot.Physical.UsedBytes)} / {MemoryFormatHelper.FormatBytes(memSnapshot.Physical.TotalBytes)}）"
                },
                new ContextMenuItem
                {
                    DisplayName = "立即清理内存",
                    IconGlyph = "\xE74D",
                    Command = new RelayCommand(() => _ = _memoryCleanerService?.CleanAsync(MemoryCleanSource.TrayMenu, allowUacPrompt: true))
                },
                new ContextMenuItem
                {
                    DisplayName = Settings.MemoryWidget.IsEnabled ? "隐藏内存悬浮框" : "显示内存悬浮框",
                    IconGlyph = "\xE7F4",
                    Command = new RelayCommand(() => _memoryWidgetWindow?.ToggleVisibility())
                },
                new ContextMenuSeparator(),
                new ContextMenuItem
                {
                    DisplayName = "内存清理设置",
                    IconGlyph = "\xE713",
                    Command = new RelayCommand(OpenSettingsPage<SettingsMemoryPageViewModel>)
                }
            };

            ret.Add(new ContextMenuSeparator());
            ret.Add(new ContextMenuHeader { DisplayName = "功能与快捷设置" });
            ret.Add(new ContextMenuItem
            {
                DisplayName = "任务栏透明",
                IconGlyph = "\xE737",
                Children = taskbarChildren
            });
            ret.Add(new ContextMenuItem
            {
                DisplayName = "右键菜单",
                IconGlyph = "\xE8FD",
                Children = cmChildren
            });
            ret.Add(new ContextMenuItem
            {
                DisplayName = $"内存清理 ({memSnapshot.Physical.Percent}%)",
                IconGlyph = "\xE950",
                Children = memChildren
            });
            var trayHideCfg = Settings.TrayHide;
            bool thEnabled = trayHideCfg.Enabled;
            bool thTempReleasedAll = SystemTrayManager.IsTemporaryReleaseAllActive;
            int thHiddenCount = SystemTrayManager.HiddenProcessCount;
            var trayHideChildren = new List<ContextMenuItem>
            {
                new ContextMenuItem
                {
                    DisplayName = "打开二级托盘收纳面板",
                    IconGlyph = "\xED1A",
                    Command = new RelayCommand(() => _secondaryTrayWindow?.ToggleOrShow())
                },
                new ContextMenuItem
                {
                    DisplayName = "启用托盘图标隐藏",
                    IsChecked = thEnabled,
                    Command = new RelayCommand(() =>
                    {
                        var updated = Settings.TrayHide.Clone();
                        updated.Enabled = !updated.Enabled;
                        Settings.TrayHide = updated;
                    })
                },
                new ContextMenuItem
                {
                    DisplayName = thTempReleasedAll ? "立即收回全部图标" : "临时放出全部图标",
                    IconGlyph = "\xE7B3",
                    IsEnabled = thTempReleasedAll || SystemTrayManager.HiddenIconCount > 0,
                    Command = new RelayCommand(() => _systemTrayManager?.ToggleTemporaryReleaseAll())
                },
                new ContextMenuItem
                {
                    DisplayName = "还原全部隐藏图标",
                    IconGlyph = "\xE72C",
                    IsEnabled = SystemTrayManager.HiddenIconCount > 0 || (trayHideCfg.ProcessNames != null && trayHideCfg.ProcessNames.Count > 0),
                    Command = new RelayCommand(() =>
                    {
                        var updated = Settings.TrayHide.Clone();
                        updated.ProcessNames.Clear();
                        Settings.TrayHide = updated;
                        _systemTrayManager?.RestoreAll();
                    })
                },
                new ContextMenuSeparator(),
                new ContextMenuItem
                {
                    DisplayName = "托盘图标隐藏设置",
                    IconGlyph = "\xE713",
                    Command = new RelayCommand(OpenSettingsPage<SettingsTrayHidePageViewModel>)
                }
            };

            ret.Add(new ContextMenuItem
            {
                DisplayName = thHiddenCount > 0 ? $"托盘图标隐藏 ({thHiddenCount})" : "托盘图标隐藏",
                IconGlyph = "\xED1A",
                Children = trayHideChildren
            });
            ret.Add(new ContextMenuItem
            {
                DisplayName = "显示器亮度设置",
                IconGlyph = "\xE706",
                Command = new RelayCommand(OpenSettingsPage<SettingsBrightnessPageViewModel>)
            });
            ret.Add(new ContextMenuItem
            {
                DisplayName = "Windows 声音设置",
                IconGlyph = "\xE767",
                Children = new List<ContextMenuItem>
                {
                    new ContextMenuItem { DisplayName = EarTrumpet.Properties.Resources.LegacyVolumeMixerText, Command =  new RelayCommand(LegacyControlPanelHelper.StartLegacyAudioMixer) },
                    new ContextMenuItem { DisplayName = EarTrumpet.Properties.Resources.PlaybackDevicesText, Command = new RelayCommand(() => LegacyControlPanelHelper.Open("playback")) },
                    new ContextMenuItem { DisplayName = EarTrumpet.Properties.Resources.RecordingDevicesText, Command = new RelayCommand(() => LegacyControlPanelHelper.Open("recording")) },
                    new ContextMenuItem { DisplayName = EarTrumpet.Properties.Resources.SoundsControlPanelText, Command = new RelayCommand(() => LegacyControlPanelHelper.Open("sounds")) },
                    new ContextMenuItem { DisplayName = EarTrumpet.Properties.Resources.OpenSoundSettingsText, Command = new RelayCommand(() => SettingsPageHelper.Open("sound")) },
                    new ContextMenuItem {
                        DisplayName = Environment.OSVersion.IsAtLeast(OSVersions.Windows11) ?
                            EarTrumpet.Properties.Resources.OpenAppsVolume_Windows11_Text
                            : EarTrumpet.Properties.Resources.OpenAppsVolume_Windows10_Text, Command = new RelayCommand(() => SettingsPageHelper.Open("apps-volume")) },
                },
            });
            ret.Add(new ContextMenuSeparator());

            var addonItems = AddonManager.Host.TrayContextMenuItems?.OrderBy(x => x.NotificationAreaContextMenuItems.FirstOrDefault()?.DisplayName).SelectMany(ext => ext.NotificationAreaContextMenuItems);
            if (addonItems != null && addonItems.Any())
            {
                ret.AddRange(addonItems);
                ret.Add(new ContextMenuSeparator());
            }

            ret.AddRange(new List<ContextMenuItem>
            {
                new ContextMenuItem { DisplayName = EarTrumpet.Properties.Resources.SettingsWindowText, IconGlyph = "\xE713", Command = new RelayCommand(_settingsWindow.OpenOrBringToFront) },
                new ContextMenuItem { DisplayName = "退出 ToneLux", IconGlyph = "\xE7E8", Command = new RelayCommand(Shutdown) },
            });
            return ret;
        }

        private Window CreateSettingsExperience()
        {
            SettingsViewModel viewModel = null;
            var pages = new List<SettingsPageViewModel>
            {
                new SettingsGeneralPageViewModel(Settings, _playbackDeviceManager),
                new SettingsBrightnessPageViewModel(_brightnessManager, Settings),
                new SettingsOsdPageViewModel(
                    Settings,
                    previewAudioOsd: () => _deviceSwitchOsd?.ShowForDevice(_playbackDeviceManager?.Default, false),
                    previewBrightnessOsd: () =>
                    {
                        var monitor = _brightnessManager?.GetMonitorAtCursor() ?? _brightnessManager?.Monitors.FirstOrDefault();
                        if (monitor != null)
                        {
                            _deviceSwitchOsd?.ShowForBrightness(monitor.FriendlyName, monitor.CurrentBrightness, val => monitor.SetBrightness(val));
                        }
                        else
                        {
                            _deviceSwitchOsd?.ShowForBrightness("主显示器（预览）", 75, null);
                        }
                    }),
                new SettingsTaskbarPageViewModel(
                    _taskbarTransparencyManager,
                    Settings,
                    (title, desc, btn1, btn2, onConfirm) =>
                    {
                        viewModel?.ShowDialog(title, desc, btn1, btn2, onConfirm, null);
                    }),
                new SettingsContextMenuPageViewModel(
                    (title, desc, btn1, btn2, onConfirm) =>
                    {
                        viewModel?.ShowDialog(title, desc, btn1, btn2, onConfirm, null);
                    },
                    (title, desc, btn1, btn2, btn3, onBtn1, onBtn3) =>
                    {
                        viewModel?.ShowDialog(title, desc, btn1, btn2, btn3, onBtn1, null, onBtn3);
                    }),
                new SettingsMemoryPageViewModel(
                    _memoryCleanerService,
                    Settings,
                    (title, desc, btn1, btn2, onConfirm) =>
                    {
                        viewModel?.ShowDialog(title, desc, btn1, btn2, onConfirm, null);
                    }),
                new SettingsTrayHidePageViewModel(
                    _systemTrayManager,
                    Settings,
                    () => _secondaryTrayWindow?.ToggleOrShow())
            };

            if (AddonManager.Host.SettingsItems != null)
            {
                foreach (var addonItem in AddonManager.Host.SettingsItems)
                {
                    var category = CreateAddonSettingsPage(addonItem);
                    if (category?.Pages != null)
                    {
                        pages.AddRange(category.Pages);
                    }
                }
            }

            // 固定「关于与系统」在末尾
            pages.Add(new SettingsAboutSystemPageViewModel(() => _errorReporter.DisplayDiagnosticData(), Settings));

            viewModel = new SettingsViewModel("ToneLux 设置", pages);
            return new SettingsWindow { DataContext = viewModel };
        }

        private SettingsCategoryViewModel CreateAddonSettingsPage(IEarTrumpetAddonSettingsPage addonSettingsPage)
        {
            var addon = (EarTrumpetAddon)addonSettingsPage;
            var category = addonSettingsPage.GetSettingsCategory();

            if (!addon.IsInternal())
            {
                category.Pages.Add(new AddonAboutPageViewModel(addon));
            }
            return category;
        }

        private Window CreateMixerExperience() => new FullWindow { DataContext = new FullWindowViewModel(CollectionViewModel) };

        private void OnMemoryCleanCompleted(MemoryCleanResult result, MemoryCleanSource source)
        {
            if (result == null || !result.Success || !Settings.MemoryCleaner.ShowOsdAfterClean)
            {
                return;
            }

            Dispatcher.BeginInvoke((Action)(() =>
            {
                _deviceSwitchOsd?.ShowForMemoryClean(result);
            }));
        }

        private void CycleDefaultDevice(IAudioDeviceManager manager, bool isRecording)
        {
            if (manager == null || manager.Devices.Count == 0) return;

            var excluded = Settings.ExcludedSwitchDeviceIds;
            var candidates = manager.Devices
                .Where(d => !excluded.Contains(d.Id))
                .ToList();

            if (candidates.Count == 0)
            {
                candidates = manager.Devices.ToList();
            }

            int currentIndex = candidates.FindIndex(d => d.Id == manager.Default?.Id);
            int nextIndex = (currentIndex + 1) % candidates.Count;
            var nextDevice = candidates[nextIndex];

            manager.Default = nextDevice;
            _deviceSwitchOsd?.ShowForDevice(nextDevice, isRecording);
        }

        private void AdjustBrightnessByHotkey(int delta)
        {
            var monitors = _brightnessManager?.Monitors;
            if (monitors == null || monitors.Count == 0) return;

            if (Settings.BrightnessSyncEnabled && monitors.Count > 1)
            {
                var baseMonitor = _brightnessManager.GetMonitorAtCursor() ?? monitors[0];
                int target = Math.Max(0, Math.Min(100, baseMonitor.CurrentBrightness + delta));
                _brightnessManager.SetAllMonitorsBrightness(target);
                _deviceSwitchOsd?.ShowForBrightness("所有显示器", target, newVal => _brightnessManager.SetAllMonitorsBrightness(newVal));
            }
            else
            {
                var targetMonitor = _brightnessManager.GetMonitorAtCursor();
                if (targetMonitor == null) return;

                int target = Math.Max(0, Math.Min(100, targetMonitor.CurrentBrightness + delta));
                targetMonitor.SetBrightness(target);
                _deviceSwitchOsd?.ShowForBrightness(targetMonitor.FriendlyName, target, newVal => targetMonitor.SetBrightness(newVal));
            }
        }
    }
}
