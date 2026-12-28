using EarTrumpet.DataModel;
using EarTrumpet.Extensions;
using EarTrumpet.Interop.Helpers;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Windows.UI.ViewManagement;

namespace EarTrumpet.UI.Themes
{
    internal interface IThemeBindingListener
    {
        bool OnThemeChanged();
    }

    public class Manager : BindableBase, INotifyPropertyChanged
    {
        public static Manager Current { get; private set; }

        public event Action ThemeChanged;

        public List<Ref> References { get; }

        private bool? lastAnimationsEnabledValue = null;
        public bool AnimationsEnabled {
            get
            {
                if (!lastAnimationsEnabledValue.HasValue)
                {
                    if (Environment.OSVersion.IsAtLeast(OSVersions.Windows11))
                    {
                        lastAnimationsEnabledValue = new UISettings().AnimationsEnabled;
                    }
                    else
                    {
                        // Windows 10 taskbar flyouts are incorrectly tied to [SPI_GETANIMATION]
                        // ANIMATIONINFO.iMinAnimate
                        lastAnimationsEnabledValue = SystemParameters.MinimizeAnimation;
                    }
                }
                return lastAnimationsEnabledValue.Value;
            }
        }
        public bool IsLightTheme => SystemSettings.IsLightTheme;
        public bool IsSystemLightTheme => SystemSettings.IsSystemLightTheme;
        public bool IsHighContrast => SystemParameters.HighContrast;
        public bool UseAccentColorOnWindowBorders => SystemSettings.UseAccentColorOnWindowBorders;
        public bool UseDynamicScrollbars => SystemSettings.UseDynamicScrollbars;

        private readonly List<WeakReference<IThemeBindingListener>> _weakListeners = new List<WeakReference<IThemeBindingListener>>();
        private int _nextCompactThreshold = 512;
        private DispatcherTimer _themeChangeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        private Win32Window _messageWindow;

        internal void RegisterWeakListener(IThemeBindingListener listener)
        {
            if (listener == null)
            {
                return;
            }

            if (_weakListeners.Count >= _nextCompactThreshold)
            {
                int writeIndex = 0;
                for (int i = 0; i < _weakListeners.Count; i++)
                {
                    IThemeBindingListener target;
                    if (_weakListeners[i].TryGetTarget(out target))
                    {
                        _weakListeners[writeIndex++] = _weakListeners[i];
                    }
                }
                if (writeIndex < _weakListeners.Count)
                {
                    _weakListeners.RemoveRange(writeIndex, _weakListeners.Count - writeIndex);
                }
                _nextCompactThreshold = Math.Max(512, _weakListeners.Count * 2);
            }

            _weakListeners.Add(new WeakReference<IThemeBindingListener>(listener));
        }

        public Manager()
        {
            Current = this;
            References = new List<Ref>();
            _themeChangeTimer.Tick += ThemeChangeTimer_Tick;

            _messageWindow = new Win32Window();
            _messageWindow.Initialize((m) => WndProc(m.Msg, m.WParam, m.LParam));
        }

        ~Manager()
        {
            _themeChangeTimer.Tick -= ThemeChangeTimer_Tick;
        }

        public void Load()
        {
            // This method needs to be called from App to get us loaded otherwise XAML will lazy-load us.
        }

        public Color ResolveRef(DependencyObject target, string key)
        {
            return BrushValueParser.Parse(target, key).Color;
        }

        private void WndProc(int msg, IntPtr wParam, IntPtr lParam)
        {
            const int WM_DWMCOLORIZATIONCOLORCHANGED = 0x320;
            const int WM_DWMCOMPOSITIONCHANGED = 0x31E;
            const int WM_THEMECHANGED = 0x031A;
            const int WM_SETTINGCHANGE = 0x001A;

            switch (msg)
            {
                case WM_DWMCOLORIZATIONCOLORCHANGED:
                case WM_DWMCOMPOSITIONCHANGED:
                case WM_THEMECHANGED:
                    OnThemeColorsChanged();
                    break;
                case WM_SETTINGCHANGE:
                    var settingChanged = Marshal.PtrToStringUni(lParam);
                    if (settingChanged == "ImmersiveColorSet" || // Accent color
                        settingChanged == "WindowsThemeElement") // High contrast
                    {
                        OnThemeColorsChanged();
                    }
                    else if (settingChanged == "WindowMetrics")
                    {
                        lastAnimationsEnabledValue = null;
                        RaisePropertyChanged(nameof(AnimationsEnabled));
                    }
                    break;
            }
        }

        private void OnThemeColorsChanged()
        {
            BrushValueParser.ClearCache();
            if (_themeChangeTimer.IsEnabled)
            {
                _themeChangeTimer.Stop();
            }
            _themeChangeTimer.Start();
        }

        private void ThemeChangeTimer_Tick(object sender, EventArgs e)
        {
            _themeChangeTimer.IsEnabled = false;
            BrushValueParser.ClearCache();

            var aliveListeners = new List<IThemeBindingListener>(_weakListeners.Count);
            int writeIndex = 0;
            for (int i = 0; i < _weakListeners.Count; i++)
            {
                IThemeBindingListener target;
                if (_weakListeners[i].TryGetTarget(out target))
                {
                    _weakListeners[writeIndex++] = _weakListeners[i];
                    aliveListeners.Add(target);
                }
            }
            if (writeIndex < _weakListeners.Count)
            {
                _weakListeners.RemoveRange(writeIndex, _weakListeners.Count - writeIndex);
            }

            var removed = new HashSet<IThemeBindingListener>();
            for (int i = 0; i < aliveListeners.Count; i++)
            {
                if (!aliveListeners[i].OnThemeChanged())
                {
                    removed.Add(aliveListeners[i]);
                }
            }
            if (removed.Count > 0)
            {
                int w = 0;
                for (int i = 0; i < _weakListeners.Count; i++)
                {
                    IThemeBindingListener target;
                    if (_weakListeners[i].TryGetTarget(out target) && !removed.Contains(target))
                    {
                        _weakListeners[w++] = _weakListeners[i];
                    }
                }
                if (w < _weakListeners.Count)
                {
                    _weakListeners.RemoveRange(w, _weakListeners.Count - w);
                }
            }
            _nextCompactThreshold = Math.Max(512, _weakListeners.Count * 2);

            ThemeChanged?.Invoke();
            RaisePropertyChanged(nameof(IsLightTheme));
            RaisePropertyChanged(nameof(IsSystemLightTheme));
            RaisePropertyChanged(nameof(IsHighContrast));
            RaisePropertyChanged(nameof(UseAccentColorOnWindowBorders));
        }
    }
}