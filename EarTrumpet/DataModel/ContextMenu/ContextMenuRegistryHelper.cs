using Microsoft.Win32;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace EarTrumpet.DataModel.ContextMenu
{
    public static class ContextMenuRegistryHelper
    {
        public const string BlockedSubKey = @"Software\Microsoft\Windows\CurrentVersion\Shell Extensions\Blocked";
        public const string Win11ClassicClsidSubKey = @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}";

        private sealed class KnownShellExInfo
        {
            public string DisplayName { get; set; }
            public string MuiResourceSpec { get; set; }
            public string SearchAliases { get; set; }
        }

        private sealed class ClsidInfoCacheItem
        {
            public string DisplayName;
            public string DllPath;
            public string IconLocation;
            public string SearchAliases;
        }

        private static readonly ConcurrentDictionary<string, Tuple<string, string>> FileVersionInfoCache =
            new ConcurrentDictionary<string, Tuple<string, string>>(StringComparer.OrdinalIgnoreCase);

        [ThreadStatic]
        private static Dictionary<string, ClsidInfoCacheItem> t_scanClsidInfoCache;

        [ThreadStatic]
        private static Dictionary<string, Tuple<bool, string>> t_scanClsidHealthCache;

        internal static void BeginScanCache()
        {
            t_scanClsidInfoCache = new Dictionary<string, ClsidInfoCacheItem>(StringComparer.OrdinalIgnoreCase);
            t_scanClsidHealthCache = new Dictionary<string, Tuple<bool, string>>(StringComparer.OrdinalIgnoreCase);
        }

        internal static void EndScanCache()
        {
            t_scanClsidInfoCache = null;
            t_scanClsidHealthCache = null;
        }

        private static readonly Regex MnemonicParenRegex = new Regex(@"\s*\(&[A-Za-z0-9]\)", RegexOptions.Compiled);
        private static readonly Regex PlainSingleLetterParenRegex = new Regex(@"\s*\([A-Za-z0-9]\)", RegexOptions.Compiled);
        private static readonly Regex WhitespaceCollapseRegex = new Regex(@"\s+", RegexOptions.Compiled);

        private static readonly Dictionary<string, KnownShellExInfo> KnownShellExMetadata =
            new Dictionary<string, KnownShellExInfo>(StringComparer.OrdinalIgnoreCase)
            {
                {
                    "{7AD84985-87B4-4A16-BE58-8B72A5B390F7}",
                    new KnownShellExInfo
                    {
                        DisplayName = "播放到设备",
                        MuiResourceSpec = @"@%SystemRoot%\System32\playtomenu.dll,-101",
                        SearchAliases = "播放到设备 PlayTo Play To menu Cast to Device 投屏 投影 媒体"
                    }
                },
                {
                    "{FFE2A43C-56B9-4BF5-9A79-CC6D4285608A}",
                    new KnownShellExInfo
                    {
                        DisplayName = "图片旋转 / 设为桌面背景",
                        SearchAliases = "向右旋转 向左旋转 旋转 设为桌面背景 壁纸 照片查看器 Windows Photo Viewer Image Verbs ShellImagePreview"
                    }
                },
                {
                    "{09A47860-11B0-4DA5-AFA5-26D86198A780}",
                    new KnownShellExInfo
                    {
                        DisplayName = "使用 Microsoft Defender 扫描",
                        SearchAliases = "使用 Microsoft Defender 扫描 Windows Defender 安全中心 病毒 杀毒 扫描 EPP"
                    }
                },
                {
                    "{F81E9010-6EA4-11CE-A7FF-00AA003CA9F6}",
                    new KnownShellExInfo
                    {
                        DisplayName = "授予访问权限",
                        MuiResourceSpec = @"@%SystemRoot%\System32\ntshrui.dll,-103",
                        SearchAliases = "授予访问权限 共享 分享 Sharing Shell extensions for sharing Give access to"
                    }
                },
                {
                    "{596AB062-B4D2-4215-9F74-E9109B0A8153}",
                    new KnownShellExInfo
                    {
                        DisplayName = "还原以前的版本",
                        MuiResourceSpec = @"@%SystemRoot%\System32\twext.dll,-1037",
                        SearchAliases = "还原以前的版本 以前的版本 恢复 历史版本 Previous Versions Property Page Restore previous versions"
                    }
                },
                {
                    "{09799AFB-AD67-11D1-ABCD-00C04FC30936}",
                    new KnownShellExInfo
                    {
                        DisplayName = "打开方式",
                        MuiResourceSpec = @"@%SystemRoot%\System32\shell32.dll,-5376",
                        SearchAliases = "打开方式 选择默认应用 Open With Context Menu Handler"
                    }
                },
                {
                    "{7BA4C740-9E81-11CF-99D3-00AA004AE837}",
                    new KnownShellExInfo
                    {
                        DisplayName = "发送到",
                        SearchAliases = "发送到 SendTo Microsoft SendTo Service"
                    }
                },
                {
                    "{D969A300-E7FF-11D0-A93B-00A0C90F2719}",
                    new KnownShellExInfo
                    {
                        DisplayName = "新建",
                        MuiResourceSpec = @"@%SystemRoot%\System32\shell32.dll,-30315",
                        SearchAliases = "新建 New Menu Handler"
                    }
                },
                {
                    "{F3D06E7C-1E45-4A26-847E-F9FCDEE59BE0}",
                    new KnownShellExInfo
                    {
                        DisplayName = "复制文件地址",
                        MuiResourceSpec = @"@%SystemRoot%\System32\shell32.dll,-30328",
                        SearchAliases = "复制文件地址 复制路径 Copy as Path Menu CopyAsPathMenu"
                    }
                },
                {
                    "{90AA3A4E-1CBA-4233-B8BB-535773D48449}",
                    new KnownShellExInfo
                    {
                        DisplayName = "固定到任务栏",
                        MuiResourceSpec = @"@%SystemRoot%\System32\shell32.dll,-5386",
                        SearchAliases = "固定到任务栏 取消固定 Taskband Pin Pin to taskbar"
                    }
                },
                {
                    "{A2A9545D-A0C2-42B4-9708-A0B2BADD77C8}",
                    new KnownShellExInfo
                    {
                        DisplayName = "固定到“开始”屏幕",
                        SearchAliases = "固定到开始屏幕 固定到开始菜单 开始屏幕 Start Menu Pin Pin to Start"
                    }
                },
                {
                    "{470C0EBD-5D73-4D58-9CED-E91E22E23282}",
                    new KnownShellExInfo
                    {
                        DisplayName = "固定到“开始”屏幕",
                        SearchAliases = "固定到开始屏幕 固定到开始菜单 开始屏幕 PintoStartScreen Pin To Start Screen"
                    }
                },
                {
                    "{3DAD6C5D-2167-4CAE-9914-F99E41C12CFA}",
                    new KnownShellExInfo
                    {
                        DisplayName = "包含到库中",
                        SearchAliases = "包含到库中 库 Include In Library Sub Context Menu Library Location"
                    }
                },
                {
                    "{474C98EE-CF3D-41F5-80E3-4AAB0AB04301}",
                    new KnownShellExInfo
                    {
                        DisplayName = "始终脱机可用 (脱机文件)",
                        SearchAliases = "始终脱机可用 脱机文件 同步 Offline Files cscui"
                    }
                },
                {
                    "{E61BF828-5E63-4287-BEF1-60B1A4FDE0E3}",
                    new KnownShellExInfo
                    {
                        DisplayName = "工作文件夹",
                        SearchAliases = "工作文件夹 WorkFolders Work Folders Context Menu Handler"
                    }
                },
                {
                    "{0BF754AA-C967-445C-AB3D-D8FDA9BAE7EF}",
                    new KnownShellExInfo
                    {
                        DisplayName = "下一个桌面背景",
                        SearchAliases = "下一个桌面背景 幻灯片 壁纸 DesktopSlideshow SlideshowContextMenu"
                    }
                },
                {
                    "{FBEB8A05-BEEE-4442-804E-409D6C4515E9}",
                    new KnownShellExInfo
                    {
                        DisplayName = "刻录到光盘",
                        SearchAliases = "刻录到光盘 CD Burning ShellFolder for CD Burning"
                    }
                },
                {
                    "{2854F705-3548-414C-A113-93E27C808C85}",
                    new KnownShellExInfo
                    {
                        DisplayName = "增强型存储",
                        SearchAliases = "增强型存储 加密驱动器 EnhancedStorageShell Enhanced Storage"
                    }
                },
                {
                    "{D6791A63-E7E2-4FEE-BF52-5DED8E86E9B8}",
                    new KnownShellExInfo
                    {
                        DisplayName = "便携设备菜单",
                        SearchAliases = "便携设备 手机 媒体设备 Portable Devices Menu"
                    }
                },
                {
                    "{E2BF9676-5F8F-435C-97EB-11607A5BEDF7}",
                    new KnownShellExInfo
                    {
                        DisplayName = "共享 (现代共享)",
                        SearchAliases = "共享 分享 Modern Sharing Share"
                    }
                },
                {
                    "{C2FBB630-2971-11D1-A18C-00C04FD75D13}",
                    new KnownShellExInfo
                    {
                        DisplayName = "复制到文件夹",
                        SearchAliases = "复制到 复制到文件夹 Copy To Folder"
                    }
                },
                {
                    "{C2FBB631-2971-11D1-A18C-00C04FD75D13}",
                    new KnownShellExInfo
                    {
                        DisplayName = "移动到文件夹",
                        SearchAliases = "移动到 移动到文件夹 Move To Folder"
                    }
                },
                {
                    "{D9EF8727-CAC2-4E60-809E-86F80A666C91}",
                    new KnownShellExInfo
                    {
                        DisplayName = "BitLocker 驱动器加密",
                        SearchAliases = "BitLocker 驱动器加密 加密 解锁"
                    }
                },
                {
                    "{CE3FB1D1-02AE-4A5F-A6E9-D9F1B4073E6C}",
                    new KnownShellExInfo
                    {
                        DisplayName = "使用 Windows Media Player 播放",
                        SearchAliases = "使用 Windows Media Player 播放 播放器 WMP Play"
                    }
                },
                {
                    "{F1B9284F-E9DC-4E68-9D7E-42362A59F0FD}",
                    new KnownShellExInfo
                    {
                        DisplayName = "添加到 Windows Media Player 列表",
                        SearchAliases = "添加到 Windows Media Player 列表 播放列表 WMP Enqueue"
                    }
                },
                {
                    "{7D4734E6-047E-41E2-AEAA-E763B4739DC4}",
                    new KnownShellExInfo
                    {
                        DisplayName = "使用 Windows Media Player 打开",
                        SearchAliases = "Windows Media Player 播放 WMP"
                    }
                },
                {
                    "{CB3D0F55-BC2C-4C1A-85ED-23ED75B5106B}",
                    new KnownShellExInfo
                    {
                        DisplayName = "OneDrive 共享 / 状态",
                        SearchAliases = "OneDrive 共享 释放空间 始终保留"
                    }
                },
                {
                    "{BFE0E2A4-C70C-4AD7-AC3D-10D1ECEBB5B4}",
                    new KnownShellExInfo
                    {
                        DisplayName = "使用“照片”编辑",
                        SearchAliases = "使用照片编辑 使用\"照片\"编辑 照片 编辑图片 Microsoft Photos AShellEdit ShellEdit"
                    }
                },
                {
                    "{23170F69-40C1-278A-1000-000100020000}",
                    new KnownShellExInfo
                    {
                        DisplayName = "7-Zip",
                        SearchAliases = "7-Zip 压缩 解压 添加到压缩包 提取文件 7-Zip Shell Extension"
                    }
                },
                {
                    "{5B69A6B4-393B-459C-8EBB-214237A9E7AC}",
                    new KnownShellExInfo
                    {
                        DisplayName = "Bandizip 压缩 / 解压",
                        SearchAliases = "Bandizip 压缩 解压 添加到 zip 自动解压 提取 AABdzCtx Class"
                    }
                },
                {
                    "{B41DB860-64E4-11D2-9906-E49FADC173CA}",
                    new KnownShellExInfo
                    {
                        DisplayName = "WinRAR 压缩 / 解压",
                        SearchAliases = "WinRAR 压缩 解压 添加到压缩文件 提取 rar zip"
                    }
                },
                {
                    "{B41DB860-8EE4-11D2-9906-E49FADC173CA}",
                    new KnownShellExInfo
                    {
                        DisplayName = "WinRAR 压缩 / 解压",
                        SearchAliases = "WinRAR 压缩 解压 添加到压缩文件 提取 rar zip"
                    }
                },
                {
                    "{3D1975AF-48C6-4F8E-A182-BE0E08FA86A9}",
                    new KnownShellExInfo
                    {
                        DisplayName = "NVIDIA 控制面板",
                        SearchAliases = "NVIDIA 控制面板 显卡 桌面菜单 DesktopContext NvCplDesktopContext"
                    }
                },
                {
                    "{F2E8B4A1-9C7D-4F6E-B3A5-8D2C1F4E9B7A}",
                    new KnownShellExInfo
                    {
                        DisplayName = "NVIDIA App",
                        SearchAliases = "NVIDIA 控制面板 显卡 桌面菜单 DesktopContext NvCplDesktopContext NvAppDesktopContext"
                    }
                },
                {
                    "{2A118EB5-5797-4F5E-8B3D-F4ECBA3C98E4}",
                    new KnownShellExInfo
                    {
                        DisplayName = "Adobe Creative Cloud",
                        SearchAliases = "Adobe Creative Cloud CoreSync AccExt Class 同步"
                    }
                },
                {
                    "{EE15C2BD-CECB-49F8-A113-CA1BFC528F5B}",
                    new KnownShellExInfo
                    {
                        DisplayName = "Google Drive 云端硬盘",
                        SearchAliases = "Google Drive 云端硬盘 共享 离线 DriveFS"
                    }
                }
            };

        private static readonly Dictionary<string, string> BuiltInVerbChineseFallbacks =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "open", "打开" },
                { "edit", "编辑" },
                { "print", "打印" },
                { "printto", "打印到" },
                { "find", "搜索" },
                { "play", "播放" },
                { "runas", "以管理员身份运行" },
                { "runasuser", "以其他用户身份运行" },
                { "explore", "浏览" },
                { "preview", "预览" },
                { "enqueue", "添加到 Windows Media Player 列表" },
                { "cmd", "在此处打开命令窗口" },
                { "powershell", "在此处打开 PowerShell 窗口" },
                { "setdesktopwallpaper", "设置为桌面背景" },
                { "pintohome", "固定到快速访问" },
                { "opennewwindow", "在新窗口中打开" },
                { "opennewtab", "在新标签页中打开" },
                { "opennewprocess", "在新进程中打开" },
                { "3d edit", "使用画图 3D 编辑" },
                { "display", "显示设置" },
                { "personalize", "个性化" },
                { "git_gui", "Open Git GUI here" },
                { "git_shell", "Open Git Bash here" },
                { "encrypt-bde", "启用 BitLocker" },
                { "encrypt-bde-elev", "启用 BitLocker" },
                { "manage-bde", "管理 BitLocker" },
                { "unlock-bde", "解锁驱动器" },
                { "resume-bde", "恢复 BitLocker 加密" },
                { "resume-bde-elev", "恢复 BitLocker 加密" },
                { "change-pin", "更改 BitLocker PIN" },
                { "change-passphrase", "更改 BitLocker 密码" },
                { "updateencryptionsettings", "文件所有权" },
                { "updateencryptionsettingswork", "文件所有权" }
            };

        private static readonly Dictionary<string, string> BuiltInVerbSearchAliases =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "open", "打开 Open" },
                { "edit", "编辑 Edit 画图" },
                { "print", "打印 Print" },
                { "printto", "打印 打印到 PrintTo" },
                { "find", "搜索 查找 Find" },
                { "play", "播放 Play Windows Media Player WMP" },
                { "runas", "以管理员身份运行 管理员 Run as administrator RunAs" },
                { "runasuser", "以其他用户身份运行 RunAsUser" },
                { "explore", "浏览 Explore" },
                { "preview", "预览 Preview" },
                { "enqueue", "添加到 Windows Media Player 列表 播放列表 队列 WMP Enqueue" },
                { "cmd", "在此处打开命令窗口 命令行 终端 CMD" },
                { "powershell", "在此处打开 PowerShell 窗口 终端 PowerShell" },
                { "setdesktopwallpaper", "设置为桌面背景 设为桌面背景 壁纸 Wallpaper" },
                { "pintohome", "固定到快速访问 Pin to Quick access" },
                { "opennewwindow", "在新窗口中打开 Open in new window" },
                { "opennewtab", "在新标签页中打开 Open in new tab" },
                { "opennewprocess", "在新进程中打开 Open in new process" },
                { "3d edit", "使用画图 3D 编辑 画图3D Paint 3D 3D Edit" },
                { "display", "显示设置 屏幕 分辨率 Display settings" },
                { "personalize", "个性化 桌面 主题 壁纸 Personalize" },
                { "git_gui", "Git GUI 图形界面 在此处打开 Git" },
                { "git_shell", "Git Bash 终端 命令行 在此处打开 Git" },
                { "encrypt-bde", "启用 BitLocker 加密 驱动器加密" },
                { "encrypt-bde-elev", "启用 BitLocker 加密 驱动器加密" },
                { "manage-bde", "管理 BitLocker 加密 驱动器加密" },
                { "unlock-bde", "解锁驱动器 BitLocker 解锁" },
                { "resume-bde", "恢复 BitLocker 加密" },
                { "resume-bde-elev", "恢复 BitLocker 加密" },
                { "change-pin", "更改 BitLocker PIN 密码" },
                { "change-passphrase", "更改 BitLocker 密码 口令" },
                { "updateencryptionsettings", "文件所有权 加密 工作 个人 EFS" },
                { "updateencryptionsettingswork", "文件所有权 加密 工作 个人 EFS" }
            };

        private static readonly Dictionary<string, int> BuiltInVerbResourceIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            { "open", 8496 },
            { "edit", 8516 },
            { "print", 8497 },
            { "find", 8503 },
            { "play", 8498 },
            { "runas", 8505 },
            { "explore", 8502 },
            { "preview", 8499 }
        };

        public static RegistryView View =>
            Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Registry32;

        public static RegistryKey OpenBaseKey(ContextMenuHive hive)
        {
            switch (hive)
            {
                case ContextMenuHive.CurrentUser:
                    return RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, View);
                case ContextMenuHive.LocalMachine:
                    return RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, View);
                default:
                    throw new ArgumentOutOfRangeException(nameof(hive));
            }
        }

        public static string GetHivePrefix(ContextMenuHive hive)
        {
            return hive == ContextMenuHive.LocalMachine ? "HKEY_LOCAL_MACHINE" : "HKEY_CURRENT_USER";
        }

        public static string GetClassesPrefix(ContextMenuHive hive)
        {
            return hive == ContextMenuHive.LocalMachine ? @"SOFTWARE\Classes" : @"Software\Classes";
        }

        public static string BuildFullRegistryPath(ContextMenuHive hive, string subKeyPath)
        {
            return GetHivePrefix(hive) + "\\" + subKeyPath;
        }

        public static bool IsProtectedShellPath(string classesRelativePath)
        {
            if (string.IsNullOrWhiteSpace(classesRelativePath))
            {
                return false;
            }

            string normalized = classesRelativePath.Trim('\\');
            return normalized.Equals(@"*\shell\open", StringComparison.OrdinalIgnoreCase) ||
                   normalized.Equals(@"Folder\shell\open", StringComparison.OrdinalIgnoreCase) ||
                   normalized.Equals(@"Folder\shell\opennewwindow", StringComparison.OrdinalIgnoreCase) ||
                   normalized.Equals(@"Directory\shell\open", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsOpenNewWindowPath(string subKeyPath)
        {
            return !string.IsNullOrEmpty(subKeyPath) &&
                   subKeyPath.EndsWith(@"Folder\shell\opennewwindow", StringComparison.OrdinalIgnoreCase);
        }

        public static string ExtractFilePathFromCommand(string command)
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                return null;
            }

            string trimmed = Environment.ExpandEnvironmentVariables(command.Trim());
            if (trimmed.StartsWith("\"", StringComparison.Ordinal))
            {
                int end = trimmed.IndexOf('"', 1);
                if (end > 1)
                {
                    return trimmed.Substring(1, end - 1);
                }
            }

            string[] exts = { ".exe", ".cmd", ".bat", ".msc", ".dll", ".vbs", ".ps1" };
            string lower = trimmed.ToLowerInvariant();
            foreach (string ext in exts)
            {
                int idx = lower.IndexOf(ext, StringComparison.Ordinal);
                if (idx > 0)
                {
                    int endIdx = idx + ext.Length;
                    if (endIdx == trimmed.Length || char.IsWhiteSpace(trimmed[endIdx]) || trimmed[endIdx] == '"')
                    {
                        return trimmed.Substring(0, endIdx).Trim('"');
                    }
                }
            }

            int space = trimmed.IndexOf(' ');
            return space > 0 ? trimmed.Substring(0, space) : trimmed;
        }

        public static string TryExtractRundll32TargetDll(string command)
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                return null;
            }

            string trimmed = Environment.ExpandEnvironmentVariables(command.Trim());
            string exePart = ExtractFilePathFromCommand(trimmed);
            if (string.IsNullOrWhiteSpace(exePart))
            {
                return null;
            }

            string exeName = Path.GetFileName(exePart);
            if (!exeName.Equals("rundll32.exe", StringComparison.OrdinalIgnoreCase) &&
                !exeName.Equals("rundll32", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            int afterExe = trimmed.IndexOf(exePart, StringComparison.OrdinalIgnoreCase);
            if (afterExe < 0)
            {
                return null;
            }

            string rest = trimmed.Substring(afterExe + exePart.Length).TrimStart(' ', '"');
            if (string.IsNullOrWhiteSpace(rest))
            {
                return null;
            }

            int comma = rest.IndexOf(',');
            string dllPart = (comma > 0 ? rest.Substring(0, comma) : rest).Trim().Trim('"');
            return Path.IsPathRooted(dllPart) ? dllPart : null;
        }

        public static bool EvaluateClsidHealth(string clsid, out string reason)
        {
            reason = null;
            if (string.IsNullOrWhiteSpace(clsid))
            {
                return true;
            }

            string cacheKey = clsid.Trim();
            Dictionary<string, Tuple<bool, string>> scanCache = t_scanClsidHealthCache;
            Tuple<bool, string> cached;
            if (scanCache != null && scanCache.TryGetValue(cacheKey, out cached))
            {
                reason = cached.Item2;
                return cached.Item1;
            }

            bool healthy = EvaluateClsidHealthCore(clsid, out reason);
            if (scanCache != null)
            {
                scanCache[cacheKey] = Tuple.Create(healthy, reason);
            }
            return healthy;
        }

        private static bool EvaluateClsidHealthCore(string clsid, out string reason)
        {
            reason = null;

            bool foundAnyClsidKey = false;
            bool hasServerSpec = false;
            string firstMissingServer = null;

            var views = Environment.Is64BitOperatingSystem
                ? new[] { RegistryView.Registry64, RegistryView.Registry32 }
                : new[] { RegistryView.Registry32 };

            foreach (var regView in views)
            {
                foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
                {
                    try
                    {
                        string prefix = hive == RegistryHive.LocalMachine ? @"SOFTWARE\Classes" : @"Software\Classes";
                        using (var baseKey = RegistryKey.OpenBaseKey(hive, regView))
                        using (var clsidKey = baseKey.OpenSubKey(prefix + @"\CLSID\" + clsid, false))
                        {
                            if (clsidKey == null)
                            {
                                continue;
                            }

                            foundAnyClsidKey = true;

                            using (var inproc = clsidKey.OpenSubKey("InprocServer32", false))
                            {
                                string dll = inproc?.GetValue(string.Empty) as string;
                                if (!string.IsNullOrWhiteSpace(dll))
                                {
                                    hasServerSpec = true;
                                    string cleanDll = dll.Trim().Trim('"');
                                    if (ContextMenuNative.FileOrCommandExists(cleanDll))
                                    {
                                        return true;
                                    }
                                    if (firstMissingServer == null)
                                    {
                                        firstMissingServer = cleanDll;
                                    }
                                }
                            }

                            using (var localSrv = clsidKey.OpenSubKey("LocalServer32", false))
                            {
                                string cmd = localSrv?.GetValue(string.Empty) as string;
                                string exe = ExtractFilePathFromCommand(cmd);
                                if (!string.IsNullOrWhiteSpace(exe))
                                {
                                    hasServerSpec = true;
                                    if (ContextMenuNative.FileOrCommandExists(exe))
                                    {
                                        return true;
                                    }
                                    if (firstMissingServer == null)
                                    {
                                        firstMissingServer = exe;
                                    }
                                }
                            }
                        }
                    }
                    catch
                    {
                    }
                }
            }

            // 检查 PackagedCom ClassIndex（现代包注册的 CLSID）
            if (!foundAnyClsidKey)
            {
                try
                {
                    using (var hklm = OpenBaseKey(ContextMenuHive.LocalMachine))
                    using (var pKey = hklm.OpenSubKey(@"SOFTWARE\Classes\PackagedCom\ClassIndex\" + clsid, false))
                    {
                        if (pKey != null)
                        {
                            return true;
                        }
                    }
                }
                catch
                {
                }
            }

            if (!foundAnyClsidKey)
            {
                reason = "软件已卸载（CLSID 注册项已丢失）";
                return false;
            }

            if (hasServerSpec && !string.IsNullOrEmpty(firstMissingServer))
            {
                reason = "目标组件文件已不存在: " + firstMissingServer;
                return false;
            }

            return true;
        }

        public static string StripMenuMnemonic(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return text;
            }

            string cleaned = MnemonicParenRegex.Replace(text, string.Empty);
            const string sentinel = "\0AMP\0";
            cleaned = cleaned.Replace("&&", sentinel);
            cleaned = cleaned.Replace("&", string.Empty);
            cleaned = cleaned.Replace(sentinel, "&");
            return cleaned.Trim();
        }

        public static string NormalizeForSearch(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            string s = StripMenuMnemonic(text);
            s = PlainSingleLetterParenRegex.Replace(s, string.Empty);
            s = s.Replace("\"", string.Empty)
                 .Replace("“", string.Empty)
                 .Replace("”", string.Empty)
                 .Replace("'", string.Empty)
                 .Replace("‘", string.Empty)
                 .Replace("’", string.Empty)
                 .Replace("「", string.Empty)
                 .Replace("」", string.Empty)
                 .Replace("...", string.Empty)
                 .Replace("…", string.Empty);
            s = WhitespaceCollapseRegex.Replace(s, " ").Trim();
            return s;
        }

        public static string RemoveAllWhitespace(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            return WhitespaceCollapseRegex.Replace(text, string.Empty);
        }

        public static List<string> SplitCjkBoundaryTokens(string normalizedText)
        {
            var tokens = new List<string>();
            if (string.IsNullOrWhiteSpace(normalizedText))
            {
                return tokens;
            }

            var current = new StringBuilder();
            bool? lastIsCjk = null;

            for (int i = 0; i < normalizedText.Length; i++)
            {
                char c = normalizedText[i];
                if (char.IsWhiteSpace(c))
                {
                    if (current.Length > 0)
                    {
                        tokens.Add(current.ToString());
                        current.Clear();
                    }
                    lastIsCjk = null;
                    continue;
                }

                bool isCjk = c >= '\u4e00' && c <= '\u9fff';
                if (lastIsCjk.HasValue && lastIsCjk.Value != isCjk)
                {
                    if (current.Length > 0)
                    {
                        tokens.Add(current.ToString());
                        current.Clear();
                    }
                }

                current.Append(c);
                lastIsCjk = isCjk;
            }

            if (current.Length > 0)
            {
                tokens.Add(current.ToString());
            }

            return tokens;
        }

        private static bool ContainsCjk(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c >= '\u4e00' && c <= '\u9fff')
                {
                    return true;
                }
            }
            return false;
        }

        public static bool TryGetKnownShellExDisplayNameAndAliases(string clsid, out string displayName, out string aliases)
        {
            displayName = null;
            aliases = null;
            if (string.IsNullOrWhiteSpace(clsid))
            {
                return false;
            }

            string key = clsid.Trim();
            if (Guid.TryParse(key, out Guid g))
            {
                key = g.ToString("B").ToUpperInvariant();
            }

            if (!KnownShellExMetadata.TryGetValue(key, out KnownShellExInfo info))
            {
                return false;
            }

            string resolved = null;
            if (!string.IsNullOrWhiteSpace(info.MuiResourceSpec))
            {
                string mui = ContextMenuNative.ResolveIndirectString(info.MuiResourceSpec);
                if (!string.IsNullOrWhiteSpace(mui) && !mui.StartsWith("@", StringComparison.Ordinal))
                {
                    string cleanedMui = StripMenuMnemonic(mui);
                    if (ContainsCjk(cleanedMui) &&
                        cleanedMui.IndexOf('%') < 0 &&
                        cleanedMui.IndexOf("$(", StringComparison.Ordinal) < 0)
                    {
                        resolved = cleanedMui;
                    }
                }
            }

            displayName = !string.IsNullOrWhiteSpace(resolved) ? resolved : info.DisplayName;
            aliases = info.SearchAliases;
            return true;
        }

        public static string GetShellVerbSearchAliases(string verbName, string rawDisplayName, string filePath)
        {
            var sb = new StringBuilder();
            AppendUniquePart(sb, verbName);
            AppendUniquePart(sb, rawDisplayName);
            if (!string.IsNullOrWhiteSpace(verbName))
            {
                if (BuiltInVerbChineseFallbacks.TryGetValue(verbName, out string zh))
                {
                    AppendUniquePart(sb, zh);
                }
                if (BuiltInVerbSearchAliases.TryGetValue(verbName, out string alias))
                {
                    AppendUniquePart(sb, alias);
                }
            }
            if (!string.IsNullOrWhiteSpace(filePath))
            {
                try
                {
                    string exeNoExt = Path.GetFileNameWithoutExtension(filePath);
                    AppendUniquePart(sb, exeNoExt);
                }
                catch
                {
                }
            }
            return sb.ToString();
        }

        private static void AppendUniquePart(StringBuilder sb, string part)
        {
            if (string.IsNullOrWhiteSpace(part))
            {
                return;
            }

            string trimmed = part.Trim();
            if (sb.Length == 0)
            {
                sb.Append(trimmed);
                return;
            }

            if (sb.ToString().IndexOf(trimmed, StringComparison.OrdinalIgnoreCase) < 0)
            {
                sb.Append(' ').Append(trimmed);
            }
        }

        public static string ResolveShellDisplayName(RegistryKey key, string keyName, bool isMultiItem)
        {
            if (key != null)
            {
                string muiVerb = key.GetValue("MUIVerb") as string;
                if (!string.IsNullOrWhiteSpace(muiVerb))
                {
                    bool isIndirect = muiVerb.StartsWith("@", StringComparison.Ordinal);
                    string resolvedMui = ContextMenuNative.ResolveIndirectString(muiVerb);
                    if (!string.IsNullOrWhiteSpace(resolvedMui) && !resolvedMui.StartsWith("@", StringComparison.Ordinal))
                    {
                        string cleaned = StripMenuMnemonic(resolvedMui);
                        if (isIndirect && !ContainsCjk(cleaned) &&
                            BuiltInVerbChineseFallbacks.TryGetValue(keyName, out string zhFallback))
                        {
                            return zhFallback;
                        }
                        if (!string.IsNullOrWhiteSpace(cleaned))
                        {
                            return cleaned;
                        }
                    }
                }

                if (!isMultiItem)
                {
                    string defVal = key.GetValue(string.Empty) as string;
                    if (!string.IsNullOrWhiteSpace(defVal))
                    {
                        bool isIndirect = defVal.StartsWith("@", StringComparison.Ordinal);
                        string resolvedDef = ContextMenuNative.ResolveIndirectString(defVal);
                        if (!string.IsNullOrWhiteSpace(resolvedDef) && !resolvedDef.StartsWith("@", StringComparison.Ordinal))
                        {
                            string cleaned = StripMenuMnemonic(resolvedDef);
                            if (isIndirect && !ContainsCjk(cleaned) &&
                                BuiltInVerbChineseFallbacks.TryGetValue(keyName, out string zhFallback))
                            {
                                return zhFallback;
                            }
                            if (!string.IsNullOrWhiteSpace(cleaned))
                            {
                                return cleaned;
                            }
                        }
                    }
                }
            }

            if (BuiltInVerbResourceIds.TryGetValue(keyName, out int resId))
            {
                string builtIn = ContextMenuNative.ResolveIndirectString("@windows.storage.dll,-" + resId);
                if (!string.IsNullOrWhiteSpace(builtIn) && !builtIn.StartsWith("@", StringComparison.Ordinal))
                {
                    string cleaned = StripMenuMnemonic(builtIn);
                    if (!ContainsCjk(cleaned) && BuiltInVerbChineseFallbacks.TryGetValue(keyName, out string zhFallback))
                    {
                        return zhFallback;
                    }
                    if (!string.IsNullOrWhiteSpace(cleaned))
                    {
                        return cleaned;
                    }
                }
            }

            if (BuiltInVerbChineseFallbacks.TryGetValue(keyName, out string fallbackName) && ContainsCjk(fallbackName))
            {
                return fallbackName;
            }

            return keyName;
        }

        public static void ResolveClsidInfo(string clsid, out string displayName, out string dllPath, out string iconLocation)
        {
            ResolveClsidInfo(clsid, out displayName, out dllPath, out iconLocation, out _);
        }

        public static void ResolveClsidInfo(string clsid, out string displayName, out string dllPath, out string iconLocation, out string searchAliases)
        {
            displayName = null;
            dllPath = null;
            iconLocation = null;
            searchAliases = null;

            if (string.IsNullOrWhiteSpace(clsid))
            {
                return;
            }

            string cacheKey = clsid.Trim();
            Dictionary<string, ClsidInfoCacheItem> scanCache = t_scanClsidInfoCache;
            ClsidInfoCacheItem cached;
            if (scanCache != null && scanCache.TryGetValue(cacheKey, out cached))
            {
                displayName = cached.DisplayName;
                dllPath = cached.DllPath;
                iconLocation = cached.IconLocation;
                searchAliases = cached.SearchAliases;
                return;
            }

            ResolveClsidInfoCore(clsid, out displayName, out dllPath, out iconLocation, out searchAliases);
            if (scanCache != null)
            {
                scanCache[cacheKey] = new ClsidInfoCacheItem
                {
                    DisplayName = displayName,
                    DllPath = dllPath,
                    IconLocation = iconLocation,
                    SearchAliases = searchAliases
                };
            }
        }

        private static void ResolveClsidInfoCore(string clsid, out string displayName, out string dllPath, out string iconLocation, out string searchAliases)
        {
            displayName = null;
            dllPath = null;
            iconLocation = null;
            searchAliases = null;

            string rawClsidName = null;
            foreach (ContextMenuHive hive in new[] { ContextMenuHive.CurrentUser, ContextMenuHive.LocalMachine })
            {
                try
                {
                    using (var baseKey = OpenBaseKey(hive))
                    using (var clsidKey = baseKey.OpenSubKey(GetClassesPrefix(hive) + @"\CLSID\" + clsid, false))
                    {
                        if (clsidKey == null)
                        {
                            continue;
                        }

                        if (string.IsNullOrWhiteSpace(rawClsidName))
                        {
                            string localized = clsidKey.GetValue("LocalizedString") as string;
                            string resolvedLoc = ContextMenuNative.ResolveIndirectString(localized);
                            if (!string.IsNullOrWhiteSpace(resolvedLoc) && !resolvedLoc.StartsWith("@", StringComparison.Ordinal))
                            {
                                rawClsidName = StripMenuMnemonic(resolvedLoc);
                            }
                            else
                            {
                                string def = clsidKey.GetValue(string.Empty) as string;
                                string resolvedDef = ContextMenuNative.ResolveIndirectString(def);
                                if (!string.IsNullOrWhiteSpace(resolvedDef) && !resolvedDef.StartsWith("@", StringComparison.Ordinal))
                                {
                                    rawClsidName = StripMenuMnemonic(resolvedDef);
                                }
                            }
                        }

                        if (string.IsNullOrWhiteSpace(iconLocation))
                        {
                            using (var iconKey = clsidKey.OpenSubKey("DefaultIcon", false))
                            {
                                iconLocation = iconKey?.GetValue(string.Empty) as string;
                            }
                        }

                        if (string.IsNullOrWhiteSpace(dllPath))
                        {
                            using (var inproc = clsidKey.OpenSubKey("InprocServer32", false))
                            {
                                dllPath = inproc?.GetValue(string.Empty) as string;
                            }
                            if (string.IsNullOrWhiteSpace(dllPath))
                            {
                                using (var localSrv = clsidKey.OpenSubKey("LocalServer32", false))
                                {
                                    dllPath = ExtractFilePathFromCommand(localSrv?.GetValue(string.Empty) as string);
                                }
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            var aliasBuilder = new StringBuilder();
            if (TryGetKnownShellExDisplayNameAndAliases(clsid, out string knownName, out string knownAliases))
            {
                displayName = knownName;
                AppendUniquePart(aliasBuilder, knownAliases);
                AppendUniquePart(aliasBuilder, rawClsidName);
                searchAliases = aliasBuilder.ToString();
                return;
            }

            displayName = rawClsidName;
            AppendUniquePart(aliasBuilder, rawClsidName);

            if (!string.IsNullOrWhiteSpace(dllPath))
            {
                Tuple<string, string> verInfo = GetCachedFileVersionDescriptions(dllPath);
                string fileDesc = verInfo.Item1;
                string productName = verInfo.Item2;
                AppendUniquePart(aliasBuilder, fileDesc);
                AppendUniquePart(aliasBuilder, productName);

                bool nameNeedsUpgrade = string.IsNullOrWhiteSpace(displayName) ||
                                        displayName.EndsWith(" Class", StringComparison.OrdinalIgnoreCase);
                if (nameNeedsUpgrade)
                {
                    string candidate = !string.IsNullOrWhiteSpace(fileDesc) && !IsGenericWindowsDescription(fileDesc)
                        ? fileDesc
                        : (!string.IsNullOrWhiteSpace(productName) && !IsGenericWindowsDescription(productName) ? productName : null);
                    if (!string.IsNullOrWhiteSpace(candidate))
                    {
                        displayName = candidate;
                    }
                }
            }

            searchAliases = aliasBuilder.ToString();
        }

        private static Tuple<string, string> GetCachedFileVersionDescriptions(string rawPath)
        {
            string cleanPath = Environment.ExpandEnvironmentVariables(rawPath.Trim().Trim('"'));
            if (FileVersionInfoCache.TryGetValue(cleanPath, out Tuple<string, string> cached))
            {
                return cached;
            }

            Tuple<string, string> info = Tuple.Create<string, string>(null, null);
            try
            {
                if (File.Exists(cleanPath))
                {
                    FileVersionInfo fvi = FileVersionInfo.GetVersionInfo(cleanPath);
                    string desc = string.IsNullOrWhiteSpace(fvi.FileDescription) ? null : fvi.FileDescription.Trim();
                    string prod = string.IsNullOrWhiteSpace(fvi.ProductName) ? null : fvi.ProductName.Trim();
                    info = Tuple.Create(desc, prod);
                }
            }
            catch
            {
            }

            FileVersionInfoCache[cleanPath] = info;
            return info;
        }

        private static bool IsGenericWindowsDescription(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return true;
            }

            return text.IndexOf("Microsoft® Windows", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   text.IndexOf("Operating System", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   text.IndexOf("操作系统", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static HashSet<string> ReadBlockedClsids(ContextMenuHive hive)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var baseKey = OpenBaseKey(hive))
                using (var key = baseKey.OpenSubKey(BlockedSubKey, false))
                {
                    if (key != null)
                    {
                        foreach (string name in key.GetValueNames())
                        {
                            if (!string.IsNullOrWhiteSpace(name))
                            {
                                set.Add(name.Trim());
                            }
                        }
                    }
                }
            }
            catch
            {
            }
            return set;
        }

        public static bool IsWin11ClassicMenuEnabled()
        {
            try
            {
                using (var baseKey = OpenBaseKey(ContextMenuHive.CurrentUser))
                using (var key = baseKey.OpenSubKey(Win11ClassicClsidSubKey + @"\InprocServer32", false))
                {
                    return key != null;
                }
            }
            catch
            {
                return false;
            }
        }

        public static string GetParentPath(string subKeyPath)
        {
            int idx = subKeyPath.LastIndexOf('\\');
            return idx > 0 ? subKeyPath.Substring(0, idx) : string.Empty;
        }

        public static string GetKeyName(string subKeyPath)
        {
            int idx = subKeyPath.LastIndexOf('\\');
            return idx >= 0 ? subKeyPath.Substring(idx + 1) : subKeyPath;
        }

        public static void CopySubKeyTree(RegistryKey srcKey, RegistryKey dstKey)
        {
            foreach (string valueName in srcKey.GetValueNames())
            {
                object val = srcKey.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                RegistryValueKind kind = srcKey.GetValueKind(valueName);
                if (val != null)
                {
                    dstKey.SetValue(valueName, val, kind);
                }
            }

            foreach (string subName in srcKey.GetSubKeyNames())
            {
                using (var srcSub = srcKey.OpenSubKey(subName, false))
                using (var dstSub = dstKey.CreateSubKey(subName, true))
                {
                    if (srcSub != null && dstSub != null)
                    {
                        CopySubKeyTree(srcSub, dstSub);
                    }
                }
            }
        }

        public static void MoveSubKeyTree(ContextMenuHive hive, string srcSubKeyPath, string dstSubKeyPath)
        {
            if (string.Equals(srcSubKeyPath, dstSubKeyPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            using (var baseKey = OpenBaseKey(hive))
            using (var srcKey = baseKey.OpenSubKey(srcSubKeyPath, false))
            {
                if (srcKey == null)
                {
                    return;
                }

                using (var dstKey = baseKey.CreateSubKey(dstSubKeyPath, true))
                {
                    if (dstKey == null)
                    {
                        throw new InvalidOperationException("无法创建目标注册表项: " + dstSubKeyPath);
                    }
                    CopySubKeyTree(srcKey, dstKey);
                }
            }

            DeleteSubKeyTreeSafe(hive, srcSubKeyPath, throwOnError: true);
        }

        public static void DeleteSubKeyTreeSafe(ContextMenuHive hive, string subKeyPath, bool throwOnError)
        {
            try
            {
                string parentPath = GetParentPath(subKeyPath);
                string keyName = GetKeyName(subKeyPath);
                using (var baseKey = OpenBaseKey(hive))
                using (var parentKey = string.IsNullOrEmpty(parentPath) ? baseKey : baseKey.OpenSubKey(parentPath, true))
                {
                    if (parentKey == null)
                    {
                        return;
                    }

                    using (var target = parentKey.OpenSubKey(keyName, false))
                    {
                        if (target == null)
                        {
                            return;
                        }
                    }

                    parentKey.DeleteSubKeyTree(keyName, false);
                }
            }
            catch
            {
                if (throwOnError)
                {
                    throw;
                }
            }
        }

        public static bool ExportKeyTreeToRegFile(ContextMenuHive hive, string subKeyPath, string outputFilePath)
        {
            return ExportKeyTreesToRegFile(hive, new[] { subKeyPath }, outputFilePath);
        }

        public static bool ExportKeyTreesToRegFile(ContextMenuHive hive, IEnumerable<string> subKeyPaths, string outputFilePath)
        {
            if (subKeyPaths == null)
            {
                return false;
            }

            var sb = new StringBuilder();
            sb.AppendLine("Windows Registry Editor Version 5.00");
            sb.AppendLine();

            int exportedCount = 0;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            using (var baseKey = OpenBaseKey(hive))
            {
                foreach (string subKeyPath in subKeyPaths)
                {
                    if (string.IsNullOrWhiteSpace(subKeyPath) || !seen.Add(subKeyPath))
                    {
                        continue;
                    }

                    using (var rootTarget = baseKey.OpenSubKey(subKeyPath, false))
                    {
                        if (rootTarget == null)
                        {
                            continue;
                        }

                        WriteKeyRecursive(sb, GetHivePrefix(hive) + "\\" + subKeyPath, rootTarget);
                        exportedCount++;
                    }
                }
            }

            if (exportedCount == 0)
            {
                return false;
            }

            string dir = Path.GetDirectoryName(outputFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(outputFilePath, sb.ToString(), new UnicodeEncoding(false, true));
            return true;
        }

        private static void WriteKeyRecursive(StringBuilder sb, string fullPath, RegistryKey key)
        {
            sb.Append('[').Append(fullPath).AppendLine("]");
            foreach (string valueName in key.GetValueNames())
            {
                object rawValue = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                RegistryValueKind kind = key.GetValueKind(valueName);
                if (rawValue == null)
                {
                    continue;
                }

                string formattedName = string.IsNullOrEmpty(valueName)
                    ? "@"
                    : "\"" + EscapeRegString(valueName) + "\"";
                string formattedData = FormatRegValueData(rawValue, kind);
                sb.Append(formattedName).Append('=').AppendLine(formattedData);
            }
            sb.AppendLine();

            foreach (string subName in key.GetSubKeyNames())
            {
                using (var subKey = key.OpenSubKey(subName, false))
                {
                    if (subKey != null)
                    {
                        WriteKeyRecursive(sb, fullPath + "\\" + subName, subKey);
                    }
                }
            }
        }

        private static string EscapeRegString(string s)
        {
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        private static string FormatRegValueData(object rawValue, RegistryValueKind kind)
        {
            switch (kind)
            {
                case RegistryValueKind.String:
                    return "\"" + EscapeRegString(rawValue.ToString()) + "\"";

                case RegistryValueKind.DWord:
                    uint dw = unchecked((uint)Convert.ToInt32(rawValue, CultureInfo.InvariantCulture));
                    return "dword:" + dw.ToString("x8", CultureInfo.InvariantCulture);

                case RegistryValueKind.QWord:
                    ulong qw = unchecked((ulong)Convert.ToInt64(rawValue, CultureInfo.InvariantCulture));
                    return "hex(b):" + FormatBytesHex(BitConverter.GetBytes(qw));

                case RegistryValueKind.Binary:
                    return "hex:" + FormatBytesHex((byte[])rawValue);

                case RegistryValueKind.ExpandString:
                    byte[] expBytes = Encoding.Unicode.GetBytes(rawValue.ToString() + "\0");
                    return "hex(2):" + FormatBytesHex(expBytes);

                case RegistryValueKind.MultiString:
                    string[] arr = rawValue as string[] ?? new string[0];
                    string joined = string.Join("\0", arr) + "\0\0";
                    byte[] multiBytes = Encoding.Unicode.GetBytes(joined);
                    return "hex(7):" + FormatBytesHex(multiBytes);

                case RegistryValueKind.None:
                    byte[] noneBytes = rawValue as byte[] ?? new byte[0];
                    return "hex(0):" + FormatBytesHex(noneBytes);

                default:
                    return "\"" + EscapeRegString(rawValue.ToString()) + "\"";
            }
        }

        private static string FormatBytesHex(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
            {
                return string.Empty;
            }

            var sb = new StringBuilder(bytes.Length * 3);
            for (int i = 0; i < bytes.Length; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }
                sb.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        public static void ImportRegFile(string regFilePath)
        {
            if (!File.Exists(regFilePath))
            {
                throw new FileNotFoundException("找不到备份的 .reg 文件", regFilePath);
            }

            string[] rawLines = File.ReadAllLines(regFilePath);
            var logicalLines = new List<string>(rawLines.Length);
            var currentBuilder = new StringBuilder();
            bool continuing = false;

            foreach (string raw in rawLines)
            {
                string line = continuing ? raw.TrimStart() : raw;
                if (line.EndsWith("\\", StringComparison.Ordinal))
                {
                    currentBuilder.Append(line.Substring(0, line.Length - 1));
                    continuing = true;
                }
                else
                {
                    currentBuilder.Append(line);
                    logicalLines.Add(currentBuilder.ToString());
                    currentBuilder.Clear();
                    continuing = false;
                }
            }
            if (currentBuilder.Length > 0)
            {
                logicalLines.Add(currentBuilder.ToString());
            }

            RegistryKey activeBaseKey = null;
            RegistryKey activeKey = null;

            try
            {
                foreach (string rawLine in logicalLines)
                {
                    string line = rawLine.Trim();
                    if (string.IsNullOrEmpty(line) || line.StartsWith(";", StringComparison.Ordinal) ||
                        line.StartsWith("Windows Registry Editor", StringComparison.OrdinalIgnoreCase) ||
                        line.StartsWith("REGEDIT4", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal))
                    {
                        activeKey?.Dispose();
                        activeBaseKey?.Dispose();
                        activeKey = null;
                        activeBaseKey = null;

                        string section = line.Substring(1, line.Length - 2);
                        bool isDeleteSection = section.StartsWith("-", StringComparison.Ordinal);
                        if (isDeleteSection)
                        {
                            section = section.Substring(1);
                        }

                        ParseFullRegistryPath(section, out ContextMenuHive hive, out string subPath);
                        if (isDeleteSection)
                        {
                            DeleteSubKeyTreeSafe(hive, subPath, throwOnError: true);
                        }
                        else
                        {
                            activeBaseKey = OpenBaseKey(hive);
                            activeKey = activeBaseKey.CreateSubKey(subPath, true);
                        }
                        continue;
                    }

                    if (activeKey == null)
                    {
                        continue;
                    }

                    ParseRegValueAssignment(line, out string valueName, out string rhs);
                    if (rhs == "-")
                    {
                        activeKey.DeleteValue(valueName, false);
                        continue;
                    }

                    ParseRegRhsValue(rhs, out object valueObj, out RegistryValueKind kind);
                    if (valueObj != null)
                    {
                        activeKey.SetValue(valueName, valueObj, kind);
                    }
                }
            }
            finally
            {
                activeKey?.Dispose();
                activeBaseKey?.Dispose();
            }
        }

        private static void ParseFullRegistryPath(string fullPath, out ContextMenuHive hive, out string subPath)
        {
            int idx = fullPath.IndexOf('\\');
            string root = idx > 0 ? fullPath.Substring(0, idx) : fullPath;
            subPath = idx > 0 ? fullPath.Substring(idx + 1) : string.Empty;

            if (root.Equals("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase) ||
                root.Equals("HKLM", StringComparison.OrdinalIgnoreCase))
            {
                hive = ContextMenuHive.LocalMachine;
            }
            else if (root.Equals("HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase) ||
                     root.Equals("HKCU", StringComparison.OrdinalIgnoreCase))
            {
                hive = ContextMenuHive.CurrentUser;
            }
            else
            {
                throw new NotSupportedException("不支持还原此注册表根键: " + root);
            }
        }

        private static void ParseRegValueAssignment(string line, out string valueName, out string rhs)
        {
            if (line.StartsWith("@=", StringComparison.Ordinal))
            {
                valueName = string.Empty;
                rhs = line.Substring(2).Trim();
                return;
            }

            if (!line.StartsWith("\"", StringComparison.Ordinal))
            {
                int eq = line.IndexOf('=');
                valueName = eq > 0 ? line.Substring(0, eq).Trim() : string.Empty;
                rhs = eq > 0 ? line.Substring(eq + 1).Trim() : string.Empty;
                return;
            }

            var sb = new StringBuilder();
            int i = 1;
            while (i < line.Length)
            {
                char c = line[i];
                if (c == '\\' && i + 1 < line.Length)
                {
                    sb.Append(line[i + 1]);
                    i += 2;
                }
                else if (c == '"')
                {
                    i++;
                    break;
                }
                else
                {
                    sb.Append(c);
                    i++;
                }
            }

            valueName = sb.ToString();
            int eqIdx = line.IndexOf('=', i);
            rhs = eqIdx >= 0 ? line.Substring(eqIdx + 1).Trim() : string.Empty;
        }

        private static void ParseRegRhsValue(string rhs, out object valueObj, out RegistryValueKind kind)
        {
            if (rhs.StartsWith("\"", StringComparison.Ordinal) && rhs.EndsWith("\"", StringComparison.Ordinal) && rhs.Length >= 2)
            {
                kind = RegistryValueKind.String;
                valueObj = UnescapeRegString(rhs.Substring(1, rhs.Length - 2));
                return;
            }

            if (rhs.StartsWith("dword:", StringComparison.OrdinalIgnoreCase))
            {
                kind = RegistryValueKind.DWord;
                string hex = rhs.Substring(6).Trim();
                uint parsed = uint.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                valueObj = unchecked((int)parsed);
                return;
            }

            if (rhs.StartsWith("hex:", StringComparison.OrdinalIgnoreCase))
            {
                kind = RegistryValueKind.Binary;
                valueObj = ParseHexByteList(rhs.Substring(4));
                return;
            }

            if (rhs.StartsWith("hex(", StringComparison.OrdinalIgnoreCase))
            {
                int close = rhs.IndexOf("):", StringComparison.Ordinal);
                if (close > 4)
                {
                    string typeCode = rhs.Substring(4, close - 4).Trim().ToLowerInvariant();
                    byte[] bytes = ParseHexByteList(rhs.Substring(close + 2));
                    switch (typeCode)
                    {
                        case "2":
                            kind = RegistryValueKind.ExpandString;
                            valueObj = Encoding.Unicode.GetString(bytes).TrimEnd('\0');
                            return;
                        case "7":
                            kind = RegistryValueKind.MultiString;
                            string decoded = Encoding.Unicode.GetString(bytes);
                            string[] split = decoded.Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
                            valueObj = split;
                            return;
                        case "b":
                            kind = RegistryValueKind.QWord;
                            byte[] padded = new byte[8];
                            Array.Copy(bytes, 0, padded, 0, Math.Min(8, bytes.Length));
                            valueObj = BitConverter.ToInt64(padded, 0);
                            return;
                        case "0":
                            kind = RegistryValueKind.None;
                            valueObj = bytes;
                            return;
                    }
                }
            }

            kind = RegistryValueKind.String;
            valueObj = rhs;
        }

        private static string UnescapeRegString(string input)
        {
            var sb = new StringBuilder(input.Length);
            for (int i = 0; i < input.Length; i++)
            {
                if (input[i] == '\\' && i + 1 < input.Length)
                {
                    sb.Append(input[i + 1]);
                    i++;
                }
                else
                {
                    sb.Append(input[i]);
                }
            }
            return sb.ToString();
        }

        private static byte[] ParseHexByteList(string hexList)
        {
            if (string.IsNullOrWhiteSpace(hexList))
            {
                return new byte[0];
            }

            string[] tokens = hexList.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            byte[] result = new byte[tokens.Length];
            for (int i = 0; i < tokens.Length; i++)
            {
                result[i] = byte.Parse(tokens[i].Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }
            return result;
        }

        public static void ExecuteOpLocal(ContextMenuOpItem op)
        {
            switch (op.OpType)
            {
                case ContextMenuOpType.SetEnabled:
                    ExecuteSetEnabled(op);
                    break;

                case ContextMenuOpType.DeleteRegistryTree:
                    DeleteSubKeyTreeSafe(op.Hive, op.RegistrySubKeyPath, throwOnError: true);
                    if (op.EntryKind == ContextMenuEntryKind.ClassicShellEx)
                    {
                        string altPath = ToggleHandlerFolder(op.RegistrySubKeyPath, enable: false);
                        if (!string.IsNullOrEmpty(altPath))
                        {
                            DeleteSubKeyTreeSafe(op.Hive, altPath, throwOnError: false);
                        }
                    }
                    else if (op.EntryKind == ContextMenuEntryKind.ShellNew)
                    {
                        string altPath = ToggleShellNewFolder(op.RegistrySubKeyPath, enable: false);
                        if (!string.IsNullOrEmpty(altPath))
                        {
                            DeleteSubKeyTreeSafe(op.Hive, altPath, throwOnError: false);
                        }
                    }
                    break;

                case ContextMenuOpType.ImportRegFile:
                    ImportRegFile(op.BackupRegFilePath);
                    break;

                case ContextMenuOpType.SetWin11ClassicMenu:
                    using (var baseKey = OpenBaseKey(ContextMenuHive.CurrentUser))
                    {
                        if (op.Enable)
                        {
                            using (var k = baseKey.CreateSubKey(Win11ClassicClsidSubKey + @"\InprocServer32", true))
                            {
                                k?.SetValue(string.Empty, string.Empty, RegistryValueKind.String);
                            }
                        }
                        else
                        {
                            DeleteSubKeyTreeSafe(ContextMenuHive.CurrentUser, Win11ClassicClsidSubKey, throwOnError: false);
                        }
                    }
                    break;
            }
        }

        private static void ExecuteSetEnabled(ContextMenuOpItem op)
        {
            switch (op.EntryKind)
            {
                case ContextMenuEntryKind.Win11PackagedCom:
                    SetBlockedClsid(op.Hive, op.Clsid, !op.Enable);
                    break;

                case ContextMenuEntryKind.ClassicShell:
                    using (var baseKey = OpenBaseKey(op.Hive))
                    using (var key = baseKey.OpenSubKey(op.RegistrySubKeyPath, true))
                    {
                        if (key == null)
                        {
                            throw new InvalidOperationException("注册表项不存在: " + op.RegistrySubKeyPath);
                        }

                        if (op.Enable)
                        {
                            key.DeleteValue("HideBasedOnVelocityId", false);
                            key.DeleteValue("LegacyDisable", false);
                            key.DeleteValue("ProgrammaticAccessOnly", false);
                        }
                        else
                        {
                            key.SetValue("HideBasedOnVelocityId", 0x639bc8, RegistryValueKind.DWord);
                            if (!op.IsProtectedOpenNewWindow && !IsOpenNewWindowPath(op.RegistrySubKeyPath))
                            {
                                key.SetValue("LegacyDisable", string.Empty, RegistryValueKind.String);
                            }
                            key.SetValue("ProgrammaticAccessOnly", string.Empty, RegistryValueKind.String);
                        }
                    }
                    break;

                case ContextMenuEntryKind.ClassicShellEx:
                    string targetPath = ToggleHandlerFolder(op.RegistrySubKeyPath, op.Enable);
                    if (!string.IsNullOrEmpty(targetPath) &&
                        !string.Equals(op.RegistrySubKeyPath, targetPath, StringComparison.OrdinalIgnoreCase))
                    {
                        MoveSubKeyTree(op.Hive, op.RegistrySubKeyPath, targetPath);
                    }
                    if (op.Enable && !string.IsNullOrWhiteSpace(op.Clsid))
                    {
                        SetBlockedClsid(op.Hive, op.Clsid, blocked: false);
                    }
                    break;

                case ContextMenuEntryKind.ShellNew:
                    string targetSn = ToggleShellNewFolder(op.RegistrySubKeyPath, op.Enable);
                    if (!string.IsNullOrEmpty(targetSn) &&
                        !string.Equals(op.RegistrySubKeyPath, targetSn, StringComparison.OrdinalIgnoreCase))
                    {
                        MoveSubKeyTree(op.Hive, op.RegistrySubKeyPath, targetSn);
                    }
                    break;

                case ContextMenuEntryKind.OpenWith:
                    using (var baseKey = OpenBaseKey(op.Hive))
                    using (var key = baseKey.OpenSubKey(op.RegistrySubKeyPath, true))
                    {
                        if (key == null)
                        {
                            throw new InvalidOperationException("注册表项不存在: " + op.RegistrySubKeyPath);
                        }

                        if (op.Enable)
                        {
                            key.DeleteValue("NoOpenWith", false);
                        }
                        else
                        {
                            key.SetValue("NoOpenWith", string.Empty, RegistryValueKind.String);
                        }
                    }
                    break;
            }
        }

        public static void SetBlockedClsid(ContextMenuHive hive, string clsid, bool blocked)
        {
            if (string.IsNullOrWhiteSpace(clsid))
            {
                return;
            }

            using (var baseKey = OpenBaseKey(hive))
            {
                if (blocked)
                {
                    using (var key = baseKey.CreateSubKey(BlockedSubKey, true))
                    {
                        key?.SetValue(clsid, string.Empty, RegistryValueKind.String);
                    }
                }
                else
                {
                    using (var key = baseKey.OpenSubKey(BlockedSubKey, true))
                    {
                        key?.DeleteValue(clsid, false);
                    }
                }
            }
        }

        public static string ToggleHandlerFolder(string subKeyPath, bool enable)
        {
            if (string.IsNullOrWhiteSpace(subKeyPath))
            {
                return subKeyPath;
            }

            string from = enable ? "\\-ContextMenuHandlers\\" : "\\ContextMenuHandlers\\";
            string to = enable ? "\\ContextMenuHandlers\\" : "\\-ContextMenuHandlers\\";
            int idx = subKeyPath.IndexOf(from, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                return subKeyPath.Substring(0, idx) + to + subKeyPath.Substring(idx + from.Length);
            }
            return subKeyPath;
        }

        public static string ToggleShellNewFolder(string subKeyPath, bool enable)
        {
            if (string.IsNullOrWhiteSpace(subKeyPath))
            {
                return subKeyPath;
            }

            if (enable && subKeyPath.EndsWith("\\-ShellNew", StringComparison.OrdinalIgnoreCase))
            {
                return subKeyPath.Substring(0, subKeyPath.Length - "\\-ShellNew".Length) + "\\ShellNew";
            }
            if (!enable && subKeyPath.EndsWith("\\ShellNew", StringComparison.OrdinalIgnoreCase))
            {
                return subKeyPath.Substring(0, subKeyPath.Length - "\\ShellNew".Length) + "\\-ShellNew";
            }
            return subKeyPath;
        }
    }
}
