using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace EarTrumpet.DataModel.ContextMenu
{
    public sealed class SoftwareAnalysisResult
    {
        public string SoftwareName { get; set; }
        public string ExePath { get; set; }
        public string MatchRootDirectory { get; set; }
        public List<ContextMenuEntry> MatchedEntries { get; set; } = new List<ContextMenuEntry>();
    }

    public sealed class ContextMenuSoftwareAnalyzer
    {
        public const string WindowsBuiltInGroupKey = "builtin:windows";
        public const string OrphanedGroupKey = "builtin:orphaned";
        public const string OtherGroupKey = "builtin:other";
        public const string CustomGroupKey = "builtin:tonelux-custom";

        private static readonly HashSet<string> CommonSubDirNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "bin", "app", "x64", "x86", "win64", "win32", "client", "program", "core",
            "binaries", "amd64", "tools", "tool", "mpc-hc", "mpc-hc64", "codecs",
            "plugins", "shellext", "shell", "extensions", "ext", "runtime", "resources",
            "utils", "lib", "root", "usr", "cmd", "mingw64", "git-bash"
        };

        private static readonly HashSet<string> BuiltInSystemExeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "explorer.exe", "notepad.exe", "mspaint.exe", "rundll32.exe", "cmd.exe",
            "powershell.exe", "powershell_ise.exe", "msiexec.exe", "regsvr32.exe",
            "control.exe", "cscript.exe", "wscript.exe", "colorcpl.exe", "sdclt.exe",
            "lpksetup.exe", "printui.exe", "infdefaultinstall.exe", "wordpad.exe",
            "wmplayer.exe", "iexplore.exe", "mmc.exe", "taskmgr.exe", "shell32.dll",
            "mstsc.exe", "mstsc"
        };

        private static readonly string[] BuiltInProgramSubFolders =
        {
            @"\Windows Photo Viewer",
            @"\Windows Defender",
            @"\Internet Explorer",
            @"\Windows Media Player",
            @"\WindowsPowerShell",
            @"\Common Files\Microsoft Shared\VSTO",
            @"\Common Files\System"
        };

        public Task<SoftwareAnalysisResult> AnalyzeAsync(
            string selectedFilePath,
            IEnumerable<ContextMenuEntry> baseEntries,
            CancellationToken ct)
        {
            return Task.Run(() => AnalyzeInternal(selectedFilePath, baseEntries, ct), ct);
        }

        private SoftwareAnalysisResult AnalyzeInternal(
            string selectedFilePath,
            IEnumerable<ContextMenuEntry> baseEntries,
            CancellationToken ct)
        {
            string resolvedExe = ResolveTargetExecutable(selectedFilePath);
            string softwareName = ResolveFileDisplayName(resolvedExe, null) ?? Path.GetFileNameWithoutExtension(resolvedExe);
            if (string.IsNullOrWhiteSpace(softwareName))
            {
                softwareName = "未知软件";
            }

            string matchRoot = ResolveSafeInstallRoot(resolvedExe);
            string exeFileName = Path.GetFileName(resolvedExe);

            var matched = new List<ContextMenuEntry>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (baseEntries != null)
            {
                foreach (var entry in baseEntries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry == null)
                    {
                        continue;
                    }

                    if (DoesEntryMatchSoftware(entry, resolvedExe, exeFileName, matchRoot))
                    {
                        if (seenIds.Add(entry.Id))
                        {
                            matched.Add(entry);
                        }
                    }
                }
            }

            return new SoftwareAnalysisResult
            {
                SoftwareName = softwareName,
                ExePath = resolvedExe,
                MatchRootDirectory = matchRoot,
                MatchedEntries = matched
                    .OrderBy(e => e.IsEnabled ? 0 : 1)
                    .ThenBy(e => e.Category)
                    .ThenBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                    .ToList()
            };
        }

        public static void AssignSoftwareGroups(IEnumerable<ContextMenuEntry> entries)
        {
            if (entries == null)
            {
                return;
            }

            var entryList = entries.Where(e => e != null).ToList();
            if (entryList.Count == 0)
            {
                return;
            }

            var versionNameCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var extProgramCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var lnkTargetCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var dirGroupCandidates = new Dictionary<string, List<Tuple<ContextMenuEntry, string>>>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in entryList)
            {
                AssignInitialGroup(entry, versionNameCache, extProgramCache, lnkTargetCache, dirGroupCandidates);
            }

            // 统一规范同一安装根目录组的软件名称，避免套件工具拆成不一致名称
            foreach (var kv in dirGroupCandidates)
            {
                string groupKey = kv.Key;
                var items = kv.Value;
                if (items.Count == 0)
                {
                    continue;
                }

                string rootDir = items[0].Item1.SoftwareGroupSubtitle;
                string rootLeafName = !string.IsNullOrWhiteSpace(rootDir) ? Path.GetFileName(rootDir.TrimEnd('\\')) : null;

                var distinctExeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var productNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var tuple in items)
                {
                    string leafExe = Path.GetFileName(tuple.Item2);
                    if (!string.IsNullOrWhiteSpace(leafExe) &&
                        leafExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        distinctExeNames.Add(leafExe);
                    }

                    string prod = ResolveFileDisplayName(tuple.Item2, versionNameCache);
                    if (!string.IsNullOrWhiteSpace(prod) && !IsGenericWindowsProductName(prod))
                    {
                        productNames.Add(prod);
                    }
                }

                string chosenName;
                if (distinctExeNames.Count > 1 && !string.IsNullOrWhiteSpace(rootLeafName))
                {
                    chosenName = rootLeafName;
                }
                else if (productNames.Count == 1)
                {
                    string singleProd = productNames.First();
                    chosenName = singleProd.Length <= 42 ? singleProd : (!string.IsNullOrWhiteSpace(rootLeafName) ? rootLeafName : singleProd);
                }
                else if (!string.IsNullOrWhiteSpace(rootLeafName))
                {
                    chosenName = rootLeafName;
                }
                else if (productNames.Count > 1)
                {
                    chosenName = productNames.First();
                }
                else
                {
                    chosenName = Path.GetFileNameWithoutExtension(items[0].Item2) ?? items[0].Item1.DisplayName;
                }

                string iconCandidate = items
                    .Select(t => t.Item1.IconLocation)
                    .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))
                    ?? items.Select(t => t.Item2).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

                foreach (var tuple in items)
                {
                    tuple.Item1.SoftwareGroupKey = groupKey;
                    tuple.Item1.SoftwareGroupName = chosenName;
                    tuple.Item1.SoftwareGroupIconLocation = iconCandidate;
                    tuple.Item1.IsSystemBuiltInGroup = false;
                }
            }
        }

        private static void AssignInitialGroup(
            ContextMenuEntry entry,
            Dictionary<string, string> versionNameCache,
            Dictionary<string, string> extProgramCache,
            Dictionary<string, string> lnkTargetCache,
            Dictionary<string, List<Tuple<ContextMenuEntry, string>>> dirGroupCandidates)
        {
            if (entry.RegistrySubKeyPath != null &&
                entry.RegistrySubKeyPath.IndexOf(@"\shell\" + CustomContextMenuService.CustomVerbPrefix, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                entry.SoftwareGroupKey = CustomGroupKey;
                entry.SoftwareGroupName = "ToneLux 自定义右键菜单";
                entry.SoftwareGroupSubtitle = "由 ToneLux 创建的自定义右键菜单项";
                entry.SoftwareGroupIconLocation = entry.IconLocation ?? entry.FilePath;
                entry.IsSystemBuiltInGroup = false;
                return;
            }

            if (entry.Kind == ContextMenuEntryKind.Win11PackagedCom)
            {
                string appName = ExtractModernAppGroupName(entry.DisplayName);
                entry.SoftwareGroupKey = "uwp:" + appName.ToLowerInvariant();
                entry.SoftwareGroupName = appName;
                entry.SoftwareGroupSubtitle = "Windows 11 现代应用扩展";
                entry.SoftwareGroupIconLocation = entry.IconLocation ?? entry.FilePath;
                entry.IsSystemBuiltInGroup = false;
                return;
            }

            string effectivePath = ResolveEffectiveFilePath(entry, extProgramCache, lnkTargetCache);

            if (!string.IsNullOrWhiteSpace(effectivePath))
            {
                if (IsSystemBuiltInPath(effectivePath))
                {
                    AssignBuiltInGroup(entry, WindowsBuiltInGroupKey, "Windows 系统内置", "Windows 系统自带菜单与内置工具");
                    return;
                }

                string prodName = ResolveFileDisplayName(effectivePath, versionNameCache);
                if (IsGenericWindowsProductName(prodName))
                {
                    AssignBuiltInGroup(entry, WindowsBuiltInGroupKey, "Windows 系统内置", "Windows 系统自带菜单与内置工具");
                    return;
                }

                string root = ResolveSafeInstallRoot(effectivePath);
                if (!string.IsNullOrWhiteSpace(root))
                {
                    string dirKey = "dir:" + root.ToLowerInvariant();
                    entry.SoftwareGroupKey = dirKey;
                    entry.SoftwareGroupSubtitle = root;
                    entry.IsSystemBuiltInGroup = false;

                    if (!dirGroupCandidates.TryGetValue(dirKey, out var bucket))
                    {
                        bucket = new List<Tuple<ContextMenuEntry, string>>();
                        dirGroupCandidates[dirKey] = bucket;
                    }
                    bucket.Add(Tuple.Create(entry, effectivePath));
                    return;
                }

                string appTitle = !string.IsNullOrWhiteSpace(prodName)
                    ? prodName
                    : Path.GetFileNameWithoutExtension(effectivePath);
                if (!string.IsNullOrWhiteSpace(appTitle))
                {
                    entry.SoftwareGroupKey = "app:" + appTitle.ToLowerInvariant();
                    entry.SoftwareGroupName = appTitle;
                    entry.SoftwareGroupSubtitle = Path.GetDirectoryName(effectivePath) ?? effectivePath;
                    entry.SoftwareGroupIconLocation = entry.IconLocation ?? effectivePath;
                    entry.IsSystemBuiltInGroup = false;
                    return;
                }
            }

            if (entry.IsOrphaned)
            {
                AssignBuiltInGroup(entry, OrphanedGroupKey, "已卸载软件 / 失效残留", "关联组件或程序已缺失的右键菜单项");
                return;
            }

            if (entry.Kind == ContextMenuEntryKind.SendTo && !string.IsNullOrWhiteSpace(entry.FilePath))
            {
                string ext = Path.GetExtension(entry.FilePath);
                if (!string.IsNullOrEmpty(ext) &&
                    !ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    AssignBuiltInGroup(entry, WindowsBuiltInGroupKey, "Windows 系统内置", "Windows 系统自带菜单与内置工具");
                    return;
                }
            }

            AssignBuiltInGroup(entry, OtherGroupKey, "其他 / 系统扩展", "未绑定到特定安装目录的系统或第三方扩展");
        }

        private static void AssignBuiltInGroup(ContextMenuEntry entry, string key, string name, string subtitle)
        {
            entry.SoftwareGroupKey = key;
            entry.SoftwareGroupName = name;
            entry.SoftwareGroupSubtitle = subtitle;
            entry.SoftwareGroupIconLocation = entry.IconLocation ?? entry.FilePath;
            entry.IsSystemBuiltInGroup = true;
        }

        private static string ExtractModernAppGroupName(string displayName)
        {
            if (string.IsNullOrWhiteSpace(displayName))
            {
                return "Win11 现代应用";
            }

            int sep = displayName.IndexOf(" · ", StringComparison.Ordinal);
            return sep > 0 ? displayName.Substring(0, sep).Trim() : displayName.Trim();
        }

        private static string ResolveEffectiveFilePath(
            ContextMenuEntry entry,
            Dictionary<string, string> extProgramCache,
            Dictionary<string, string> lnkTargetCache)
        {
            if (entry.Kind == ContextMenuEntryKind.SendTo && !string.IsNullOrWhiteSpace(entry.FilePath))
            {
                if (Path.GetExtension(entry.FilePath).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    if (!lnkTargetCache.TryGetValue(entry.FilePath, out string lnkTarget))
                    {
                        lnkTarget = ContextMenuNative.TryResolveShortcutTarget(entry.FilePath);
                        lnkTargetCache[entry.FilePath] = lnkTarget;
                    }
                    if (!string.IsNullOrWhiteSpace(lnkTarget))
                    {
                        return NormalizePath(lnkTarget);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(entry.FilePath))
            {
                string norm = NormalizePath(entry.FilePath);
                if (!string.IsNullOrWhiteSpace(norm))
                {
                    // 若为 SendTo 非 .lnk 特殊文件（如 .DeskLink/.MAPIMail），交给上层归入系统内置
                    if (entry.Kind == ContextMenuEntryKind.SendTo &&
                        !norm.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        return null;
                    }
                    return norm;
                }
            }

            string iconPath = StripIconIndex(entry.IconLocation);
            if (!string.IsNullOrWhiteSpace(iconPath))
            {
                string normIcon = NormalizePath(iconPath);
                if (!string.IsNullOrWhiteSpace(normIcon) && Path.IsPathRooted(normIcon))
                {
                    return normIcon;
                }
            }

            if (entry.Kind == ContextMenuEntryKind.ShellNew && !string.IsNullOrWhiteSpace(entry.FallbackExtension))
            {
                return ResolveExtensionDefaultProgram(entry.FallbackExtension, extProgramCache);
            }

            return null;
        }

        private static string ResolveExtensionDefaultProgram(string extName, Dictionary<string, string> cache)
        {
            if (string.IsNullOrWhiteSpace(extName))
            {
                return null;
            }

            if (cache.TryGetValue(extName, out string cached))
            {
                return cached;
            }

            string resolved = null;
            try
            {
                if (extName.Equals("Folder", StringComparison.OrdinalIgnoreCase))
                {
                    resolved = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                }
                else
                {
                    var view = ContextMenuRegistryHelper.View;
                    using (var hkcr = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, view))
                    using (var extKey = hkcr.OpenSubKey(extName, false))
                    {
                        string progId = extKey?.GetValue(string.Empty) as string;
                        if (!string.IsNullOrWhiteSpace(progId))
                        {
                            using (var cmdKey = hkcr.OpenSubKey(progId + @"\shell\open\command", false))
                            {
                                string cmd = cmdKey?.GetValue(string.Empty) as string;
                                string exe = ContextMenuRegistryHelper.ExtractFilePathFromCommand(cmd);
                                if (!string.IsNullOrWhiteSpace(exe))
                                {
                                    resolved = NormalizePath(exe);
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            cache[extName] = resolved;
            return resolved;
        }

        private static bool IsSystemBuiltInPath(string normalizedPath)
        {
            if (string.IsNullOrWhiteSpace(normalizedPath))
            {
                return false;
            }

            string fileName = Path.GetFileName(normalizedPath);
            if (!Path.IsPathRooted(normalizedPath))
            {
                return !string.IsNullOrEmpty(fileName) && BuiltInSystemExeNames.Contains(fileName);
            }

            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
            if (!string.IsNullOrEmpty(winDir) &&
                (normalizedPath.Equals(winDir, StringComparison.OrdinalIgnoreCase) ||
                 normalizedPath.StartsWith(winDir + "\\", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            foreach (string sub in BuiltInProgramSubFolders)
            {
                if (normalizedPath.IndexOf(sub + "\\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    normalizedPath.EndsWith(sub, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsGenericWindowsProductName(string productName)
        {
            if (string.IsNullOrWhiteSpace(productName))
            {
                return false;
            }

            return productName.IndexOf("Windows® Operating System", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   productName.IndexOf("Windows Operating System", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string ResolveTargetExecutable(string selectedFilePath)
        {
            if (string.IsNullOrWhiteSpace(selectedFilePath))
            {
                return string.Empty;
            }

            string trimmed = Environment.ExpandEnvironmentVariables(selectedFilePath.Trim().Trim('"'));
            if (Path.GetExtension(trimmed).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                string target = ContextMenuNative.TryResolveShortcutTarget(trimmed);
                if (!string.IsNullOrWhiteSpace(target))
                {
                    return Environment.ExpandEnvironmentVariables(target.Trim().Trim('"'));
                }
            }
            return trimmed;
        }

        private static string ResolveFileDisplayName(string filePath, Dictionary<string, string> cache)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return null;
            }

            if (cache != null && cache.TryGetValue(filePath, out string cached))
            {
                return cached;
            }

            string result = null;
            try
            {
                if (File.Exists(filePath))
                {
                    var info = FileVersionInfo.GetVersionInfo(filePath);
                    if (!string.IsNullOrWhiteSpace(info.ProductName))
                    {
                        result = info.ProductName.Trim();
                    }
                    else if (!string.IsNullOrWhiteSpace(info.FileDescription))
                    {
                        result = info.FileDescription.Trim();
                    }
                }
            }
            catch
            {
            }

            if (cache != null)
            {
                cache[filePath] = result;
            }
            return result;
        }

        public static string ResolveSafeInstallRoot(string exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath))
            {
                return null;
            }

            try
            {
                if (!Path.IsPathRooted(exePath))
                {
                    return null;
                }

                string dir = Path.GetDirectoryName(Path.GetFullPath(exePath));
                if (string.IsNullOrWhiteSpace(dir) || IsGenericContainerDirectory(dir))
                {
                    return null;
                }

                string current = dir.TrimEnd('\\');
                for (int depth = 0; depth < 2; depth++)
                {
                    string leaf = Path.GetFileName(current);
                    if (string.IsNullOrEmpty(leaf))
                    {
                        break;
                    }

                    bool shouldAscend = CommonSubDirNames.Contains(leaf) ||
                                        LooksLikeVersionFolder(leaf) ||
                                        LooksLikeOfficeVersionFolder(leaf);
                    if (!shouldAscend)
                    {
                        break;
                    }

                    string parent = Path.GetDirectoryName(current);
                    if (string.IsNullOrWhiteSpace(parent) || IsGenericContainerDirectory(parent))
                    {
                        break;
                    }

                    current = parent.TrimEnd('\\');
                }

                return current;
            }
            catch
            {
                return null;
            }
        }

        private static bool LooksLikeOfficeVersionFolder(string name)
        {
            if (string.IsNullOrEmpty(name) || !name.StartsWith("Office", StringComparison.OrdinalIgnoreCase) || name.Length <= 6)
            {
                return false;
            }

            for (int i = 6; i < name.Length; i++)
            {
                if (!char.IsDigit(name[i]))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool LooksLikeVersionFolder(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            int digits = 0;
            int dots = 0;
            foreach (char c in name)
            {
                if (char.IsDigit(c)) digits++;
                else if (c == '.') dots++;
                else if (c != 'v' && c != 'V') return false;
            }
            return digits > 0 && dots > 0;
        }

        private static bool IsGenericContainerDirectory(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                return true;
            }

            string normalized = dir.TrimEnd('\\');
            if (normalized.Length <= 3) // 盘符根目录如 C:
            {
                return true;
            }

            var genericRoots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                Environment.GetFolderPath(Environment.SpecialFolder.SystemX86),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
                Path.GetTempPath().TrimEnd('\\')
            };

            foreach (string g in genericRoots)
            {
                if (!string.IsNullOrWhiteSpace(g) &&
                    normalized.Equals(g.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            string leaf = Path.GetFileName(normalized);
            return leaf.Equals("Downloads", StringComparison.OrdinalIgnoreCase) ||
                   leaf.Equals("Temp", StringComparison.OrdinalIgnoreCase);
        }

        private static bool DoesEntryMatchSoftware(
            ContextMenuEntry entry,
            string exePath,
            string exeFileName,
            string matchRoot)
        {
            if (MatchesPath(entry.FilePath, exePath, exeFileName, matchRoot))
            {
                return true;
            }

            string iconPath = StripIconIndex(entry.IconLocation);
            if (MatchesPath(iconPath, exePath, exeFileName, matchRoot))
            {
                return true;
            }

            if (entry.Kind == ContextMenuEntryKind.SendTo &&
                !string.IsNullOrWhiteSpace(entry.FilePath) &&
                Path.GetExtension(entry.FilePath).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                string lnkTarget = ContextMenuNative.TryResolveShortcutTarget(entry.FilePath);
                if (MatchesPath(lnkTarget, exePath, exeFileName, matchRoot))
                {
                    return true;
                }
            }

            if (entry.Kind == ContextMenuEntryKind.Win11PackagedCom &&
                !string.IsNullOrWhiteSpace(entry.FilePath) &&
                !string.IsNullOrWhiteSpace(exePath))
            {
                string normEntry = NormalizePath(entry.FilePath);
                string normExe = NormalizePath(exePath);
                if (!string.IsNullOrEmpty(normEntry) &&
                    (normExe.StartsWith(normEntry + "\\", StringComparison.OrdinalIgnoreCase) ||
                     normEntry.StartsWith(Path.GetDirectoryName(normExe) + "\\", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool MatchesPath(string candidatePath, string exePath, string exeFileName, string matchRoot)
        {
            if (string.IsNullOrWhiteSpace(candidatePath))
            {
                return false;
            }

            string normCandidate = NormalizePath(candidatePath);
            string normExe = NormalizePath(exePath);
            if (string.IsNullOrEmpty(normCandidate))
            {
                return false;
            }

            if (!string.IsNullOrEmpty(normExe) &&
                normCandidate.Equals(normExe, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (IsSameSystemFile(normCandidate, normExe))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(exeFileName) &&
                Path.GetFileName(normCandidate).Equals(exeFileName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(matchRoot) &&
                (normCandidate.Equals(matchRoot, StringComparison.OrdinalIgnoreCase) ||
                 normCandidate.StartsWith(matchRoot + "\\", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            return false;
        }

        private static bool IsSameSystemFile(string pathA, string pathB)
        {
            if (string.IsNullOrEmpty(pathA) || string.IsNullOrEmpty(pathB))
            {
                return false;
            }

            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string sys32 = Path.Combine(winDir, "System32");
            string sysNative = Path.Combine(winDir, "Sysnative");

            string normA = pathA.StartsWith(sysNative + "\\", StringComparison.OrdinalIgnoreCase)
                ? sys32 + pathA.Substring(sysNative.Length)
                : pathA;
            string normB = pathB.StartsWith(sysNative + "\\", StringComparison.OrdinalIgnoreCase)
                ? sys32 + pathB.Substring(sysNative.Length)
                : pathB;

            return normA.Equals(normB, StringComparison.OrdinalIgnoreCase);
        }

        private static string StripIconIndex(string iconLocation)
        {
            if (string.IsNullOrWhiteSpace(iconLocation))
            {
                return null;
            }

            string trimmed = iconLocation.Trim().Trim('"');
            int comma = trimmed.LastIndexOf(',');
            if (comma > 0 && int.TryParse(trimmed.Substring(comma + 1).Trim(), out _))
            {
                return trimmed.Substring(0, comma).Trim().Trim('"');
            }
            return trimmed;
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            try
            {
                string trimmed = path.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(trimmed) ||
                    trimmed.StartsWith("%1", StringComparison.Ordinal) ||
                    trimmed.StartsWith("%L", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("%*", StringComparison.Ordinal))
                {
                    return null;
                }

                string expanded = Environment.ExpandEnvironmentVariables(trimmed);
                return expanded.TrimEnd('\\');
            }
            catch
            {
                return path.Trim().Trim('"');
            }
        }
    }
}
