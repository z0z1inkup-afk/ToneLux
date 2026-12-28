using System;
using System.Collections.Generic;
using System.Globalization;

namespace EarTrumpet.DataModel.Memory
{
    [Flags]
    public enum MemoryCleanAreas
    {
        None = 0,
        WorkingSet = 0x01,
        SystemFileCache = 0x02,
        StandbyListLowPriority = 0x04,
        StandbyList = 0x08,
        ModifiedPageList = 0x10,
        CombineMemoryLists = 0x20,
        RegistryCache = 0x40,
        ModifiedFileCache = 0x80
    }

    public static class MemoryCleanAreaMasks
    {
        public const MemoryCleanAreas DefaultSafe =
            MemoryCleanAreas.WorkingSet |
            MemoryCleanAreas.SystemFileCache |
            MemoryCleanAreas.StandbyListLowPriority |
            MemoryCleanAreas.RegistryCache |
            MemoryCleanAreas.CombineMemoryLists |
            MemoryCleanAreas.ModifiedFileCache;

        public const MemoryCleanAreas FreezeRisk =
            MemoryCleanAreas.StandbyList |
            MemoryCleanAreas.ModifiedPageList;

        public const MemoryCleanAreas All = DefaultSafe | FreezeRisk;
    }

    public enum MemoryCleanSource
    {
        Manual,
        AutoThreshold,
        AutoInterval,
        Hotkey,
        TrayMenu
    }

    public enum MemoryWidgetDisplayMode
    {
        Desktop = 0,
        Taskbar = 1
    }

    public enum MemoryWidgetStyle
    {
        Compact = 0,
        Standard = 1,
        Detailed = 2
    }

    public enum MemoryWidgetTheme
    {
        Auto = 0,
        Dark = 1,
        Light = 2,
        Transparent = 3
    }

    public enum MemoryTaskbarAnchor
    {
        TrayLeft = 0,
        TaskbarLeft = 1
    }

    public sealed class MemoryWidgetSettings
    {
        public bool IsEnabled { get; set; }
        public MemoryWidgetDisplayMode DisplayMode { get; set; } = MemoryWidgetDisplayMode.Desktop;
        public MemoryWidgetStyle Style { get; set; } = MemoryWidgetStyle.Standard;
        public MemoryWidgetTheme Theme { get; set; } = MemoryWidgetTheme.Auto;
        public int BackgroundOpacity { get; set; } = 85;
        public bool TopmostInDesktop { get; set; } = true;
        public bool LockPosition { get; set; }
        public bool HasCustomDesktopPosition { get; set; }
        public double DesktopLeft { get; set; }
        public double DesktopTop { get; set; }
        public MemoryTaskbarAnchor TaskbarAnchor { get; set; } = MemoryTaskbarAnchor.TrayLeft;
        public int TaskbarOffsetX { get; set; }

        public static MemoryWidgetSettings CreateDefault()
        {
            return new MemoryWidgetSettings();
        }

        public MemoryWidgetSettings Normalize()
        {
            if (!Enum.IsDefined(typeof(MemoryWidgetDisplayMode), DisplayMode))
            {
                DisplayMode = MemoryWidgetDisplayMode.Desktop;
            }
            if (!Enum.IsDefined(typeof(MemoryWidgetStyle), Style))
            {
                Style = MemoryWidgetStyle.Standard;
            }
            if (!Enum.IsDefined(typeof(MemoryWidgetTheme), Theme))
            {
                Theme = MemoryWidgetTheme.Auto;
            }
            if (!Enum.IsDefined(typeof(MemoryTaskbarAnchor), TaskbarAnchor))
            {
                TaskbarAnchor = MemoryTaskbarAnchor.TrayLeft;
            }
            if (BackgroundOpacity < 0) BackgroundOpacity = 0;
            if (BackgroundOpacity > 100) BackgroundOpacity = 100;
            if (TaskbarOffsetX < -400) TaskbarOffsetX = -400;
            if (TaskbarOffsetX > 400) TaskbarOffsetX = 400;
            return this;
        }

        public MemoryWidgetSettings Clone()
        {
            return new MemoryWidgetSettings
            {
                IsEnabled = IsEnabled,
                DisplayMode = DisplayMode,
                Style = Style,
                Theme = Theme,
                BackgroundOpacity = BackgroundOpacity,
                TopmostInDesktop = TopmostInDesktop,
                LockPosition = LockPosition,
                HasCustomDesktopPosition = HasCustomDesktopPosition,
                DesktopLeft = DesktopLeft,
                DesktopTop = DesktopTop,
                TaskbarAnchor = TaskbarAnchor,
                TaskbarOffsetX = TaskbarOffsetX
            }.Normalize();
        }
    }

    public sealed class MemoryRegionStats
    {
        public ulong TotalBytes { get; set; }
        public ulong UsedBytes { get; set; }
        public ulong FreeBytes { get; set; }
        public int Percent { get; set; }
        public double PercentExact { get; set; }
    }

    public sealed class MemorySnapshot
    {
        public MemoryRegionStats Physical { get; set; } = new MemoryRegionStats();
        public MemoryRegionStats PageFile { get; set; } = new MemoryRegionStats();
        public MemoryRegionStats SystemCache { get; set; } = new MemoryRegionStats();
        public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class MemoryCleanerSettings
    {
        public int CleanMask { get; set; } = (int)MemoryCleanAreaMasks.DefaultSafe;
        public bool AutoCleanOnThreshold { get; set; }
        public int ThresholdPercent { get; set; } = 90;
        public bool AutoCleanOnInterval { get; set; }
        public int IntervalMinutes { get; set; } = 30;
        public bool AllowFreezeAreasInAutoClean { get; set; }
        public bool ConfirmBeforeManualClean { get; set; }
        public bool ShowOsdAfterClean { get; set; } = true;
        public int WarningLevelPercent { get; set; } = 70;
        public int DangerLevelPercent { get; set; } = 90;
        public long LastCleanUnixTime { get; set; }
        public ulong LastFreedBytes { get; set; }
        public ulong TotalFreedBytes { get; set; }
        public int TotalCleanCount { get; set; }

        public static MemoryCleanerSettings CreateDefault()
        {
            return new MemoryCleanerSettings();
        }

        public MemoryCleanerSettings Normalize()
        {
            CleanMask &= (int)MemoryCleanAreaMasks.All;
            ThresholdPercent = Clamp(ThresholdPercent, 50, 99);
            IntervalMinutes = Clamp(IntervalMinutes, 1, 1440);
            WarningLevelPercent = Clamp(WarningLevelPercent, 30, 95);
            int minDanger = Math.Max(WarningLevelPercent, 50);
            DangerLevelPercent = Clamp(DangerLevelPercent, minDanger, 99);
            if (TotalCleanCount < 0)
            {
                TotalCleanCount = 0;
            }
            if (LastCleanUnixTime < 0)
            {
                LastCleanUnixTime = 0;
            }
            return this;
        }

        public MemoryCleanerSettings Clone()
        {
            return new MemoryCleanerSettings
            {
                CleanMask = CleanMask,
                AutoCleanOnThreshold = AutoCleanOnThreshold,
                ThresholdPercent = ThresholdPercent,
                AutoCleanOnInterval = AutoCleanOnInterval,
                IntervalMinutes = IntervalMinutes,
                AllowFreezeAreasInAutoClean = AllowFreezeAreasInAutoClean,
                ConfirmBeforeManualClean = ConfirmBeforeManualClean,
                ShowOsdAfterClean = ShowOsdAfterClean,
                WarningLevelPercent = WarningLevelPercent,
                DangerLevelPercent = DangerLevelPercent,
                LastCleanUnixTime = LastCleanUnixTime,
                LastFreedBytes = LastFreedBytes,
                TotalFreedBytes = TotalFreedBytes,
                TotalCleanCount = TotalCleanCount
            }.Normalize();
        }

        private static int Clamp(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }

    public sealed class MemoryCleanResult
    {
        public bool Success { get; set; }
        public bool CancelledByUser { get; set; }
        public bool UsedSilentTask { get; set; }
        public bool UsedUacPrompt { get; set; }
        public ulong BeforePhysicalUsedBytes { get; set; }
        public ulong AfterPhysicalUsedBytes { get; set; }
        public ulong TotalPhysicalBytes { get; set; }
        public int BeforePhysicalPercent { get; set; }
        public ulong FreedBytes { get; set; }
        public int AfterPhysicalPercent { get; set; }
        public int ExecutedMask { get; set; }
        public string ExecutedAreasSummary { get; set; }
        public string ErrorMessage { get; set; }
        public List<string> Warnings { get; set; } = new List<string>();
        public DateTime CompletedAtUtc { get; set; } = DateTime.UtcNow;
    }

    public static class MemoryFormatHelper
    {
        private const double OneKB = 1024.0;
        private const double OneMB = OneKB * 1024.0;
        private const double OneGB = OneMB * 1024.0;
        private const double OneTB = OneGB * 1024.0;

        public static string FormatBytes(ulong bytes)
        {
            double value = bytes;
            if (value >= OneTB)
            {
                return (value / OneTB).ToString("0.00", CultureInfo.InvariantCulture) + " TB";
            }
            if (value >= OneGB)
            {
                double gb = value / OneGB;
                return gb.ToString(gb >= 100.0 ? "0.0" : "0.00", CultureInfo.InvariantCulture) + " GB";
            }
            if (value >= OneMB)
            {
                double mb = value / OneMB;
                return mb.ToString(mb >= 100.0 ? "0" : "0.0", CultureInfo.InvariantCulture) + " MB";
            }
            if (value >= OneKB)
            {
                return (value / OneKB).ToString("0", CultureInfo.InvariantCulture) + " KB";
            }
            return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        }

        public static string DescribeAreas(MemoryCleanAreas areas, string separator = "、")
        {
            var list = new List<string>();
            if ((areas & MemoryCleanAreas.WorkingSet) != 0) list.Add("工作集");
            if ((areas & MemoryCleanAreas.SystemFileCache) != 0) list.Add("系统文件缓存");
            if ((areas & MemoryCleanAreas.ModifiedFileCache) != 0) list.Add("已修改文件缓存");
            if ((areas & MemoryCleanAreas.StandbyListLowPriority) != 0) list.Add("备用列表（无优先级）");
            if ((areas & MemoryCleanAreas.StandbyList) != 0) list.Add("备用列表");
            if ((areas & MemoryCleanAreas.ModifiedPageList) != 0) list.Add("已修改页面列表");
            if ((areas & MemoryCleanAreas.RegistryCache) != 0) list.Add("注册表缓存");
            if ((areas & MemoryCleanAreas.CombineMemoryLists) != 0) list.Add("合并内存列表");
            return list.Count > 0 ? string.Join(separator, list) : "未选择区域";
        }
    }
}
