using EarTrumpet.DataModel.Audio;
using EarTrumpet.DataModel.Memory;
using EarTrumpet.Extensions;
using EarTrumpet.UI.Helpers;
using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;

namespace EarTrumpet.UI.ViewModels
{
    public enum OsdMode
    {
        AudioDevice,
        Brightness,
        MemoryClean
    }

    public class DeviceSwitchOsdViewModel : BindableBase
    {
        private IAudioDevice _device;
        private bool _isRecording;
        private OsdMode _mode = OsdMode.AudioDevice;
        private string _brightnessDisplayName;
        private int _brightnessPercent;
        private Action<int> _onBrightnessAdjust;
        private string _memoryTitle;
        private int _memoryPercent;
        private bool _hasMemoryFreed;
        private string _memoryFreedBadgeText = string.Empty;
        private string _memoryUsageDetailText = string.Empty;
        private string _memoryPercentSummaryText = string.Empty;
        private string _memorySeverity = "Normal";

        public OsdMode Mode => _mode;
        public bool IsMemoryCleanMode => _mode == OsdMode.MemoryClean;
        public bool IsStandardSliderMode => _mode != OsdMode.MemoryClean;
        public bool IsSliderInteractive => _mode != OsdMode.MemoryClean;
        public bool HasMemoryFreed => _hasMemoryFreed;
        public string MemoryFreedBadgeText => _memoryFreedBadgeText;
        public string MemoryUsageDetailText => _memoryUsageDetailText;
        public string MemoryPercentSummaryText => _memoryPercentSummaryText;
        public string MemorySeverity => _memorySeverity;
        public string DisplayName
        {
            get
            {
                if (_mode == OsdMode.Brightness) return _brightnessDisplayName ?? "";
                if (_mode == OsdMode.MemoryClean) return _memoryTitle ?? "";
                return _device?.DisplayName ?? "";
            }
        }
        public bool IsMuted => _mode == OsdMode.AudioDevice && (_device?.IsMuted ?? false);
        public bool IsRecording => _mode == OsdMode.AudioDevice && _isRecording;

        public int Volume
        {
            get
            {
                if (_mode == OsdMode.Brightness)
                {
                    return _brightnessPercent;
                }
                if (_mode == OsdMode.MemoryClean)
                {
                    return _memoryPercent;
                }
                return _device != null ? _device.Volume.ToVolumeInt() : 0;
            }
            set
            {
                if (_mode == OsdMode.MemoryClean)
                {
                    return;
                }

                var clamped = Math.Max(0, Math.Min(100, value));
                if (_mode == OsdMode.Brightness)
                {
                    if (_brightnessPercent != clamped)
                    {
                        _brightnessPercent = clamped;
                        RaisePropertyChanged(nameof(Volume));
                        RaisePropertyChanged(nameof(ValueText));
                        _onBrightnessAdjust?.Invoke(clamped);
                    }
                    return;
                }

                if (_device != null)
                {
                    _device.Volume = clamped / 100f;
                    RaisePropertyChanged(nameof(Volume));
                    RaisePropertyChanged(nameof(ValueText));
                    RaisePropertyChanged(nameof(IconType));
                }
            }
        }

        public string ValueText => (_mode == OsdMode.Brightness || _mode == OsdMode.MemoryClean) ? $"{Volume}%" : Volume.ToString();

        public string IconType
        {
            get
            {
                if (_mode == OsdMode.Brightness)
                {
                    return "Brightness";
                }
                if (_mode == OsdMode.MemoryClean)
                {
                    return "Memory";
                }

                if (_isRecording)
                {
                    return IsMuted ? "MicMuted" : "Mic";
                }

                if (IsMuted || Volume == 0)
                {
                    return "SpeakerMuted";
                }

                var name = DisplayName ?? "";
                if (name.IndexOf("耳机", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Headphone", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Headset", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("WH-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("AirPods", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Earbud", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return "Headphone";
                }

                return "Speaker";
            }
        }

        public ICommand ToggleMute { get; }

        public DeviceSwitchOsdViewModel()
        {
            ToggleMute = new RelayCommand(() =>
            {
                if (_mode == OsdMode.AudioDevice && _device != null)
                {
                    _device.IsMuted = !_device.IsMuted;
                }
            });
        }

        public void SetDevice(IAudioDevice device, bool isRecording)
        {
            if (_device != null)
            {
                _device.PropertyChanged -= OnDevicePropertyChanged;
            }

            _mode = OsdMode.AudioDevice;
            _onBrightnessAdjust = null;
            _device = device;
            _isRecording = isRecording;

            if (_device != null)
            {
                _device.PropertyChanged += OnDevicePropertyChanged;
            }

            RaiseAllProperties();
        }

        public void SetBrightness(string displayName, int percent, Action<int> onAdjust)
        {
            if (_device != null)
            {
                _device.PropertyChanged -= OnDevicePropertyChanged;
                _device = null;
            }

            _mode = OsdMode.Brightness;
            _isRecording = false;
            _brightnessDisplayName = displayName;
            _brightnessPercent = Math.Max(0, Math.Min(100, percent));
            _onBrightnessAdjust = onAdjust;

            RaiseAllProperties();
        }

        public void SetMemoryCleanResult(MemoryCleanResult result, int warnPercent, int dangerPercent)
        {
            if (_device != null)
            {
                _device.PropertyChanged -= OnDevicePropertyChanged;
                _device = null;
            }

            ulong totalBytes = result != null ? result.TotalPhysicalBytes : 0;
            ulong afterUsedBytes = result != null ? result.AfterPhysicalUsedBytes : 0;
            ulong freedBytes = result != null ? result.FreedBytes : 0;
            int afterPercent = result != null ? result.AfterPhysicalPercent : 0;
            int beforePercent = result != null ? result.BeforePhysicalPercent : afterPercent;

            if (totalBytes == 0)
            {
                var snap = MemoryNative.GetMemorySnapshot();
                totalBytes = snap.Physical.TotalBytes;
                afterUsedBytes = snap.Physical.UsedBytes;
                afterPercent = snap.Physical.Percent;
                if (beforePercent == 0)
                {
                    beforePercent = afterPercent;
                }
            }

            _mode = OsdMode.MemoryClean;
            _isRecording = false;
            _onBrightnessAdjust = null;
            _memoryTitle = "内存清理完成";
            _memoryPercent = Math.Max(0, Math.Min(100, afterPercent));
            _hasMemoryFreed = freedBytes > 0;
            _memoryFreedBadgeText = _hasMemoryFreed
                ? "↓ 已释放 " + MemoryFormatHelper.FormatBytes(freedBytes)
                : "已处于较佳状态";
            _memoryUsageDetailText = totalBytes > 0
                ? string.Format("当前占用 {0} / {1}", MemoryFormatHelper.FormatBytes(afterUsedBytes), MemoryFormatHelper.FormatBytes(totalBytes))
                : string.Format("当前占用 {0}%", _memoryPercent);
            _memoryPercentSummaryText = beforePercent != _memoryPercent
                ? string.Format("{0}% → {1}%", beforePercent, _memoryPercent)
                : string.Format("{0}%", _memoryPercent);

            if (_memoryPercent >= dangerPercent)
            {
                _memorySeverity = "Danger";
            }
            else if (_memoryPercent >= warnPercent)
            {
                _memorySeverity = "Warning";
            }
            else
            {
                _memorySeverity = "Normal";
            }

            RaiseAllProperties();
        }

        public void IncrementVolume(int delta)
        {
            Volume += delta;
        }

        private void OnDevicePropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(IAudioDevice.Volume) ||
                e.PropertyName == nameof(IAudioDevice.IsMuted) ||
                e.PropertyName == nameof(IAudioDevice.DisplayName))
            {
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher != null && !dispatcher.CheckAccess())
                {
                    dispatcher.BeginInvoke((Action)RaiseAllProperties);
                }
                else
                {
                    RaiseAllProperties();
                }
            }
        }

        private void RaiseAllProperties()
        {
            RaisePropertyChanged(nameof(Mode));
            RaisePropertyChanged(nameof(IsMemoryCleanMode));
            RaisePropertyChanged(nameof(IsStandardSliderMode));
            RaisePropertyChanged(nameof(IsSliderInteractive));
            RaisePropertyChanged(nameof(DisplayName));
            RaisePropertyChanged(nameof(IsMuted));
            RaisePropertyChanged(nameof(IsRecording));
            RaisePropertyChanged(nameof(Volume));
            RaisePropertyChanged(nameof(ValueText));
            RaisePropertyChanged(nameof(IconType));
            RaisePropertyChanged(nameof(HasMemoryFreed));
            RaisePropertyChanged(nameof(MemoryFreedBadgeText));
            RaisePropertyChanged(nameof(MemoryUsageDetailText));
            RaisePropertyChanged(nameof(MemoryPercentSummaryText));
            RaisePropertyChanged(nameof(MemorySeverity));
        }
    }
}
