using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace EarTrumpet.DataModel.TrayHide
{
    /// <summary>
    /// 可序列化为 XML 的进程名 -> 可执行文件完整路径映射项（兼容 XmlSerializer）。
    /// </summary>
    public sealed class TrayKnownExePath
    {
        public string ProcessName { get; set; }
        public string ExePath { get; set; }
    }

    /// <summary>
    /// 系统托盘图标深度隐藏配置（无隐私锁版本，兼容 ToneLux XmlSerializer 存储）。
    /// </summary>
    public sealed class TrayHideSettings
    {
        public bool Enabled { get; set; } = true;
        public List<string> ProcessNames { get; set; } = new List<string>();
        public bool EnableResidentMonitor { get; set; }
        public List<TrayKnownExePath> KnownExePaths { get; set; } = new List<TrayKnownExePath>();

        public static TrayHideSettings CreateDefault()
        {
            return new TrayHideSettings
            {
                Enabled = true,
                ProcessNames = new List<string>(),
                EnableResidentMonitor = false,
                KnownExePaths = new List<TrayKnownExePath>()
            };
        }

        public static string CleanProcessName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return string.Empty;
            }

            string s = raw.Trim().Trim('"');
            try
            {
                if (s.IndexOf('\\') >= 0 || s.IndexOf('/') >= 0)
                {
                    s = Path.GetFileNameWithoutExtension(s);
                }
                else if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    s = s.Substring(0, s.Length - 4);
                }
            }
            catch
            {
                if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    s = s.Substring(0, s.Length - 4);
                }
            }

            return s.Trim();
        }

        public TrayHideSettings Normalize()
        {
            if (ProcessNames == null)
            {
                ProcessNames = new List<string>();
            }
            else
            {
                ProcessNames = ProcessNames
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Select(CleanProcessName)
                    .Where(n => n.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            var cleanedPaths = new List<TrayKnownExePath>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (KnownExePaths != null)
            {
                foreach (var item in KnownExePaths)
                {
                    if (item == null) continue;
                    string proc = CleanProcessName(item.ProcessName);
                    string path = (item.ExePath ?? string.Empty).Trim();
                    if (proc.Length > 0 && path.Length > 0 && seen.Add(proc))
                    {
                        cleanedPaths.Add(new TrayKnownExePath
                        {
                            ProcessName = proc,
                            ExePath = path
                        });
                    }
                }
            }
            KnownExePaths = cleanedPaths;
            return this;
        }

        public TrayHideSettings Clone()
        {
            var copy = new TrayHideSettings
            {
                Enabled = Enabled,
                EnableResidentMonitor = EnableResidentMonitor,
                ProcessNames = ProcessNames != null ? new List<string>(ProcessNames) : new List<string>(),
                KnownExePaths = new List<TrayKnownExePath>()
            };

            if (KnownExePaths != null)
            {
                foreach (var item in KnownExePaths)
                {
                    if (item != null)
                    {
                        copy.KnownExePaths.Add(new TrayKnownExePath
                        {
                            ProcessName = item.ProcessName,
                            ExePath = item.ExePath
                        });
                    }
                }
            }

            return copy.Normalize();
        }

        public string GetKnownExePath(string processName)
        {
            string clean = CleanProcessName(processName);
            if (clean.Length == 0 || KnownExePaths == null)
            {
                return string.Empty;
            }

            foreach (var item in KnownExePaths)
            {
                if (item != null && string.Equals(item.ProcessName, clean, StringComparison.OrdinalIgnoreCase))
                {
                    return item.ExePath ?? string.Empty;
                }
            }
            return string.Empty;
        }

        public void SetKnownExePath(string processName, string exePath)
        {
            string clean = CleanProcessName(processName);
            string path = (exePath ?? string.Empty).Trim();
            if (clean.Length == 0 || path.Length == 0)
            {
                return;
            }

            if (KnownExePaths == null)
            {
                KnownExePaths = new List<TrayKnownExePath>();
            }

            foreach (var item in KnownExePaths)
            {
                if (item != null && string.Equals(item.ProcessName, clean, StringComparison.OrdinalIgnoreCase))
                {
                    item.ExePath = path;
                    return;
                }
            }

            KnownExePaths.Add(new TrayKnownExePath
            {
                ProcessName = clean,
                ExePath = path
            });
        }
    }

    public sealed class TrayIconInfo
    {
        public string ProcessName { get; set; }
        public string DisplayText { get; set; }
        public uint Pid { get; set; }
        public IntPtr OwnerHwnd { get; set; }
        public uint UId { get; set; }
        public int CommandId { get; set; }
        public IntPtr Toolbar { get; set; }
        public Guid GuidItem { get; set; }
        public uint? RealUId { get; set; }
        public bool InOverflow { get; set; }
        public bool IsHidden { get; set; }
        public int IconWidth { get; set; }
        public int IconHeight { get; set; }
        public byte[] IconBgra { get; set; }
        public uint CallbackMessage { get; set; }
        public uint IconVersion { get; set; }
        public string ExePath { get; set; } = string.Empty;
        internal IntPtr RawHIcon { get; set; }
    }

    public sealed class SecondaryTrayItem
    {
        public string ProcessName { get; }
        public string DisplayName { get; }
        public string Tooltip { get; }
        public string ExePath { get; }
        public uint Pid { get; }
        public IntPtr OwnerHwnd { get; }
        public uint UId { get; }
        public Guid GuidItem { get; }
        public IntPtr Toolbar { get; }
        public int CommandId { get; }
        public bool ViaToolbar { get; }
        public bool InOverflow { get; }
        public uint CallbackMessage { get; }
        public uint IconVersion { get; }
        public int IconWidth { get; }
        public int IconHeight { get; }
        public byte[] IconBgra { get; }
        public bool IsRunning { get; }
        public bool IsTemporarilyReleased { get; }
        public uint? RealUId { get; }

        public SecondaryTrayItem(
            string processName,
            string displayName,
            string tooltip,
            string exePath,
            uint pid,
            IntPtr ownerHwnd,
            uint uId,
            Guid guidItem,
            IntPtr toolbar,
            int commandId,
            bool viaToolbar,
            bool inOverflow,
            uint callbackMessage,
            uint iconVersion,
            int iconWidth,
            int iconHeight,
            byte[] iconBgra,
            bool isRunning,
            bool isTemporarilyReleased,
            uint? realUId = null)
        {
            ProcessName = processName ?? string.Empty;
            DisplayName = displayName ?? string.Empty;
            Tooltip = tooltip ?? string.Empty;
            ExePath = exePath ?? string.Empty;
            Pid = pid;
            OwnerHwnd = ownerHwnd;
            UId = uId;
            GuidItem = guidItem;
            Toolbar = toolbar;
            CommandId = commandId;
            ViaToolbar = viaToolbar;
            InOverflow = inOverflow;
            CallbackMessage = callbackMessage;
            IconVersion = iconVersion;
            IconWidth = iconWidth;
            IconHeight = iconHeight;
            IconBgra = iconBgra;
            IsRunning = isRunning;
            IsTemporarilyReleased = isTemporarilyReleased;
            RealUId = realUId;
        }

        public static BitmapSource CreateFrozenIconSource(int width, int height, byte[] bgra)
        {
            if (bgra == null || width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            {
                return null;
            }

            try
            {
                int stride = width * 4;
                var bmp = BitmapSource.Create(
                    width,
                    height,
                    96,
                    96,
                    PixelFormats.Pbgra32,
                    null,
                    bgra,
                    stride);
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                return null;
            }
        }
    }

    public sealed class TrayResidentMonitorSummary
    {
        public bool Enabled { get; set; }
        public int TotalExpected { get; set; }
        public int RunningCount { get; set; }
        public List<string> MissingDisplayNames { get; set; } = new List<string>();
    }

    public interface ITrayIconEnumerator
    {
        IEnumerable<TrayIconInfo> GetTrayIcons(bool withIcons = true, HashSet<string> processFilter = null);
    }
}
