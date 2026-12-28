using EarTrumpet.Interop.Helpers;
using EarTrumpet.UI.Helpers;
using System;
using System.Windows;
using System.Windows.Input;

namespace EarTrumpet.UI.ViewModels
{
    public class HotkeyViewModel : BindableBase
    {
        private string _hotkeyText;
        private string _registrationError;
        private bool _isPaused;
        private bool _isRecording;

        public bool IsRecording
        {
            get => _isRecording;
            private set
            {
                if (_isRecording != value)
                {
                    _isRecording = value;
                    RaisePropertyChanged(nameof(IsRecording));
                    RaisePropertyChanged(nameof(PlaceholderText));
                }
            }
        }

        public string PlaceholderText => _isRecording ? "请按下组合键..." : "点击设置";

        public string HotkeyText
        {
            get => _hotkeyText;
            set
            {
                if (_hotkeyText != value)
                {
                    _hotkeyText = value;
                    RaisePropertyChanged(nameof(HotkeyText));

                    if (string.IsNullOrWhiteSpace(_hotkeyText))
                    {
                        _hotkey.Modifiers = System.Windows.Forms.Keys.None;
                        _hotkey.Key = System.Windows.Forms.Keys.None;
                        RaisePropertyChanged(nameof(HasHotkey));
                    }
                }
            }
        }

        public bool HasHotkey => !_hotkey.IsEmpty;

        public string RegistrationError
        {
            get => _registrationError;
            private set
            {
                if (_registrationError != value)
                {
                    _registrationError = value;
                    RaisePropertyChanged(nameof(RegistrationError));
                    RaisePropertyChanged(nameof(HasRegistrationError));
                }
            }
        }

        public bool HasRegistrationError => !string.IsNullOrEmpty(_registrationError);

        public ICommand ClearCommand { get; }

        private readonly Action<HotkeyData> _save;
        private HotkeyData _hotkey;
        private HotkeyData _savedHotkey;

        public HotkeyViewModel(HotkeyData hotkey, Action<HotkeyData> save)
        {
            _hotkey = hotkey;
            _savedHotkey = new HotkeyData { Key = hotkey.Key, Modifiers = hotkey.Modifiers };
            _save = save;
            ClearCommand = new RelayCommand(ClearHotkey);

            SetHotkeyText();
            if (!_hotkey.IsEmpty && !HotkeyManager.Current.IsRegistered(_hotkey))
            {
                RegistrationError = "该快捷键可能已被其他程序占用，请更换组合键";
            }
        }

        public void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            // If Alt is down, a system key is being prepared
            var key = (e.Key == Key.System) ? e.SystemKey : e.Key;

            // Impossible hotkeys (even with modifiers):
            // Tab, Backspace, Escape
            if (key == Key.Tab)
            {
                return;
            }

            e.Handled = true;

            if (key == Key.Escape || key == Key.Back)
            {
                // Clear selection
                _hotkey.Key = System.Windows.Forms.Keys.None;
                _hotkey.Modifiers = System.Windows.Forms.Keys.None;
            }
            else
            {
                _hotkey.Modifiers = System.Windows.Forms.Keys.None;
                _hotkey.Key = System.Windows.Forms.Keys.None;

                if (Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl))
                {
                    _hotkey.Modifiers = System.Windows.Forms.Keys.Control;
                }

                if (Keyboard.IsKeyDown(Key.LeftShift) || Keyboard.IsKeyDown(Key.RightShift))
                {
                    _hotkey.Modifiers |= System.Windows.Forms.Keys.Shift;
                }

                if (Keyboard.IsKeyDown(Key.LeftAlt) || Keyboard.IsKeyDown(Key.RightAlt))
                {
                    _hotkey.Modifiers |= System.Windows.Forms.Keys.Alt;
                }

                if (Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin))
                {
                    _hotkey.Modifiers |= System.Windows.Forms.Keys.LWin;
                }

                if (key == Key.LeftShift || key == Key.RightShift ||
                    key == Key.LeftAlt || key == Key.RightAlt ||
                    key == Key.LeftCtrl || key == Key.RightCtrl ||
                    key == Key.CapsLock || key == Key.LWin || key == Key.RWin)
                {
                    // Ignore all types of modifiers
                }
                else
                {
                    _hotkey.Key = (System.Windows.Forms.Keys)KeyInterop.VirtualKeyFromKey(key);
                }
            }
            SetHotkeyText();
        }

        public void OnLostFocus(object sender, RoutedEventArgs e)
        {
            IsRecording = false;
            CommitPendingChanges();
        }

        public void OnGotFocus(object sender, RoutedEventArgs e)
        {
            IsRecording = true;
            if (!_isPaused)
            {
                _isPaused = true;
                HotkeyManager.Current.Pause();
            }
        }

        public void CommitPendingChanges()
        {
            // Disallow e.g. Alt+None modifier-only hotkeys.
            if (_hotkey.Key == System.Windows.Forms.Keys.None &&
                _hotkey.Modifiers != System.Windows.Forms.Keys.None)
            {
                _hotkey.Modifiers = System.Windows.Forms.Keys.None;
                SetHotkeyText();
            }

            if (_isPaused)
            {
                _isPaused = false;
                HotkeyManager.Current.Resume();
            }

            if (_hotkey != _savedHotkey)
            {
                _save(_hotkey);
                _savedHotkey = new HotkeyData { Key = _hotkey.Key, Modifiers = _hotkey.Modifiers };
            }

            if (!_hotkey.IsEmpty && !HotkeyManager.Current.IsRegistered(_hotkey))
            {
                RegistrationError = "该快捷键已被系统或其他程序占用，请更换组合键";
            }
            else
            {
                RegistrationError = null;
            }
        }

        private void ClearHotkey()
        {
            _hotkey.Key = System.Windows.Forms.Keys.None;
            _hotkey.Modifiers = System.Windows.Forms.Keys.None;
            SetHotkeyText();
            CommitPendingChanges();
        }

        private void SetHotkeyText()
        {
            if (_hotkey.IsEmpty)
            {
                HotkeyText = string.Empty;
            }
            else
            {
                string raw = _hotkey.ToString().Replace(System.Windows.Forms.Keys.None.ToString(), "");
                HotkeyText = raw.Replace("+", " + ").Replace("  ", " ").Trim();
            }
            RaisePropertyChanged(nameof(HasHotkey));
        }
    }
}
