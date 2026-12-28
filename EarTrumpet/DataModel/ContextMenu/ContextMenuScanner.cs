using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace EarTrumpet.DataModel.ContextMenu
{
    public sealed class ContextMenuScanner
    {
        private static readonly string[] ShellNewEffectiveValues =
        {
            "NullFile", "Data", "FileName", "Directory", "Command"
        };

        private sealed class ClassicSceneDef
        {
            public string ClassPath;
            public string SceneLabel;
            public ContextMenuCategory Category;
        }

        private static readonly ClassicSceneDef[] ClassicScenes =
        {
            new ClassicSceneDef { ClassPath = "*", SceneLabel = "文件 (*)", Category = ContextMenuCategory.File },
            new ClassicSceneDef { ClassPath = "Directory", SceneLabel = "目录 (Directory)", Category = ContextMenuCategory.Folder },
            new ClassicSceneDef { ClassPath = "Folder", SceneLabel = "文件夹 (Folder)", Category = ContextMenuCategory.Folder },
            new ClassicSceneDef { ClassPath = @"Directory\Background", SceneLabel = "目录空白处", Category = ContextMenuCategory.Background },
            new ClassicSceneDef { ClassPath = "DesktopBackground", SceneLabel = "桌面空白处", Category = ContextMenuCategory.Background },
            new ClassicSceneDef { ClassPath = "Drive", SceneLabel = "磁盘分区", Category = ContextMenuCategory.DriveAndAll },
            new ClassicSceneDef { ClassPath = "AllFilesystemObjects", SceneLabel = "所有对象", Category = ContextMenuCategory.DriveAndAll }
        };

        public Task<List<ContextMenuEntry>> ScanAllAsync(CancellationToken ct)
        {
            return Task.Run(() => ScanAllInternal(ct), ct);
        }

        private static readonly HashSet<string> ReservedClassKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "*", "Directory", "Folder", "DesktopBackground", "Drive", "AllFilesystemObjects",
            "Applications", "CLSID", "Interface", "TypeLib", "PackagedCom",
            "SystemFileAssociations", "Local Settings", "AppID", "Component Categories",
            "DirectShow", "MediaType", "MIME", "PROTOCOLS", "Unknown"
        };

        private static readonly HashSet<string> SfaExcludedVerbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "open", "printto"
        };

        private static readonly HashSet<string> ProgIdExcludedVerbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "open", "print", "printto", "edit", "play", "preview", "runas", "runasuser",
            "find", "explore", "opennewprocess", "opennewwindow", "openas", "properties"
        };

        private sealed class AggregatedEntryBucket
        {
            public ContextMenuEntry Primary;
            public string RawKeyName;
            public string KindLabel;
            public bool AnyEnabled;
            public readonly List<string> AllPaths = new List<string>();
            public readonly HashSet<string> PathSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> TargetSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        private List<ContextMenuEntry> ScanAllInternal(CancellationToken ct)
        {
            var results = new List<ContextMenuEntry>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var hkcuBlocked = ContextMenuRegistryHelper.ReadBlockedClsids(ContextMenuHive.CurrentUser);
            var hklmBlocked = ContextMenuRegistryHelper.ReadBlockedClsids(ContextMenuHive.LocalMachine);

            var fileTypeBuckets = new Dictionary<string, AggregatedEntryBucket>(StringComparer.OrdinalIgnoreCase);
            var shellNewCandidatesByHive = new Dictionary<ContextMenuHive, List<string>>();

            ContextMenuNative.BeginScanCache();
            ContextMenuRegistryHelper.BeginScanCache();
            try
            {
                ScanWin11PackagedCom(results, seenIds, hkcuBlocked, hklmBlocked, ct);
                ScanClassicScenes(results, seenIds, hkcuBlocked, hklmBlocked, ct);
                ScanSystemFileAssociations(results, seenIds, hkcuBlocked, hklmBlocked, fileTypeBuckets, ct);
                ScanProgIdCustomMenus(results, seenIds, hkcuBlocked, hklmBlocked, fileTypeBuckets, shellNewCandidatesByHive, ct);
                FlushAggregatedBuckets(fileTypeBuckets, results, seenIds);
                ScanShellNew(results, seenIds, shellNewCandidatesByHive, ct);
                ScanSendTo(results, seenIds, ct);
                ScanOpenWith(results, seenIds, ct);

                ContextMenuSoftwareAnalyzer.AssignSoftwareGroups(results);
            }
            finally
            {
                ContextMenuRegistryHelper.EndScanCache();
                ContextMenuNative.EndScanCache();
            }

            return results
                .OrderBy(e => e.Category)
                .ThenBy(e => e.IsEnabled ? 0 : 1)
                .ThenBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        private static void AddUnique(List<ContextMenuEntry> list, HashSet<string> seenIds, ContextMenuEntry entry)
        {
            if (entry == null || string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(entry.DisplayName))
            {
                return;
            }

            if (seenIds.Add(entry.Id))
            {
                list.Add(entry);
            }
        }

        private static void ScanWin11PackagedCom(
            List<ContextMenuEntry> results,
            HashSet<string> seenIds,
            HashSet<string> hkcuBlocked,
            HashSet<string> hklmBlocked,
            CancellationToken ct)
        {
            foreach (ContextMenuHive hive in new[] { ContextMenuHive.LocalMachine, ContextMenuHive.CurrentUser })
            {
                try
                {
                    string pkgRootPath = ContextMenuRegistryHelper.GetClassesPrefix(hive) + @"\PackagedCom\Package";
                    using (var baseKey = ContextMenuRegistryHelper.OpenBaseKey(hive))
                    using (var pkgRoot = baseKey.OpenSubKey(pkgRootPath, false))
                    {
                        if (pkgRoot == null)
                        {
                            continue;
                        }

                        foreach (string pkgFullName in pkgRoot.GetSubKeyNames())
                        {
                            ct.ThrowIfCancellationRequested();
                            try
                            {
                                using (var classKey = pkgRoot.OpenSubKey(pkgFullName + @"\Class", false))
                                {
                                    if (classKey == null || classKey.SubKeyCount == 0)
                                    {
                                        continue;
                                    }

                                    var dllMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                                    foreach (string clsidName in classKey.GetSubKeyNames())
                                    {
                                        if (Guid.TryParse(clsidName, out Guid parsedGuid))
                                        {
                                            using (var cKey = classKey.OpenSubKey(clsidName, false))
                                            {
                                                string dll = cKey?.GetValue("DllPath") as string;
                                                if (!string.IsNullOrWhiteSpace(dll))
                                                {
                                                    dllMap[parsedGuid.ToString("B")] = dll;
                                                }
                                            }
                                        }
                                    }

                                    if (dllMap.Count == 0)
                                    {
                                        continue;
                                    }

                                    string installPath = ContextMenuNative.TryGetPackageInstallPath(pkgFullName);
                                    if (string.IsNullOrEmpty(installPath))
                                    {
                                        continue;
                                    }

                                    string manifestPath = Path.Combine(installPath, "AppxManifest.xml");
                                    if (!File.Exists(manifestPath))
                                    {
                                        continue;
                                    }

                                    ParseAppxManifestContextMenus(
                                        hive,
                                        pkgFullName,
                                        installPath,
                                        manifestPath,
                                        dllMap,
                                        hkcuBlocked,
                                        hklmBlocked,
                                        results,
                                        seenIds);
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch
                            {
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                }
            }
        }

        private sealed class AppxVerbGroup
        {
            public string Clsid;
            public string VerbId;
            public readonly List<string> Types = new List<string>();
            public readonly HashSet<string> TypeSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        private static string CombineKeywords(params string[] parts)
        {
            if (parts == null || parts.Length == 0)
            {
                return string.Empty;
            }

            var sb = new System.Text.StringBuilder();
            foreach (string raw in parts)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                string trimmed = raw.Trim();
                if (trimmed.StartsWith("@", StringComparison.Ordinal))
                {
                    continue;
                }

                if (sb.Length == 0)
                {
                    sb.Append(trimmed);
                }
                else if (sb.ToString().IndexOf(trimmed, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    sb.Append(' ').Append(trimmed);
                }
            }
            return sb.ToString();
        }

        private static string GetRawShellDisplayNameForSearch(RegistryKey itemKey)
        {
            if (itemKey == null)
            {
                return null;
            }

            string muiVerb = ContextMenuNative.ResolveIndirectString(itemKey.GetValue("MUIVerb") as string);
            if (!string.IsNullOrWhiteSpace(muiVerb) && !muiVerb.StartsWith("@", StringComparison.Ordinal))
            {
                return muiVerb;
            }

            string defVal = ContextMenuNative.ResolveIndirectString(itemKey.GetValue(string.Empty) as string);
            if (!string.IsNullOrWhiteSpace(defVal) && !defVal.StartsWith("@", StringComparison.Ordinal))
            {
                return defVal;
            }

            return null;
        }

        private static void ParseAppxManifestContextMenus(
            ContextMenuHive sourceHive,
            string pkgFullName,
            string installPath,
            string manifestPath,
            Dictionary<string, string> dllMap,
            HashSet<string> hkcuBlocked,
            HashSet<string> hklmBlocked,
            List<ContextMenuEntry> results,
            HashSet<string> seenIds)
        {
            var doc = new XmlDocument();
            doc.Load(manifestPath);

            var verbNodes = doc.SelectNodes("//*[local-name()='FileExplorerContextMenus']//*[local-name()='Verb']");
            if (verbNodes == null || verbNodes.Count == 0)
            {
                return;
            }

            string appDisplayName = ResolveManifestDisplayName(doc, pkgFullName);
            string appLogoPath = ResolveManifestLogo(doc, installPath);

            var verbGroups = new Dictionary<string, AppxVerbGroup>(StringComparer.OrdinalIgnoreCase);
            var orderedGroups = new List<AppxVerbGroup>();
            foreach (XmlNode node in verbNodes)
            {
                string rawClsid = node.Attributes?["Clsid"]?.Value;
                if (!Guid.TryParse(rawClsid, out Guid guid))
                {
                    continue;
                }

                string clsid = guid.ToString("B").ToUpperInvariant();
                string type = node.ParentNode?.Attributes?["Type"]?.Value ?? "*";
                string verbId = node.Attributes?["Id"]?.Value ?? string.Empty;

                if (!verbGroups.TryGetValue(clsid, out AppxVerbGroup group))
                {
                    group = new AppxVerbGroup
                    {
                        Clsid = clsid,
                        VerbId = verbId
                    };
                    verbGroups[clsid] = group;
                    orderedGroups.Add(group);
                }
                else if (string.IsNullOrWhiteSpace(group.VerbId) && !string.IsNullOrWhiteSpace(verbId))
                {
                    group.VerbId = verbId;
                }

                if (!string.IsNullOrWhiteSpace(type) && group.TypeSet.Add(type))
                {
                    group.Types.Add(type);
                }
            }

            foreach (var v in orderedGroups)
            {
                string clsid = v.Clsid;
                string verbId = v.VerbId;
                var targets = v.Types
                    .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                bool hasKnown = ContextMenuRegistryHelper.TryGetKnownShellExDisplayNameAndAliases(
                    clsid,
                    out string knownName,
                    out string knownAliases);

                string title;
                if (hasKnown && !string.IsNullOrWhiteSpace(knownName))
                {
                    title = knownName;
                }
                else
                {
                    title = !string.IsNullOrWhiteSpace(appDisplayName) ? appDisplayName : pkgFullName;
                    if (orderedGroups.Count > 1 && !string.IsNullOrWhiteSpace(verbId))
                    {
                        title = title + " · " + verbId;
                    }
                }

                string subTitle;
                if (targets.Count <= 1)
                {
                    string singleType = targets.Count == 1 ? targets[0] : "*";
                    subTitle = "Win11 现代菜单 · 作用范围: " + singleType + (string.IsNullOrWhiteSpace(verbId) ? string.Empty : " · " + verbId);
                }
                else
                {
                    string preview = string.Join(", ", targets.Take(4));
                    string suffix = targets.Count > 4 ? " 等" : string.Empty;
                    subTitle = $"Win11 现代菜单 · 覆盖 {targets.Count} 种格式 ({preview}{suffix})" + (string.IsNullOrWhiteSpace(verbId) ? string.Empty : " · " + verbId);
                }

                bool blockedInHklm = hklmBlocked.Contains(clsid);
                bool blockedInHkcu = hkcuBlocked.Contains(clsid);
                bool isEnabled = !blockedInHklm && !blockedInHkcu;

                dllMap.TryGetValue(clsid, out string relDll);
                string fullDllPath = !string.IsNullOrEmpty(relDll)
                    ? Path.Combine(installPath, relDll)
                    : installPath;

                ContextMenuHive controlHive = blockedInHklm ? ContextMenuHive.LocalMachine : ContextMenuHive.CurrentUser;
                string regSubKey = ContextMenuRegistryHelper.GetClassesPrefix(sourceHive) + @"\PackagedCom\Package\" + pkgFullName + @"\Class\" + clsid;

                AddUnique(results, seenIds, new ContextMenuEntry
                {
                    Id = "Win11|" + clsid,
                    DisplayName = title,
                    SubTitle = subTitle,
                    Category = ContextMenuCategory.Win11Modern,
                    Kind = ContextMenuEntryKind.Win11PackagedCom,
                    Hive = controlHive,
                    RegistrySubKeyPath = ContextMenuRegistryHelper.BlockedSubKey,
                    FullRegistryPath = ContextMenuRegistryHelper.BuildFullRegistryPath(sourceHive, regSubKey),
                    Clsid = clsid,
                    FilePath = File.Exists(fullDllPath) ? fullDllPath : installPath,
                    IconLocation = appLogoPath,
                    IsEnabled = isEnabled,
                    IsProtected = false,
                    RequiresAdmin = blockedInHklm,
                    RequiresExplorerRestart = true,
                    AssociatedTargets = targets,
                    SearchKeywords = CombineKeywords(knownAliases, appDisplayName, verbId, pkgFullName)
                });
            }
        }

        private static string ResolveManifestDisplayName(XmlDocument doc, string pkgFullName)
        {
            var visualNodes = doc.SelectNodes("//*[local-name()='VisualElements']");
            if (visualNodes != null)
            {
                foreach (XmlNode vn in visualNodes)
                {
                    string raw = vn.Attributes?["DisplayName"]?.Value;
                    if (string.IsNullOrWhiteSpace(raw))
                    {
                        continue;
                    }

                    if (raw.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
                    {
                        string resolved = ContextMenuNative.ResolvePackageResource(pkgFullName, raw);
                        if (!string.IsNullOrWhiteSpace(resolved))
                        {
                            return resolved;
                        }
                    }
                    else
                    {
                        return raw;
                    }
                }
            }

            var propName = doc.SelectSingleNode("//*[local-name()='Properties']/*[local-name()='DisplayName']");
            if (propName != null && !string.IsNullOrWhiteSpace(propName.InnerText))
            {
                string txt = propName.InnerText.Trim();
                if (txt.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
                {
                    string resolved = ContextMenuNative.ResolvePackageResource(pkgFullName, txt);
                    if (!string.IsNullOrWhiteSpace(resolved))
                    {
                        return resolved;
                    }
                }
                return txt;
            }

            int idx = pkgFullName.IndexOf('_');
            return idx > 0 ? pkgFullName.Substring(0, idx) : pkgFullName;
        }

        private static string ResolveManifestLogo(XmlDocument doc, string installPath)
        {
            var logoNode = doc.SelectSingleNode("//*[local-name()='Properties']/*[local-name()='Logo']");
            string relLogo = logoNode?.InnerText?.Trim();
            if (string.IsNullOrWhiteSpace(relLogo))
            {
                return null;
            }

            string candidate = Path.Combine(installPath, relLogo);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            string dir = Path.GetDirectoryName(candidate);
            string baseName = Path.GetFileNameWithoutExtension(candidate);
            string ext = Path.GetExtension(candidate);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                try
                {
                    var files = Directory.GetFiles(dir, baseName + "*" + ext);
                    string nonContrast = files.FirstOrDefault(f => f.IndexOf("contrast", StringComparison.OrdinalIgnoreCase) < 0);
                    return nonContrast ?? files.FirstOrDefault();
                }
                catch
                {
                }
            }

            return null;
        }

        private static void ScanClassicScenes(
            List<ContextMenuEntry> results,
            HashSet<string> seenIds,
            HashSet<string> hkcuBlocked,
            HashSet<string> hklmBlocked,
            CancellationToken ct)
        {
            foreach (ContextMenuHive hive in new[] { ContextMenuHive.CurrentUser, ContextMenuHive.LocalMachine })
            {
                string classesPrefix = ContextMenuRegistryHelper.GetClassesPrefix(hive);
                using (var baseKey = ContextMenuRegistryHelper.OpenBaseKey(hive))
                {
                    foreach (var scene in ClassicScenes)
                    {
                        ct.ThrowIfCancellationRequested();

                        string shellRelPath = classesPrefix + "\\" + scene.ClassPath + @"\shell";
                        ScanShellKey(baseKey, hive, shellRelPath, scene, results, seenIds, ct);

                        string shellExBase = classesPrefix + "\\" + scene.ClassPath + @"\shellex";
                        ScanShellExKey(baseKey, hive, shellExBase, "ContextMenuHandlers", true, scene, hkcuBlocked, hklmBlocked, results, seenIds, ct);
                        ScanShellExKey(baseKey, hive, shellExBase, "-ContextMenuHandlers", false, scene, hkcuBlocked, hklmBlocked, results, seenIds, ct);
                    }
                }
            }
        }

        private static void ScanShellKey(
            RegistryKey baseKey,
            ContextMenuHive hive,
            string shellRelPath,
            ClassicSceneDef scene,
            List<ContextMenuEntry> results,
            HashSet<string> seenIds,
            CancellationToken ct)
        {
            try
            {
                using (var shellKey = baseKey.OpenSubKey(shellRelPath, false))
                {
                    if (shellKey == null)
                    {
                        return;
                    }

                    foreach (string verbName in shellKey.GetSubKeyNames())
                    {
                        ct.ThrowIfCancellationRequested();
                        string itemRelPath = shellRelPath + "\\" + verbName;
                        try
                        {
                            using (var itemKey = shellKey.OpenSubKey(verbName, false))
                            {
                                if (itemKey == null)
                                {
                                    continue;
                                }

                                bool hasSubCommands = itemKey.GetValue("SubCommands") != null ||
                                                      !string.IsNullOrEmpty(itemKey.GetValue("ExtendedSubCommandsKey") as string);
                                string explorerCommandHandler = itemKey.GetValue("ExplorerCommandHandler") as string;
                                string activatableClassId = itemKey.GetValue("ActivatableClassId") as string;
                                string cmdText = null;
                                string delegateExecute = null;
                                using (var cmdKey = itemKey.OpenSubKey("command", false))
                                {
                                    cmdText = cmdKey?.GetValue(string.Empty) as string;
                                    delegateExecute = cmdKey?.GetValue("DelegateExecute") as string;
                                }

                                bool hasDelegateExecute = !string.IsNullOrEmpty(delegateExecute);
                                bool hasExplorerCommandHandler = !string.IsNullOrWhiteSpace(explorerCommandHandler);
                                bool hasActivatableClassId = !string.IsNullOrWhiteSpace(activatableClassId);

                                // 跳过既没有命令也没有子菜单/命令处理器的纯占位项
                                if (string.IsNullOrWhiteSpace(cmdText) &&
                                    !hasSubCommands &&
                                    !hasDelegateExecute &&
                                    !hasExplorerCommandHandler &&
                                    !hasActivatableClassId)
                                {
                                    continue;
                                }

                                string rawDisplayName = GetRawShellDisplayNameForSearch(itemKey);
                                string displayName = ContextMenuRegistryHelper.ResolveShellDisplayName(itemKey, verbName, hasSubCommands);
                                string iconLoc = itemKey.GetValue("Icon") as string;
                                string filePath = ContextMenuRegistryHelper.ExtractFilePathFromCommand(cmdText);

                                string entryClsid = null;
                                string echAliases = null;
                                if (hasExplorerCommandHandler && Guid.TryParse(explorerCommandHandler, out Guid echGuid))
                                {
                                    entryClsid = echGuid.ToString("B").ToUpperInvariant();
                                    ContextMenuRegistryHelper.ResolveClsidInfo(
                                        entryClsid,
                                        out string echName,
                                        out string echDll,
                                        out string echIcon,
                                        out echAliases);
                                    if (string.Equals(displayName, verbName, StringComparison.OrdinalIgnoreCase) &&
                                        !string.IsNullOrWhiteSpace(echName))
                                    {
                                        displayName = echName;
                                    }
                                    if (string.IsNullOrWhiteSpace(filePath))
                                    {
                                        filePath = echDll;
                                    }
                                    if (string.IsNullOrWhiteSpace(iconLoc))
                                    {
                                        iconLoc = echIcon;
                                    }
                                }

                                bool hiddenByVelocity = Convert.ToInt32(itemKey.GetValue("HideBasedOnVelocityId", 0)) == 0x639bc8;
                                bool legacyDisable = itemKey.GetValue("LegacyDisable") != null;
                                bool progOnly = itemKey.GetValue("ProgrammaticAccessOnly") != null;
                                bool isEnabled = !(hiddenByVelocity || legacyDisable || progOnly);

                                string classRel = scene.ClassPath + @"\shell\" + verbName;
                                bool isProtected = ContextMenuRegistryHelper.IsProtectedShellPath(classRel);

                                bool isOrphaned = false;
                                string orphanReason = null;
                                if (!isProtected && !hasSubCommands)
                                {
                                    if (!string.IsNullOrWhiteSpace(filePath))
                                    {
                                        if (!ContextMenuNative.FileOrCommandExists(filePath))
                                        {
                                            isOrphaned = true;
                                            orphanReason = "目标程序文件已不存在: " + filePath;
                                        }
                                        else
                                        {
                                            string rundllTarget = ContextMenuRegistryHelper.TryExtractRundll32TargetDll(cmdText);
                                            if (!string.IsNullOrWhiteSpace(rundllTarget) && !ContextMenuNative.FileOrCommandExists(rundllTarget))
                                            {
                                                isOrphaned = true;
                                                orphanReason = "目标 DLL 文件已不存在: " + rundllTarget;
                                            }
                                        }
                                    }
                                    else if (hasDelegateExecute && Guid.TryParse(delegateExecute, out Guid delGuid))
                                    {
                                        string formattedGuid = delGuid.ToString("B").ToUpperInvariant();
                                        if (!ContextMenuRegistryHelper.EvaluateClsidHealth(formattedGuid, out string clsidReason))
                                        {
                                            isOrphaned = true;
                                            orphanReason = clsidReason;
                                        }
                                    }
                                    else if (!string.IsNullOrWhiteSpace(entryClsid))
                                    {
                                        if (!ContextMenuRegistryHelper.EvaluateClsidHealth(entryClsid, out string clsidReason))
                                        {
                                            isOrphaned = true;
                                            orphanReason = clsidReason;
                                        }
                                    }
                                }

                                string keywords = CombineKeywords(
                                    ContextMenuRegistryHelper.GetShellVerbSearchAliases(verbName, rawDisplayName, filePath),
                                    echAliases,
                                    activatableClassId);

                                AddUnique(results, seenIds, new ContextMenuEntry
                                {
                                    Id = "Shell|" + hive + "|" + itemRelPath,
                                    DisplayName = displayName,
                                    SubTitle = scene.SceneLabel + " · 静态命令 (" + verbName + ")",
                                    Category = scene.Category,
                                    Kind = ContextMenuEntryKind.ClassicShell,
                                    Hive = hive,
                                    RegistrySubKeyPath = itemRelPath,
                                    FullRegistryPath = ContextMenuRegistryHelper.BuildFullRegistryPath(hive, itemRelPath),
                                    Clsid = entryClsid,
                                    FilePath = filePath,
                                    IconLocation = !string.IsNullOrWhiteSpace(iconLoc) ? iconLoc : filePath,
                                    IsEnabled = isEnabled,
                                    IsProtected = isProtected,
                                    RequiresAdmin = hive == ContextMenuHive.LocalMachine,
                                    RequiresExplorerRestart = false,
                                    IsSubMenu = hasSubCommands,
                                    IsOrphaned = isOrphaned,
                                    OrphanReason = orphanReason,
                                    SearchKeywords = keywords
                                });
                            }
                        }
                        catch
                        {
                        }
                    }
                }
            }
            catch
            {
            }
        }

        private static void ScanShellExKey(
            RegistryKey baseKey,
            ContextMenuHive hive,
            string shellExBase,
            string folderName,
            bool folderEnabled,
            ClassicSceneDef scene,
            HashSet<string> hkcuBlocked,
            HashSet<string> hklmBlocked,
            List<ContextMenuEntry> results,
            HashSet<string> seenIds,
            CancellationToken ct)
        {
            string cmhPath = shellExBase + "\\" + folderName;
            try
            {
                using (var cmhKey = baseKey.OpenSubKey(cmhPath, false))
                {
                    if (cmhKey == null)
                    {
                        return;
                    }

                    foreach (string keyName in cmhKey.GetSubKeyNames())
                    {
                        ct.ThrowIfCancellationRequested();
                        string itemRelPath = cmhPath + "\\" + keyName;
                        try
                        {
                            using (var itemKey = cmhKey.OpenSubKey(keyName, false))
                            {
                                if (itemKey == null)
                                {
                                    continue;
                                }

                                string rawDefault = itemKey.GetValue(string.Empty) as string;
                                string clsid = null;
                                if (Guid.TryParse(rawDefault, out Guid g1))
                                {
                                    clsid = g1.ToString("B").ToUpperInvariant();
                                }
                                else if (Guid.TryParse(keyName, out Guid g2))
                                {
                                    clsid = g2.ToString("B").ToUpperInvariant();
                                }

                                if (string.IsNullOrEmpty(clsid))
                                {
                                    continue;
                                }

                                ContextMenuRegistryHelper.ResolveClsidInfo(clsid, out string clsidName, out string dllPath, out string iconLoc, out string searchAliases);
                                string displayName = !string.IsNullOrWhiteSpace(clsidName)
                                    ? clsidName
                                    : (keyName.Equals(clsid, StringComparison.OrdinalIgnoreCase) ? clsid : keyName);

                                bool blocked = hkcuBlocked.Contains(clsid) || hklmBlocked.Contains(clsid);
                                bool isEnabled = folderEnabled && !blocked;
                                bool isHealthy = ContextMenuRegistryHelper.EvaluateClsidHealth(clsid, out string healthReason);

                                AddUnique(results, seenIds, new ContextMenuEntry
                                {
                                    Id = "ShellEx|" + hive + "|" + scene.ClassPath + "|" + keyName,
                                    DisplayName = displayName,
                                    SubTitle = scene.SceneLabel + " · COM 扩展 (" + keyName + ")",
                                    Category = scene.Category,
                                    Kind = ContextMenuEntryKind.ClassicShellEx,
                                    Hive = hive,
                                    RegistrySubKeyPath = itemRelPath,
                                    FullRegistryPath = ContextMenuRegistryHelper.BuildFullRegistryPath(hive, itemRelPath),
                                    Clsid = clsid,
                                    FilePath = dllPath,
                                    IconLocation = !string.IsNullOrWhiteSpace(iconLoc) ? iconLoc : dllPath,
                                    IsEnabled = isEnabled,
                                    IsProtected = false,
                                    RequiresAdmin = hive == ContextMenuHive.LocalMachine,
                                    RequiresExplorerRestart = true,
                                    IsOrphaned = !isHealthy,
                                    OrphanReason = healthReason,
                                    SearchKeywords = CombineKeywords(searchAliases, keyName, clsidName)
                                });
                            }
                        }
                        catch
                        {
                        }
                    }
                }
            }
            catch
            {
            }
        }

        private static void ScanSystemFileAssociations(
            List<ContextMenuEntry> results,
            HashSet<string> seenIds,
            HashSet<string> hkcuBlocked,
            HashSet<string> hklmBlocked,
            Dictionary<string, AggregatedEntryBucket> buckets,
            CancellationToken ct)
        {
            foreach (ContextMenuHive hive in new[] { ContextMenuHive.CurrentUser, ContextMenuHive.LocalMachine })
            {
                string classesPrefix = ContextMenuRegistryHelper.GetClassesPrefix(hive);
                try
                {
                    using (var baseKey = ContextMenuRegistryHelper.OpenBaseKey(hive))
                    using (var sfaRoot = baseKey.OpenSubKey(classesPrefix + @"\SystemFileAssociations", false))
                    {
                        if (sfaRoot == null)
                        {
                            continue;
                        }

                        foreach (string targetName in sfaRoot.GetSubKeyNames())
                        {
                            ct.ThrowIfCancellationRequested();
                            string containerRel = @"SystemFileAssociations\" + targetName;
                            ScanSpecificContainerIntoBuckets(
                                sfaRoot,
                                targetName,
                                targetName,
                                hive,
                                classesPrefix,
                                containerRel,
                                "SFA",
                                scanShell: true,
                                excludedVerbs: SfaExcludedVerbs,
                                hkcuBlocked: hkcuBlocked,
                                hklmBlocked: hklmBlocked,
                                buckets: buckets,
                                ct: ct);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                }
            }
        }

        private static void ScanProgIdCustomMenus(
            List<ContextMenuEntry> results,
            HashSet<string> seenIds,
            HashSet<string> hkcuBlocked,
            HashSet<string> hklmBlocked,
            Dictionary<string, AggregatedEntryBucket> buckets,
            Dictionary<ContextMenuHive, List<string>> shellNewCandidatesByHive,
            CancellationToken ct)
        {
            foreach (ContextMenuHive hive in new[] { ContextMenuHive.CurrentUser, ContextMenuHive.LocalMachine })
            {
                string classesPrefix = ContextMenuRegistryHelper.GetClassesPrefix(hive);
                var shellNewCandidates = new List<string>();
                try
                {
                    using (var baseKey = ContextMenuRegistryHelper.OpenBaseKey(hive))
                    using (var classesKey = baseKey.OpenSubKey(classesPrefix, false))
                    {
                        if (classesKey == null)
                        {
                            continue;
                        }

                        foreach (string keyName in classesKey.GetSubKeyNames())
                        {
                            ct.ThrowIfCancellationRequested();
                            if (string.IsNullOrEmpty(keyName))
                            {
                                continue;
                            }

                            if (keyName.StartsWith(".", StringComparison.Ordinal) ||
                                keyName.Equals("Folder", StringComparison.OrdinalIgnoreCase))
                            {
                                shellNewCandidates.Add(keyName);
                            }

                            if (ReservedClassKeys.Contains(keyName))
                            {
                                continue;
                            }

                            ScanSpecificContainerIntoBuckets(
                                classesKey,
                                keyName,
                                keyName,
                                hive,
                                classesPrefix,
                                keyName,
                                "ProgId",
                                scanShell: true,
                                excludedVerbs: ProgIdExcludedVerbs,
                                hkcuBlocked: hkcuBlocked,
                                hklmBlocked: hklmBlocked,
                                buckets: buckets,
                                ct: ct);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                }
                shellNewCandidatesByHive[hive] = shellNewCandidates;
            }
        }

        private static void ScanSpecificContainerIntoBuckets(
            RegistryKey parentKey,
            string subKeyToOpen,
            string targetLabel,
            ContextMenuHive hive,
            string classesPrefix,
            string containerRel,
            string bucketPrefix,
            bool scanShell,
            HashSet<string> excludedVerbs,
            HashSet<string> hkcuBlocked,
            HashSet<string> hklmBlocked,
            Dictionary<string, AggregatedEntryBucket> buckets,
            CancellationToken ct)
        {
            try
            {
                if (scanShell)
                {
                    using (var shellKey = parentKey.OpenSubKey(subKeyToOpen + @"\shell", false))
                    {
                        if (shellKey != null)
                        {
                                foreach (string verbName in shellKey.GetSubKeyNames())
                                {
                                    ct.ThrowIfCancellationRequested();
                                    if (excludedVerbs != null && excludedVerbs.Contains(verbName))
                                    {
                                        continue;
                                    }

                                    try
                                    {
                                        using (var itemKey = shellKey.OpenSubKey(verbName, false))
                                        {
                                            if (itemKey == null)
                                            {
                                                continue;
                                            }

                                            bool hasSubCommands = itemKey.GetValue("SubCommands") != null ||
                                                                  !string.IsNullOrEmpty(itemKey.GetValue("ExtendedSubCommandsKey") as string);
                                            string explorerCommandHandler = itemKey.GetValue("ExplorerCommandHandler") as string;
                                            string activatableClassId = itemKey.GetValue("ActivatableClassId") as string;
                                            string cmdText = null;
                                            string delegateExecute = null;
                                            using (var cmdKey = itemKey.OpenSubKey("command", false))
                                            {
                                                cmdText = cmdKey?.GetValue(string.Empty) as string;
                                                delegateExecute = cmdKey?.GetValue("DelegateExecute") as string;
                                            }

                                            bool hasDelegateExecute = !string.IsNullOrEmpty(delegateExecute);
                                            bool hasExplorerCommandHandler = !string.IsNullOrWhiteSpace(explorerCommandHandler);
                                            bool hasActivatableClassId = !string.IsNullOrWhiteSpace(activatableClassId);
                                            if (string.IsNullOrWhiteSpace(cmdText) &&
                                                !hasSubCommands &&
                                                !hasDelegateExecute &&
                                                !hasExplorerCommandHandler &&
                                                !hasActivatableClassId)
                                            {
                                                continue;
                                            }

                                            string rawDisplayName = GetRawShellDisplayNameForSearch(itemKey);
                                            string filePath = ContextMenuRegistryHelper.ExtractFilePathFromCommand(cmdText);
                                            string iconLoc = itemKey.GetValue("Icon") as string;
                                            string displayName = ContextMenuRegistryHelper.ResolveShellDisplayName(itemKey, verbName, hasSubCommands);
                                            string itemRelPath = classesPrefix + "\\" + containerRel + @"\shell\" + verbName;

                                            string entryClsid = null;
                                            string echAliases = null;
                                            if (hasExplorerCommandHandler && Guid.TryParse(explorerCommandHandler, out Guid echGuid))
                                            {
                                                entryClsid = echGuid.ToString("B").ToUpperInvariant();
                                                ContextMenuRegistryHelper.ResolveClsidInfo(
                                                    entryClsid,
                                                    out string echName,
                                                    out string echDll,
                                                    out string echIcon,
                                                    out echAliases);
                                                if (string.Equals(displayName, verbName, StringComparison.OrdinalIgnoreCase) &&
                                                    !string.IsNullOrWhiteSpace(echName))
                                                {
                                                    displayName = echName;
                                                }
                                                if (string.IsNullOrWhiteSpace(filePath))
                                                {
                                                    filePath = echDll;
                                                }
                                                if (string.IsNullOrWhiteSpace(iconLoc))
                                                {
                                                    iconLoc = echIcon;
                                                }
                                            }

                                            bool hiddenByVelocity = Convert.ToInt32(itemKey.GetValue("HideBasedOnVelocityId", 0)) == 0x639bc8;
                                            bool legacyDisable = itemKey.GetValue("LegacyDisable") != null;
                                            bool progOnly = itemKey.GetValue("ProgrammaticAccessOnly") != null;
                                            bool isEnabled = !(hiddenByVelocity || legacyDisable || progOnly);

                                            string keywords = CombineKeywords(
                                                ContextMenuRegistryHelper.GetShellVerbSearchAliases(verbName, rawDisplayName, filePath),
                                                echAliases,
                                                activatableClassId);

                                            string aggSig = NormalizeAggregateSignature(cmdText, delegateExecute, explorerCommandHandler, activatableClassId, filePath, displayName);
                                            string bucketKey = bucketPrefix + "|Shell|" + hive + "|" + verbName + "|" + aggSig;

                                            if (!buckets.TryGetValue(bucketKey, out AggregatedEntryBucket bucket))
                                            {
                                                bool isOrphaned = false;
                                                string orphanReason = null;
                                                if (!hasSubCommands)
                                                {
                                                    if (!string.IsNullOrWhiteSpace(filePath))
                                                    {
                                                        if (!ContextMenuNative.FileOrCommandExists(filePath))
                                                        {
                                                            isOrphaned = true;
                                                            orphanReason = "目标程序文件已不存在: " + filePath;
                                                        }
                                                        else
                                                        {
                                                            string rundllTarget = ContextMenuRegistryHelper.TryExtractRundll32TargetDll(cmdText);
                                                            if (!string.IsNullOrWhiteSpace(rundllTarget) && !ContextMenuNative.FileOrCommandExists(rundllTarget))
                                                            {
                                                                isOrphaned = true;
                                                                orphanReason = "目标 DLL 文件已不存在: " + rundllTarget;
                                                            }
                                                        }
                                                    }
                                                    else if (hasDelegateExecute && Guid.TryParse(delegateExecute, out Guid delGuid))
                                                    {
                                                        string formattedGuid = delGuid.ToString("B").ToUpperInvariant();
                                                        if (!ContextMenuRegistryHelper.EvaluateClsidHealth(formattedGuid, out string clsidReason))
                                                        {
                                                            isOrphaned = true;
                                                            orphanReason = clsidReason;
                                                        }
                                                    }
                                                    else if (!string.IsNullOrWhiteSpace(entryClsid))
                                                    {
                                                        if (!ContextMenuRegistryHelper.EvaluateClsidHealth(entryClsid, out string clsidReason))
                                                        {
                                                            isOrphaned = true;
                                                            orphanReason = clsidReason;
                                                        }
                                                    }
                                                }

                                                bucket = new AggregatedEntryBucket
                                                {
                                                    RawKeyName = verbName,
                                                    KindLabel = "静态命令",
                                                    AnyEnabled = isEnabled,
                                                    Primary = new ContextMenuEntry
                                                    {
                                                        Id = bucketKey,
                                                        DisplayName = displayName,
                                                        Category = ContextMenuCategory.FileTypeSpecific,
                                                        Kind = ContextMenuEntryKind.ClassicShell,
                                                        Hive = hive,
                                                        RegistrySubKeyPath = itemRelPath,
                                                        FullRegistryPath = ContextMenuRegistryHelper.BuildFullRegistryPath(hive, itemRelPath),
                                                        Clsid = entryClsid,
                                                        FilePath = filePath,
                                                        IconLocation = !string.IsNullOrWhiteSpace(iconLoc) ? iconLoc : filePath,
                                                        IsEnabled = isEnabled,
                                                        IsProtected = false,
                                                        RequiresAdmin = hive == ContextMenuHive.LocalMachine,
                                                        RequiresExplorerRestart = false,
                                                        IsSubMenu = hasSubCommands,
                                                        IsOrphaned = isOrphaned,
                                                        OrphanReason = orphanReason,
                                                        SearchKeywords = keywords
                                                    }
                                                };
                                                buckets[bucketKey] = bucket;
                                            }
                                            else
                                            {
                                                if (isEnabled)
                                                {
                                                    bucket.AnyEnabled = true;
                                                }
                                                bucket.Primary.SearchKeywords = CombineKeywords(bucket.Primary.SearchKeywords, keywords);
                                            }

                                            if (bucket.PathSet.Add(itemRelPath))
                                            {
                                                bucket.AllPaths.Add(itemRelPath);
                                            }
                                            bucket.TargetSet.Add(targetLabel);
                                        }
                                    }
                                    catch
                                    {
                                    }
                                }
                            }
                        }
                    }

                using (var shellExKey = parentKey.OpenSubKey(subKeyToOpen + @"\shellex", false))
                {
                    if (shellExKey != null)
                    {
                        foreach (var folder in new[] { Tuple.Create("ContextMenuHandlers", true), Tuple.Create("-ContextMenuHandlers", false) })
                        {
                            using (var cmhKey = shellExKey.OpenSubKey(folder.Item1, false))
                            {
                                if (cmhKey == null)
                                {
                                    continue;
                                }

                                foreach (string hName in cmhKey.GetSubKeyNames())
                                {
                                    ct.ThrowIfCancellationRequested();
                                    try
                                    {
                                        using (var hKey = cmhKey.OpenSubKey(hName, false))
                                        {
                                            if (hKey == null)
                                            {
                                                continue;
                                            }

                                            string rawDefault = hKey.GetValue(string.Empty) as string;
                                            string clsid = null;
                                            if (Guid.TryParse(rawDefault, out Guid g1))
                                            {
                                                clsid = g1.ToString("B").ToUpperInvariant();
                                            }
                                            else if (Guid.TryParse(hName, out Guid g2))
                                            {
                                                clsid = g2.ToString("B").ToUpperInvariant();
                                            }

                                            if (string.IsNullOrEmpty(clsid))
                                            {
                                                continue;
                                            }

                                            string itemRelPath = classesPrefix + "\\" + containerRel + @"\shellex\" + folder.Item1 + "\\" + hName;
                                            bool blocked = hkcuBlocked.Contains(clsid) || hklmBlocked.Contains(clsid);
                                            bool isEnabled = folder.Item2 && !blocked;
                                            string bucketKey = "FileType|ShellEx|" + hive + "|" + clsid;

                                            if (!buckets.TryGetValue(bucketKey, out AggregatedEntryBucket bucket))
                                            {
                                                ContextMenuRegistryHelper.ResolveClsidInfo(clsid, out string clsidName, out string dllPath, out string iconLoc, out string searchAliases);
                                                string displayName = !string.IsNullOrWhiteSpace(clsidName)
                                                    ? clsidName
                                                    : (hName.Equals(clsid, StringComparison.OrdinalIgnoreCase) ? clsid : hName);
                                                bool isHealthy = ContextMenuRegistryHelper.EvaluateClsidHealth(clsid, out string healthReason);

                                                bucket = new AggregatedEntryBucket
                                                {
                                                    RawKeyName = hName,
                                                    KindLabel = "COM 扩展",
                                                    AnyEnabled = isEnabled,
                                                    Primary = new ContextMenuEntry
                                                    {
                                                        Id = bucketKey,
                                                        DisplayName = displayName,
                                                        Category = ContextMenuCategory.FileTypeSpecific,
                                                        Kind = ContextMenuEntryKind.ClassicShellEx,
                                                        Hive = hive,
                                                        RegistrySubKeyPath = itemRelPath,
                                                        FullRegistryPath = ContextMenuRegistryHelper.BuildFullRegistryPath(hive, itemRelPath),
                                                        Clsid = clsid,
                                                        FilePath = dllPath,
                                                        IconLocation = !string.IsNullOrWhiteSpace(iconLoc) ? iconLoc : dllPath,
                                                        IsEnabled = isEnabled,
                                                        IsProtected = false,
                                                        RequiresAdmin = hive == ContextMenuHive.LocalMachine,
                                                        RequiresExplorerRestart = true,
                                                        IsOrphaned = !isHealthy,
                                                        OrphanReason = healthReason,
                                                        SearchKeywords = CombineKeywords(searchAliases, hName, clsidName)
                                                    }
                                                };
                                                buckets[bucketKey] = bucket;
                                            }
                                            else
                                            {
                                                if (isEnabled)
                                                {
                                                    bucket.AnyEnabled = true;
                                                }
                                                bucket.Primary.SearchKeywords = CombineKeywords(bucket.Primary.SearchKeywords, hName);
                                            }

                                            if (bucket.PathSet.Add(itemRelPath))
                                            {
                                                bucket.AllPaths.Add(itemRelPath);
                                            }
                                            bucket.TargetSet.Add(targetLabel);
                                        }
                                    }
                                    catch
                                    {
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
            }
        }

        private static string NormalizeAggregateSignature(
            string cmdText,
            string delegateExecute,
            string explorerCommandHandler,
            string activatableClassId,
            string filePath,
            string displayName)
        {
            if (!string.IsNullOrWhiteSpace(cmdText))
            {
                return Environment.ExpandEnvironmentVariables(cmdText.Trim()).ToLowerInvariant();
            }
            if (!string.IsNullOrWhiteSpace(delegateExecute))
            {
                return "del:" + delegateExecute.Trim().ToLowerInvariant();
            }
            if (!string.IsNullOrWhiteSpace(explorerCommandHandler))
            {
                return "ech:" + explorerCommandHandler.Trim().ToLowerInvariant();
            }
            if (!string.IsNullOrWhiteSpace(activatableClassId))
            {
                return "act:" + activatableClassId.Trim().ToLowerInvariant();
            }
            if (!string.IsNullOrWhiteSpace(filePath))
            {
                return "file:" + filePath.Trim().ToLowerInvariant();
            }
            return "name:" + (displayName ?? string.Empty).Trim().ToLowerInvariant();
        }

        private static void FlushAggregatedBuckets(
            Dictionary<string, AggregatedEntryBucket> buckets,
            List<ContextMenuEntry> results,
            HashSet<string> seenIds)
        {
            foreach (var bucket in buckets.Values)
            {
                var entry = bucket.Primary;
                entry.IsEnabled = bucket.AnyEnabled;

                if (bucket.AllPaths.Count > 0)
                {
                    entry.RegistrySubKeyPath = bucket.AllPaths[0];
                    entry.FullRegistryPath = ContextMenuRegistryHelper.BuildFullRegistryPath(entry.Hive, entry.RegistrySubKeyPath);
                    entry.AdditionalRegistrySubKeyPaths = bucket.AllPaths.Count > 1
                        ? bucket.AllPaths.Skip(1).ToList()
                        : new List<string>();
                }

                var targets = bucket.TargetSet
                    .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                entry.AssociatedTargets = targets;

                if (targets.Count <= 1)
                {
                    string single = targets.Count == 1 ? targets[0] : "特定格式";
                    entry.SubTitle = "特定格式 (" + single + ") · " + bucket.KindLabel + " (" + bucket.RawKeyName + ")";
                }
                else
                {
                    string preview = string.Join(", ", targets.Take(4));
                    string suffix = targets.Count > 4 ? " 等" : string.Empty;
                    entry.SubTitle = $"特定格式 (覆盖 {targets.Count} 种: {preview}{suffix}) · {bucket.KindLabel} ({bucket.RawKeyName})";
                }

                AddUnique(results, seenIds, entry);
            }
        }

        private static void ScanShellNew(
            List<ContextMenuEntry> results,
            HashSet<string> seenIds,
            Dictionary<ContextMenuHive, List<string>> shellNewCandidatesByHive,
            CancellationToken ct)
        {
            foreach (ContextMenuHive hive in new[] { ContextMenuHive.CurrentUser, ContextMenuHive.LocalMachine })
            {
                string classesPrefix = ContextMenuRegistryHelper.GetClassesPrefix(hive);
                using (var baseKey = ContextMenuRegistryHelper.OpenBaseKey(hive))
                using (var classesKey = baseKey.OpenSubKey(classesPrefix, false))
                {
                    if (classesKey == null)
                    {
                        continue;
                    }

                    List<string> candidates;
                    IEnumerable<string> extNames;
                    if (shellNewCandidatesByHive != null && shellNewCandidatesByHive.TryGetValue(hive, out candidates))
                    {
                        extNames = candidates;
                    }
                    else
                    {
                        extNames = classesKey.GetSubKeyNames()
                            .Where(extName => extName.StartsWith(".", StringComparison.Ordinal) ||
                                              extName.Equals("Folder", StringComparison.OrdinalIgnoreCase));
                    }

                    foreach (string extName in extNames)
                    {
                        ct.ThrowIfCancellationRequested();
                        TryScanSingleShellNew(baseKey, classesKey, hive, classesPrefix, extName, extName, results, seenIds);
                    }
                }
            }
        }

        private static void TryScanSingleShellNew(
            RegistryKey baseKey,
            RegistryKey classesKey,
            ContextMenuHive hive,
            string classesPrefix,
            string extName,
            string containerSubPath,
            List<ContextMenuEntry> results,
            HashSet<string> seenIds)
        {
            try
            {
                using (var extKey = classesKey.OpenSubKey(containerSubPath, false))
                {
                    if (extKey == null)
                    {
                        return;
                    }

                    string defaultOpenMode = extKey.GetValue(string.Empty) as string;
                    foreach (string snName in new[] { "ShellNew", "-ShellNew" })
                    {
                        using (var snKey = extKey.OpenSubKey(snName, false))
                        {
                            if (snKey == null)
                            {
                                continue;
                            }

                            bool hasEffectValue = ShellNewEffectiveValues.Any(v => snKey.GetValue(v) != null);
                            if (!hasEffectValue)
                            {
                                continue;
                            }

                            string itemName = ResolveShellNewName(classesKey, snKey, defaultOpenMode, extName);
                            if (string.IsNullOrWhiteSpace(itemName))
                            {
                                continue;
                            }

                            string relPath = classesPrefix + "\\" + containerSubPath + "\\" + snName;
                            string iconLoc = snKey.GetValue("IconPath") as string;
                            if (string.IsNullOrWhiteSpace(iconLoc) && !string.IsNullOrWhiteSpace(defaultOpenMode))
                            {
                                using (var defIcon = classesKey.OpenSubKey(defaultOpenMode + @"\DefaultIcon", false))
                                {
                                    iconLoc = defIcon?.GetValue(string.Empty) as string;
                                }
                            }

                            bool isProt = extName.Equals("Folder", StringComparison.OrdinalIgnoreCase);
                            bool isSnOrphaned = false;
                            string snOrphanReason = null;
                            if (!isProt)
                            {
                                string snCmd = snKey.GetValue("Command") as string;
                                string snExe = ContextMenuRegistryHelper.ExtractFilePathFromCommand(snCmd);
                                if (!string.IsNullOrWhiteSpace(snExe) && !ContextMenuNative.FileOrCommandExists(snExe))
                                {
                                    isSnOrphaned = true;
                                    snOrphanReason = "新建命令指向的程序已不存在: " + snExe;
                                }
                            }

                            AddUnique(results, seenIds, new ContextMenuEntry
                            {
                                Id = "ShellNew|" + hive + "|" + extName,
                                DisplayName = itemName,
                                SubTitle = "新建菜单 (" + extName + ")",
                                Category = ContextMenuCategory.ShellNew,
                                Kind = ContextMenuEntryKind.ShellNew,
                                Hive = hive,
                                RegistrySubKeyPath = relPath,
                                FullRegistryPath = ContextMenuRegistryHelper.BuildFullRegistryPath(hive, relPath),
                                IconLocation = iconLoc,
                                FallbackExtension = extName,
                                IsEnabled = snName.Equals("ShellNew", StringComparison.OrdinalIgnoreCase),
                                IsProtected = isProt,
                                RequiresAdmin = hive == ContextMenuHive.LocalMachine,
                                RequiresExplorerRestart = true,
                                IsOrphaned = isSnOrphaned,
                                OrphanReason = snOrphanReason,
                                SearchKeywords = CombineKeywords("新建", extName, defaultOpenMode, snKey.GetValue("MenuText") as string)
                            });
                        }
                    }

                    // 某些扩展名将 ShellNew 放在 <ext>\<ProgId>\ShellNew 下
                    if (string.Equals(containerSubPath, extName, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(defaultOpenMode))
                    {
                        TryScanSingleShellNew(baseKey, classesKey, hive, classesPrefix, extName, extName + "\\" + defaultOpenMode, results, seenIds);
                    }
                }
            }
            catch
            {
            }
        }

        private static string ResolveShellNewName(RegistryKey classesKey, RegistryKey snKey, string defaultOpenMode, string extName)
        {
            string menuText = snKey.GetValue("MenuText") as string;
            if (!string.IsNullOrWhiteSpace(menuText) && menuText.StartsWith("@", StringComparison.Ordinal))
            {
                string resolved = ContextMenuNative.ResolveIndirectString(menuText);
                if (!string.IsNullOrWhiteSpace(resolved) && !resolved.StartsWith("@", StringComparison.Ordinal))
                {
                    return resolved;
                }
            }

            if (!string.IsNullOrWhiteSpace(defaultOpenMode))
            {
                using (var modeKey = classesKey.OpenSubKey(defaultOpenMode, false))
                {
                    if (modeKey != null)
                    {
                        string friendly = ContextMenuNative.ResolveIndirectString(modeKey.GetValue("FriendlyTypeName") as string);
                        if (!string.IsNullOrWhiteSpace(friendly))
                        {
                            return friendly;
                        }

                        string def = modeKey.GetValue(string.Empty) as string;
                        if (!string.IsNullOrWhiteSpace(def))
                        {
                            return def;
                        }
                    }
                }
            }

            return extName;
        }

        private static void ScanSendTo(List<ContextMenuEntry> results, HashSet<string> seenIds, CancellationToken ct)
        {
            try
            {
                string sendToDir = Environment.GetFolderPath(Environment.SpecialFolder.SendTo);
                if (string.IsNullOrEmpty(sendToDir) || !Directory.Exists(sendToDir))
                {
                    return;
                }

                foreach (string filePath in Directory.GetFiles(sendToDir))
                {
                    ct.ThrowIfCancellationRequested();
                    string fileName = Path.GetFileName(filePath);
                    if (string.IsNullOrEmpty(fileName) || fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    try
                    {
                        FileAttributes attrs = File.GetAttributes(filePath);
                        bool isEnabled = (attrs & FileAttributes.Hidden) == 0;
                        string localized = ContextMenuNative.GetSendToLocalizedName(filePath);
                        string displayName = !string.IsNullOrWhiteSpace(localized)
                            ? localized
                            : Path.GetFileNameWithoutExtension(filePath);
                        if (string.IsNullOrWhiteSpace(displayName))
                        {
                            displayName = fileName;
                        }

                        bool isSendToOrphaned = false;
                        string sendToOrphanReason = null;
                        if (Path.GetExtension(filePath).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
                        {
                            string lnkTarget = ContextMenuNative.TryResolveShortcutTarget(filePath);
                            if (!string.IsNullOrWhiteSpace(lnkTarget) &&
                                Path.IsPathRooted(lnkTarget) &&
                                !ContextMenuNative.FileOrCommandExists(lnkTarget))
                            {
                                isSendToOrphaned = true;
                                sendToOrphanReason = "快捷方式指向的目标已不存在: " + lnkTarget;
                            }
                        }

                        AddUnique(results, seenIds, new ContextMenuEntry
                        {
                            Id = "SendTo|" + filePath,
                            DisplayName = displayName,
                            SubTitle = "发送到 · " + fileName,
                            Category = ContextMenuCategory.SendTo,
                            Kind = ContextMenuEntryKind.SendTo,
                            Hive = ContextMenuHive.FileSystem,
                            FilePath = filePath,
                            FullRegistryPath = filePath,
                            IsEnabled = isEnabled,
                            IsProtected = false,
                            RequiresAdmin = false,
                            RequiresExplorerRestart = false,
                            IsOrphaned = isSendToOrphaned,
                            OrphanReason = sendToOrphanReason,
                            SearchKeywords = CombineKeywords("发送到 SendTo", fileName, Path.GetFileNameWithoutExtension(filePath))
                        });
                    }
                    catch
                    {
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }
        }

        private static void ScanOpenWith(List<ContextMenuEntry> results, HashSet<string> seenIds, CancellationToken ct)
        {
            foreach (ContextMenuHive hive in new[] { ContextMenuHive.CurrentUser, ContextMenuHive.LocalMachine })
            {
                string appsRoot = ContextMenuRegistryHelper.GetClassesPrefix(hive) + @"\Applications";
                try
                {
                    using (var baseKey = ContextMenuRegistryHelper.OpenBaseKey(hive))
                    using (var appsKey = baseKey.OpenSubKey(appsRoot, false))
                    {
                        if (appsKey == null)
                        {
                            continue;
                        }

                        foreach (string appName in appsKey.GetSubKeyNames())
                        {
                            ct.ThrowIfCancellationRequested();
                            string appRelPath = appsRoot + "\\" + appName;
                            try
                            {
                                using (var appKey = appsKey.OpenSubKey(appName, false))
                                using (var cmdKey = appKey?.OpenSubKey(@"shell\open\command", false))
                                {
                                    if (appKey == null || cmdKey == null)
                                    {
                                        continue;
                                    }

                                    string cmd = cmdKey.GetValue(string.Empty) as string;
                                    string exePath = ContextMenuRegistryHelper.ExtractFilePathFromCommand(cmd);
                                    if (string.IsNullOrWhiteSpace(exePath))
                                    {
                                        continue;
                                    }

                                    string displayName = ContextMenuNative.ResolveIndirectString(appKey.GetValue("FriendlyAppName") as string);
                                    if (string.IsNullOrWhiteSpace(displayName) && File.Exists(exePath))
                                    {
                                        try
                                        {
                                            string desc = FileVersionInfo.GetVersionInfo(exePath).FileDescription;
                                            if (!string.IsNullOrWhiteSpace(desc))
                                            {
                                                displayName = desc;
                                            }
                                        }
                                        catch
                                        {
                                        }
                                    }

                                    if (string.IsNullOrWhiteSpace(displayName))
                                    {
                                        displayName = appName;
                                    }

                                    bool isEnabled = appKey.GetValue("NoOpenWith") == null;
                                    bool isOpenWithOrphaned = !ContextMenuNative.FileOrCommandExists(exePath);

                                    AddUnique(results, seenIds, new ContextMenuEntry
                                    {
                                        Id = "OpenWith|" + hive + "|" + appName,
                                        DisplayName = displayName,
                                        SubTitle = "打开方式 · " + appName,
                                        Category = ContextMenuCategory.OpenWith,
                                        Kind = ContextMenuEntryKind.OpenWith,
                                        Hive = hive,
                                        RegistrySubKeyPath = appRelPath,
                                        FullRegistryPath = ContextMenuRegistryHelper.BuildFullRegistryPath(hive, appRelPath),
                                        FilePath = exePath,
                                        IconLocation = exePath,
                                        IsEnabled = isEnabled,
                                        IsProtected = false,
                                        RequiresAdmin = hive == ContextMenuHive.LocalMachine,
                                        RequiresExplorerRestart = false,
                                        IsOrphaned = isOpenWithOrphaned,
                                        OrphanReason = isOpenWithOrphaned ? "关联程序文件已不存在: " + exePath : null,
                                        SearchKeywords = CombineKeywords("打开方式 OpenWith", appName, Path.GetFileNameWithoutExtension(exePath))
                                    });
                                }
                            }
                            catch
                            {
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                }
            }
        }
    }
}
