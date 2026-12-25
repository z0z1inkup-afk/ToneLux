using EarTrumpet.DataModel;
using EarTrumpet.Interop;
using EarTrumpet.Interop.Helpers;
using EarTrumpet.UI.ViewModels;
using System;
using System.Diagnostics;
using System.Drawing;

namespace EarTrumpet.UI.Helpers
{
    public class TaskbarIconSource : IShellNotifyIconSource
    {
        enum IconKind
        {
            Muted,
            SpeakerZeroBars,
            SpeakerOneBar,
            SpeakerTwoBars,
            SpeakerThreeBars,
            NoDevice,
        }

        public event Action<IShellNotifyIconSource> Changed;

        public Icon Current { get; private set; }

        private readonly DeviceCollectionViewModel _collection;
        private bool _isMouseOver;
        private string _hash;
        private IconKind _kind;

        public TaskbarIconSource(DeviceCollectionViewModel collection, AppSettings settings)
        {
            _collection = collection;
            collection.TrayPropertyChanged += OnTrayPropertyChanged;

            OnTrayPropertyChanged();
        }

        public void OnMouseOverChanged(bool isMouseOver)
        {
            _isMouseOver = isMouseOver;
            CheckForUpdate();
        }

        public void CheckForUpdate()
        {
            var nextHash = GetHash();
            if (nextHash != _hash)
            {
                Trace.WriteLine($"TaskbarIconSource Changed: {nextHash}");
                _hash = nextHash;
                using (var old = Current)
                {
                    Current = SelectAndLoadIcon(_kind);
                    Changed?.Invoke(this);
                }
            }
        }

        private void OnTrayPropertyChanged()
        {
            _kind = IconKindFromDeviceCollection(_collection);
            CheckForUpdate();
        }

        private Icon SelectAndLoadIcon(IconKind kind)
        {
            int size = User32.GetSystemMetricsForDpi(User32.SystemMetrics.SM_CXSMICON, WindowsTaskbar.Dpi);
            System.Windows.Media.Color strokeColor;
            if (System.Windows.SystemParameters.HighContrast)
            {
                strokeColor = _isMouseOver
                    ? System.Windows.SystemColors.HighlightTextColor
                    : System.Windows.SystemColors.WindowTextColor;
            }
            else if (SystemSettings.IsSystemLightTheme)
            {
                strokeColor = System.Windows.Media.Color.FromRgb(0x1A, 0x1A, 0x1A);
            }
            else
            {
                strokeColor = System.Windows.Media.Colors.White;
            }

            bool isMuted = kind == IconKind.Muted || kind == IconKind.NoDevice;
            int waveBars;
            switch (kind)
            {
                case IconKind.SpeakerZeroBars:
                    waveBars = 0;
                    break;
                case IconKind.SpeakerOneBar:
                    waveBars = 1;
                    break;
                case IconKind.SpeakerTwoBars:
                case IconKind.SpeakerThreeBars:
                    waveBars = 2;
                    break;
                default:
                    waveBars = 2;
                    break;
            }

            return IconHelper.CreateToneLuxTrayIcon(size, strokeColor, waveBars, isMuted);
        }

        private string GetHash() =>
            $"kind={_kind} " +
            $"{(System.Windows.SystemParameters.HighContrast ? $"hc=true mouse={_isMouseOver} " : "")}" +
            $"dpi={WindowsTaskbar.Dpi} " +
            $"isSysLight={SystemSettings.IsSystemLightTheme}";

        private static IconKind IconKindFromDeviceCollection(DeviceCollectionViewModel collectionViewModel)
        {
            if (collectionViewModel.Default == null)
            {
                return IconKind.NoDevice;
            }
            else if (collectionViewModel.Default.IsMuted || collectionViewModel.Default.Volume == 0)
            {
                return IconKind.Muted;
            }
            else if (collectionViewModel.Default.Volume < 33)
            {
                return IconKind.SpeakerOneBar;
            }
            else if (collectionViewModel.Default.Volume < 66)
            {
                return IconKind.SpeakerTwoBars;
            }
            else
            {
                return IconKind.SpeakerThreeBars;
            }
        }
    }
}
