using EarTrumpet.UI.Helpers;
using System;
using System.Collections.Generic;
using System.Windows.Input;

namespace EarTrumpet.UI.ViewModels
{
    public class OsdOption<T>
    {
        public T Value { get; set; }
        public string Label { get; set; }
    }

    public class SettingsOsdPageViewModel : SettingsPageViewModel
    {
        private readonly AppSettings _settings;

        public List<OsdOption<OsdPosition>> OsdPositionOptions { get; }
        public List<OsdOption<OsdScreenMode>> OsdScreenModeOptions { get; }
        public List<OsdOption<int>> OsdDurationOptions { get; }

        public OsdPosition SelectedOsdPosition
        {
            get => _settings.DeviceSwitchOsdPosition;
            set
            {
                if (_settings.DeviceSwitchOsdPosition != value)
                {
                    _settings.DeviceSwitchOsdPosition = value;
                    RaisePropertyChanged(nameof(SelectedOsdPosition));
                }
            }
        }

        public OsdScreenMode SelectedOsdScreenMode
        {
            get => _settings.DeviceSwitchOsdScreenMode;
            set
            {
                if (_settings.DeviceSwitchOsdScreenMode != value)
                {
                    _settings.DeviceSwitchOsdScreenMode = value;
                    RaisePropertyChanged(nameof(SelectedOsdScreenMode));
                }
            }
        }

        public int SelectedOsdDurationMs
        {
            get => _settings.DeviceSwitchOsdDurationMs;
            set
            {
                if (_settings.DeviceSwitchOsdDurationMs != value)
                {
                    _settings.DeviceSwitchOsdDurationMs = value;
                    RaisePropertyChanged(nameof(SelectedOsdDurationMs));
                }
            }
        }

        public bool ShowOsdOnVolumeAdjust
        {
            get => _settings.ShowOsdOnVolumeAdjust;
            set
            {
                if (_settings.ShowOsdOnVolumeAdjust != value)
                {
                    _settings.ShowOsdOnVolumeAdjust = value;
                    RaisePropertyChanged(nameof(ShowOsdOnVolumeAdjust));
                }
            }
        }

        public ICommand PreviewAudioOsdCommand { get; }
        public ICommand PreviewBrightnessOsdCommand { get; }

        public SettingsOsdPageViewModel(
            AppSettings settings,
            Action previewAudioOsd = null,
            Action previewBrightnessOsd = null) : base(null)
        {
            _settings = settings;
            Title = "悬浮提示 (OSD)";
            Glyph = "\xE7F4";

            OsdPositionOptions = new List<OsdOption<OsdPosition>>
            {
                new OsdOption<OsdPosition> { Value = OsdPosition.TopLeft, Label = "左上角" },
                new OsdOption<OsdPosition> { Value = OsdPosition.TopCenter, Label = "顶部居中" },
                new OsdOption<OsdPosition> { Value = OsdPosition.TopRight, Label = "右上角" },
                new OsdOption<OsdPosition> { Value = OsdPosition.BottomLeft, Label = "左下角" },
                new OsdOption<OsdPosition> { Value = OsdPosition.BottomCenter, Label = "底部居中" },
                new OsdOption<OsdPosition> { Value = OsdPosition.BottomRight, Label = "右下角" },
            };

            OsdScreenModeOptions = new List<OsdOption<OsdScreenMode>>
            {
                new OsdOption<OsdScreenMode> { Value = OsdScreenMode.PrimaryScreen, Label = "主屏幕" },
                new OsdOption<OsdScreenMode> { Value = OsdScreenMode.CursorScreen, Label = "鼠标所在屏幕" },
            };

            OsdDurationOptions = new List<OsdOption<int>>
            {
                new OsdOption<int> { Value = 1200, Label = "1.2 秒" },
                new OsdOption<int> { Value = 1800, Label = "1.8 秒" },
                new OsdOption<int> { Value = 2500, Label = "2.5 秒（默认）" },
                new OsdOption<int> { Value = 4000, Label = "4.0 秒" },
                new OsdOption<int> { Value = 6000, Label = "6.0 秒" },
            };
            int currentDuration = _settings.DeviceSwitchOsdDurationMs;
            if (!OsdDurationOptions.Exists(opt => opt.Value == currentDuration))
            {
                OsdDurationOptions.Add(new OsdOption<int>
                {
                    Value = currentDuration,
                    Label = $"{currentDuration / 1000.0:0.0} 秒（自定义）"
                });
            }

            PreviewAudioOsdCommand = new RelayCommand(() => previewAudioOsd?.Invoke());
            PreviewBrightnessOsdCommand = new RelayCommand(() => previewBrightnessOsd?.Invoke());
        }
    }
}
