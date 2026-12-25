using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows.Forms;

namespace EarTrumpet.Interop.Helpers
{
    public class HotkeyManager
    {
        private class Entry
        {
            public HotkeyData Hotkey;
            public int RefCount;
            public int Id;
            public bool IsRegistered;
        }

        public static HotkeyManager Current { get; } = new HotkeyManager();

        public event Action<HotkeyData> KeyPressed;

        private readonly Dictionary<HotkeyData, Entry> _data;
        private readonly Win32Window _window;
        private int _lastId;
        private int _pauseDepth;

        public HotkeyManager()
        {
            _data = new Dictionary<HotkeyData, Entry>();
            _window = new Win32Window();
            _window.Initialize(WndProc);
        }

        private void WndProc(Message msg)
        {
            if (msg.Msg == User32.WM_HOTKEY)
            {
                var hotkey = new HotkeyData(msg);
                Trace.WriteLine($"HotkeyManager: KeyPressed: {hotkey}");
                KeyPressed?.Invoke(hotkey);
            }
        }

        public bool Register(HotkeyData hotkey)
        {
            if (hotkey.IsEmpty)
            {
                return true;
            }

            Entry entry;
            if (_data.TryGetValue(hotkey, out entry))
            {
                entry.RefCount++;
                if (_pauseDepth == 0 && !entry.IsRegistered)
                {
                    entry.IsRegistered = User32.RegisterHotKey(_window.Handle, entry.Id, hotkey.GetInteropModifiers(), (uint)hotkey.Key);
                }
                Trace.WriteLine($"HotkeyManager: Register (existing): {hotkey} registered={entry.IsRegistered}");
                return _pauseDepth > 0 || entry.IsRegistered;
            }

            entry = new Entry { Id = ++_lastId, Hotkey = hotkey, RefCount = 1 };
            if (_pauseDepth == 0)
            {
                entry.IsRegistered = User32.RegisterHotKey(_window.Handle, entry.Id, hotkey.GetInteropModifiers(), (uint)hotkey.Key);
                if (!entry.IsRegistered)
                {
                    Trace.WriteLine($"HotkeyManager: Register FAILED: {hotkey}");
                    return false;
                }
            }
            else
            {
                entry.IsRegistered = false;
            }

            _data[hotkey] = entry;
            Trace.WriteLine($"HotkeyManager: Register: {hotkey}");
            return true;
        }

        public void Unregister(HotkeyData hotkey)
        {
            if (hotkey.IsEmpty) return;

            Entry entry;
            if (!_data.TryGetValue(hotkey, out entry))
            {
                return;
            }

            entry.RefCount--;

            Trace.WriteLine($"HotkeyManager: Unregister: {hotkey} {entry.RefCount}");
            if (entry.RefCount <= 0)
            {
                if (entry.IsRegistered)
                {
                    User32.UnregisterHotKey(_window.Handle, entry.Id);
                    entry.IsRegistered = false;
                }
                _data.Remove(hotkey);
            }
        }

        public bool IsRegistered(HotkeyData hotkey)
        {
            if (hotkey.IsEmpty) return true;

            Entry entry;
            return _data.TryGetValue(hotkey, out entry) && entry.IsRegistered;
        }

        public void Pause()
        {
            _pauseDepth++;
            if (_pauseDepth == 1)
            {
                Trace.WriteLine("HotkeyManager: Pause");
                foreach (var entry in _data.Values)
                {
                    if (entry.IsRegistered)
                    {
                        User32.UnregisterHotKey(_window.Handle, entry.Id);
                        entry.IsRegistered = false;
                    }
                }
            }
        }

        public void Resume()
        {
            if (_pauseDepth <= 0) return;

            _pauseDepth--;
            if (_pauseDepth == 0)
            {
                Trace.WriteLine("HotkeyManager: Resume");
                foreach (var entry in _data.Values)
                {
                    entry.IsRegistered = User32.RegisterHotKey(_window.Handle, entry.Id, entry.Hotkey.GetInteropModifiers(), (uint)entry.Hotkey.Key);
                }
            }
        }
    }
}
