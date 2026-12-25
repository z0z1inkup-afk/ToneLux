using Microsoft.Win32;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace EarTrumpet.DataModel.ContextMenu
{
    public sealed class CustomContextMenuService
    {
        public const string CustomVerbPrefix = "ToneLux.Custom.";
        public const string CustomMetaValueName = "ToneLuxCustomMeta";
        public const string LaunchAdminCliArg = "--context-menu-launch-admin";
        public const string WindowsTerminalClsid = "{9F156763-7844-4DC4-B2B1-901F640F5155}";

        private const string ClassesPrefix = @"Software\Classes\";

        private sealed class SceneMeta
        {
            public CustomContextMenuTargetScene Flag { get; set; }
            public string ClassPath { get; set; }
            public string Label { get; set; }
        }

        private sealed class LaunchAdminSpec
        {
            public string TargetExe { get; set; }
            public string ArgumentsTemplate { get; set; }
        }

        private static readonly SceneMeta[] AllScenes =
        {
            new SceneMeta { Flag = CustomContextMenuTargetScene.DirectoryBackground, ClassPath = @"Directory\Background", Label = "桌面与文件夹空白处" },
            new SceneMeta { Flag = CustomContextMenuTargetScene.DesktopBackgroundOnly, ClassPath = "DesktopBackground", Label = "仅桌面空白处" },
            new SceneMeta { Flag = CustomContextMenuTargetScene.Directory, ClassPath = "Directory", Label = "文件夹上" },
            new SceneMeta { Flag = CustomContextMenuTargetScene.File, ClassPath = "*", Label = "任意文件上" },
            new SceneMeta { Flag = CustomContextMenuTargetScene.Drive, ClassPath = "Drive", Label = "磁盘分区上" }
        };

        public static bool TryHandleLaunchAdminCli(string[] args, out int exitCode)
        {
            exitCode = 0;
            if (args == null || args.Length == 0 ||
                !string.Equals(args[0], LaunchAdminCliArg, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            try
            {
                string specBase64 = null;
                for (int i = 1; i < args.Length - 1; i++)
                {
                    if (string.Equals(args[i], "--spec", StringComparison.OrdinalIgnoreCase))
                    {
                        specBase64 = args[i + 1];
                        break;
                    }
                }

                if (string.IsNullOrWhiteSpace(specBase64))
                {
                    exitCode = 1;
                    return true;
                }

                string specJson = Encoding.UTF8.GetString(Convert.FromBase64String(specBase64));
                var spec = JsonConvert.DeserializeObject<LaunchAdminSpec>(specJson);
                if (spec == null || string.IsNullOrWhiteSpace(spec.TargetExe))
                {
                    exitCode = 2;
                    return true;
                }

                string rawPath = ExtractRawPathFromCommandLine(Environment.CommandLine);
                string workDir = string.Empty;
                if (!string.IsNullOrEmpty(rawPath))
                {
                    if (Directory.Exists(rawPath))
                    {
                        workDir = rawPath;
                    }
                    else if (File.Exists(rawPath))
                    {
                        workDir = Path.GetDirectoryName(rawPath) ?? string.Empty;
                    }
                }

                string formattedArgs = FormatArguments(spec.ArgumentsTemplate, rawPath, workDir);
                string targetExe = Environment.ExpandEnvironmentVariables(spec.TargetExe.Trim());

                var psi = new ProcessStartInfo
                {
                    FileName = targetExe,
                    Arguments = formattedArgs,
                    UseShellExecute = true,
                    Verb = "runas"
                };

                if (!string.IsNullOrEmpty(workDir) && Directory.Exists(workDir))
                {
                    psi.WorkingDirectory = workDir;
                }

                Process.Start(psi);
                exitCode = 0;
            }
            catch (Win32Exception wex) when (wex.NativeErrorCode == 1223)
            {
                // 用户取消 UAC 提示，静默退出
                exitCode = 0;
            }
            catch
            {
                exitCode = 3;
            }

            return true;
        }

        public static string ExtractRawPathFromCommandLine(string commandLine)
        {
            if (string.IsNullOrEmpty(commandLine))
            {
                return string.Empty;
            }

            const string marker = "--raw-path=";
            int idx = commandLine.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return string.Empty;
            }

            string raw = commandLine.Substring(idx + marker.Length).Trim();
            if (raw.Length >= 2 && raw[0] == '"' && raw[raw.Length - 1] == '"')
            {
                raw = raw.Substring(1, raw.Length - 2);
            }
            return raw;
        }

        public static string FormatArguments(string template, string rawPath, string workDir)
        {
            if (string.IsNullOrEmpty(template))
            {
                return string.Empty;
            }

            string quotedPath = QuoteWin32Arg(rawPath ?? string.Empty);
            string quotedWorkDir = QuoteWin32Arg(workDir ?? string.Empty);

            string result = template;
            // 先处理位于单引号内的占位符（如 PowerShell -LiteralPath '%V'），避免嵌入双引号破坏引号配对
            string psEscapedPath = (rawPath ?? string.Empty).Replace("'", "''");
            string psEscapedWorkDir = (workDir ?? string.Empty).Replace("'", "''");
            result = result.Replace("'%V'", "'" + psEscapedPath + "'");
            result = result.Replace("'%v'", "'" + psEscapedPath + "'");
            result = result.Replace("'%1'", "'" + psEscapedPath + "'");
            result = result.Replace("'%W'", "'" + psEscapedWorkDir + "'");
            result = result.Replace("'%w'", "'" + psEscapedWorkDir + "'");

            result = result.Replace("\"%V\"", quotedPath);
            result = result.Replace("\"%v\"", quotedPath);
            result = result.Replace("\"%1\"", quotedPath);
            result = result.Replace("\"%W\"", quotedWorkDir);
            result = result.Replace("\"%w\"", quotedWorkDir);

            result = result.Replace("%V", quotedPath);
            result = result.Replace("%v", quotedPath);
            result = result.Replace("%1", quotedPath);
            result = result.Replace("%W", quotedWorkDir);
            result = result.Replace("%w", quotedWorkDir);

            return result;
        }

        public static string QuoteWin32Arg(string arg)
        {
            if (string.IsNullOrEmpty(arg))
            {
                return "\"\"";
            }

            var sb = new StringBuilder(arg.Length + 4);
            sb.Append('"');
            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                }
                else
                {
                    if (backslashes > 0)
                    {
                        sb.Append('\\', backslashes);
                        backslashes = 0;
                    }
                    sb.Append(c);
                }
            }
            if (backslashes > 0)
            {
                sb.Append('\\', backslashes * 2);
            }
            sb.Append('"');
            return sb.ToString();
        }

        public static string TryResolveWindowsTerminalIcon()
        {
            foreach (var hive in new[] { ContextMenuHive.LocalMachine, ContextMenuHive.CurrentUser })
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
                            if (!pkgFullName.StartsWith("Microsoft.WindowsTerminal", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            string installPath = ContextMenuNative.TryGetPackageInstallPath(pkgFullName);
                            if (string.IsNullOrEmpty(installPath))
                            {
                                continue;
                            }

                            string wtExe = Path.Combine(installPath, "WindowsTerminal.exe");
                            if (File.Exists(wtExe))
                            {
                                return wtExe + ",0";
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            string aliasWt = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsApps", "wt.exe");
            if (File.Exists(aliasWt))
            {
                return aliasWt + ",0";
            }

            return "imageres.dll,-5323";
        }

        public static bool IsSystemWindowsTerminalBlocked()
        {
            var blocked = ContextMenuRegistryHelper.ReadBlockedClsids(ContextMenuHive.CurrentUser);
            return blocked != null && blocked.Contains(WindowsTerminalClsid);
        }

        public static bool IsWindowsTerminalTarget(string exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath))
            {
                return false;
            }

            string trimmed = exePath.Trim().Trim('"');
            string leaf = Path.GetFileName(trimmed);
            return string.Equals(leaf, "wt.exe", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(leaf, "wt", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(leaf, "WindowsTerminal.exe", StringComparison.OrdinalIgnoreCase);
        }

        public static List<string> GetSceneClassPaths(CustomContextMenuTargetScene scenes)
        {
            var list = new List<string>();
            bool hasDirBg = (scenes & CustomContextMenuTargetScene.DirectoryBackground) != 0;
            foreach (var s in AllScenes)
            {
                if (s.Flag == CustomContextMenuTargetScene.DesktopBackgroundOnly && hasDirBg)
                {
                    continue;
                }
                if ((scenes & s.Flag) != 0)
                {
                    list.Add(s.ClassPath);
                }
            }
            return list;
        }

        public static string GetScenesSummary(CustomContextMenuTargetScene scenes)
        {
            bool hasDirBg = (scenes & CustomContextMenuTargetScene.DirectoryBackground) != 0;
            var labels = new List<string>();
            foreach (var s in AllScenes)
            {
                if (s.Flag == CustomContextMenuTargetScene.DesktopBackgroundOnly && hasDirBg)
                {
                    continue;
                }
                if ((scenes & s.Flag) != 0)
                {
                    labels.Add(s.Label);
                }
            }
            return labels.Count > 0 ? string.Join(" · ", labels) : "未选择位置";
        }

        public static CustomContextMenuDefinition CreatePresetAdminTerminal()
        {
            string localWt = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsApps", "wt.exe");

            return new CustomContextMenuDefinition
            {
                DisplayName = "在管理员终端中打开",
                TargetExecutable = File.Exists(localWt) ? localWt : "wt.exe",
                Arguments = "-d \"%V\"",
                IconPath = TryResolveWindowsTerminalIcon(),
                Scenes = CustomContextMenuTargetScene.DirectoryBackground | CustomContextMenuTargetScene.Directory,
                RunAsAdmin = true,
                ShiftOnly = false,
                Position = CustomContextMenuPosition.Default,
                IsEnabled = true
            };
        }

        public static CustomContextMenuDefinition CreatePresetAdminPowerShell()
        {
            string psPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                @"WindowsPowerShell\v1.0\powershell.exe");

            return new CustomContextMenuDefinition
            {
                DisplayName = "在此处打开管理员 PowerShell",
                TargetExecutable = File.Exists(psPath) ? psPath : "powershell.exe",
                Arguments = "-NoExit",
                IconPath = (File.Exists(psPath) ? psPath : "powershell.exe") + ",0",
                Scenes = CustomContextMenuTargetScene.DirectoryBackground | CustomContextMenuTargetScene.Directory,
                RunAsAdmin = true,
                ShiftOnly = false,
                Position = CustomContextMenuPosition.Default,
                IsEnabled = true
            };
        }

        public static CustomContextMenuDefinition CreatePresetAdminCmd()
        {
            string cmdPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
            return new CustomContextMenuDefinition
            {
                DisplayName = "在此处打开管理员 CMD",
                TargetExecutable = File.Exists(cmdPath) ? cmdPath : "cmd.exe",
                Arguments = "/k pushd \"%V\"",
                IconPath = (File.Exists(cmdPath) ? cmdPath : "cmd.exe") + ",0",
                Scenes = CustomContextMenuTargetScene.DirectoryBackground | CustomContextMenuTargetScene.Directory,
                RunAsAdmin = true,
                ShiftOnly = false,
                Position = CustomContextMenuPosition.Default,
                IsEnabled = true
            };
        }

        public static CustomContextMenuDefinition CreatePresetNotepad()
        {
            string notepadPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe");
            return new CustomContextMenuDefinition
            {
                DisplayName = "用记事本打开",
                TargetExecutable = File.Exists(notepadPath) ? notepadPath : "notepad.exe",
                Arguments = "\"%1\"",
                IconPath = (File.Exists(notepadPath) ? notepadPath : "notepad.exe") + ",0",
                Scenes = CustomContextMenuTargetScene.File,
                RunAsAdmin = false,
                ShiftOnly = false,
                Position = CustomContextMenuPosition.Default,
                IsEnabled = true
            };
        }

        public static CustomContextMenuDefinition CreatePresetFromExe(string exePath)
        {
            string displayName = Path.GetFileNameWithoutExtension(exePath);
            try
            {
                if (File.Exists(exePath))
                {
                    var vi = FileVersionInfo.GetVersionInfo(exePath);
                    if (!string.IsNullOrWhiteSpace(vi.ProductName))
                    {
                        displayName = vi.ProductName.Trim();
                    }
                    else if (!string.IsNullOrWhiteSpace(vi.FileDescription))
                    {
                        displayName = vi.FileDescription.Trim();
                    }
                }
            }
            catch
            {
            }

            return new CustomContextMenuDefinition
            {
                DisplayName = "用 " + displayName + " 打开",
                TargetExecutable = exePath,
                Arguments = "\"%1\"",
                IconPath = exePath + ",0",
                Scenes = CustomContextMenuTargetScene.File | CustomContextMenuTargetScene.Directory,
                RunAsAdmin = false,
                ShiftOnly = false,
                Position = CustomContextMenuPosition.Default,
                IsEnabled = true
            };
        }

        public List<CustomContextMenuDefinition> LoadAll()
        {
            var map = new Dictionary<string, CustomContextMenuDefinition>(StringComparer.OrdinalIgnoreCase);

            using (var baseKey = ContextMenuRegistryHelper.OpenBaseKey(ContextMenuHive.CurrentUser))
            {
                foreach (var scene in AllScenes)
                {
                    string shellPath = ClassesPrefix + scene.ClassPath + @"\shell";
                    using (var shellKey = baseKey.OpenSubKey(shellPath, false))
                    {
                        if (shellKey == null)
                        {
                            continue;
                        }

                        foreach (string verbName in shellKey.GetSubKeyNames())
                        {
                            if (!verbName.StartsWith(CustomVerbPrefix, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            string id = verbName.Substring(CustomVerbPrefix.Length);
                            if (string.IsNullOrWhiteSpace(id))
                            {
                                continue;
                            }

                            using (var itemKey = shellKey.OpenSubKey(verbName, false))
                            {
                                if (itemKey == null)
                                {
                                    continue;
                                }

                                bool isEnabled = itemKey.GetValue("LegacyDisable") == null &&
                                                 itemKey.GetValue("HideBasedOnVelocityId") == null;

                                if (map.TryGetValue(id, out var existing))
                                {
                                    existing.Scenes |= scene.Flag;
                                    existing.IsEnabled = existing.IsEnabled || isEnabled;
                                    continue;
                                }

                                CustomContextMenuDefinition def = null;
                                string metaJson = itemKey.GetValue(CustomMetaValueName) as string;
                                if (!string.IsNullOrWhiteSpace(metaJson))
                                {
                                    try
                                    {
                                        def = JsonConvert.DeserializeObject<CustomContextMenuDefinition>(metaJson);
                                    }
                                    catch
                                    {
                                    }
                                }

                                if (def == null)
                                {
                                    string cmdText = null;
                                    using (var cmdKey = itemKey.OpenSubKey("command", false))
                                    {
                                        cmdText = cmdKey?.GetValue(string.Empty) as string;
                                    }

                                    def = new CustomContextMenuDefinition
                                    {
                                        Id = id,
                                        DisplayName = (itemKey.GetValue("MUIVerb") as string) ?? (itemKey.GetValue(string.Empty) as string) ?? id,
                                        TargetExecutable = ContextMenuRegistryHelper.ExtractFilePathFromCommand(cmdText) ?? string.Empty,
                                        Arguments = string.Empty,
                                        IconPath = itemKey.GetValue("Icon") as string,
                                        RunAsAdmin = itemKey.GetValue("HasLUAShield") != null,
                                        ShiftOnly = itemKey.GetValue("Extended") != null,
                                        Position = ParsePosition(itemKey.GetValue("Position") as string)
                                    };
                                }

                                def.Id = id;
                                def.Scenes |= scene.Flag;
                                def.IsEnabled = isEnabled;
                                map[id] = def;
                            }
                        }
                    }
                }
            }

            return map.Values
                .OrderBy(d => d.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        public async Task<ContextMenuActionResult> SaveAsync(
            CustomContextMenuDefinition def,
            bool replaceSystemTerminal,
            ContextMenuBackupStore backupStore)
        {
            if (def == null)
            {
                return ContextMenuActionResult.Fail("配置无效。");
            }
            if (string.IsNullOrWhiteSpace(def.DisplayName))
            {
                return ContextMenuActionResult.Fail("请填写菜单名称。");
            }
            if (string.IsNullOrWhiteSpace(def.TargetExecutable))
            {
                return ContextMenuActionResult.Fail("请填写或选择目标程序路径。");
            }

            var scenePaths = GetSceneClassPaths(def.Scenes);
            if (scenePaths.Count == 0)
            {
                return ContextMenuActionResult.Fail("请至少选择一个生效位置。");
            }

            bool isNew = string.IsNullOrWhiteSpace(def.Id);
            if (isNew)
            {
                def.Id = Guid.NewGuid().ToString("N").Substring(0, 12);
            }

            bool didBlockTerminal = false;
            bool needsRestart = false;
            var writtenPaths = new List<string>();

            try
            {
                await Task.Run(() =>
                {
                    string verbName = CustomVerbPrefix + def.Id;
                    string commandLine = BuildShellCommand(def);
                    string iconValue = string.IsNullOrWhiteSpace(def.IconPath)
                        ? def.TargetExecutable.Trim().Trim('"')
                        : def.IconPath.Trim();

                    if (replaceSystemTerminal)
                    {
                        if (!IsSystemWindowsTerminalBlocked())
                        {
                            ContextMenuRegistryHelper.SetBlockedClsid(ContextMenuHive.CurrentUser, WindowsTerminalClsid, true);
                            didBlockTerminal = true;
                            needsRestart = true;
                        }
                        def.ReplacedSystemClsid = WindowsTerminalClsid;
                        def.ReplacedSystemName = "在终端中打开";
                    }
                    else if (string.Equals(def.ReplacedSystemClsid, WindowsTerminalClsid, StringComparison.OrdinalIgnoreCase))
                    {
                        // 用户编辑时取消了替换原版终端勾选
                        ContextMenuRegistryHelper.SetBlockedClsid(ContextMenuHive.CurrentUser, WindowsTerminalClsid, false);
                        def.ReplacedSystemClsid = null;
                        def.ReplacedSystemName = null;
                        needsRestart = true;
                    }

                    string metaJson = JsonConvert.SerializeObject(def);
                    var activeSet = new HashSet<string>(scenePaths, StringComparer.OrdinalIgnoreCase);

                    // 清理未勾选的旧场景键
                    foreach (var s in AllScenes)
                    {
                        if (!activeSet.Contains(s.ClassPath))
                        {
                            string oldPath = ClassesPrefix + s.ClassPath + @"\shell\" + verbName;
                            ContextMenuRegistryHelper.DeleteSubKeyTreeSafe(ContextMenuHive.CurrentUser, oldPath, throwOnError: false);
                        }
                    }

                    // 写入当前勾选场景
                    using (var baseKey = ContextMenuRegistryHelper.OpenBaseKey(ContextMenuHive.CurrentUser))
                    {
                        foreach (string classPath in scenePaths)
                        {
                            string subKeyPath = ClassesPrefix + classPath + @"\shell\" + verbName;
                            writtenPaths.Add(subKeyPath);

                            using (var itemKey = baseKey.CreateSubKey(subKeyPath, true))
                            {
                                if (itemKey == null)
                                {
                                    throw new InvalidOperationException("无法写入注册表键: " + subKeyPath);
                                }

                                itemKey.SetValue(string.Empty, def.DisplayName.Trim(), RegistryValueKind.String);
                                itemKey.SetValue("MUIVerb", def.DisplayName.Trim(), RegistryValueKind.String);
                                itemKey.SetValue("Icon", iconValue, RegistryValueKind.String);
                                itemKey.SetValue(CustomMetaValueName, metaJson, RegistryValueKind.String);

                                if (def.RunAsAdmin)
                                {
                                    itemKey.SetValue("HasLUAShield", string.Empty, RegistryValueKind.String);
                                }
                                else
                                {
                                    itemKey.DeleteValue("HasLUAShield", false);
                                }

                                if (def.ShiftOnly)
                                {
                                    itemKey.SetValue("Extended", string.Empty, RegistryValueKind.String);
                                }
                                else
                                {
                                    itemKey.DeleteValue("Extended", false);
                                }

                                if (def.Position == CustomContextMenuPosition.Top)
                                {
                                    itemKey.SetValue("Position", "Top", RegistryValueKind.String);
                                }
                                else if (def.Position == CustomContextMenuPosition.Bottom)
                                {
                                    itemKey.SetValue("Position", "Bottom", RegistryValueKind.String);
                                }
                                else
                                {
                                    itemKey.DeleteValue("Position", false);
                                }

                                if (def.IsEnabled)
                                {
                                    itemKey.DeleteValue("HideBasedOnVelocityId", false);
                                    itemKey.DeleteValue("LegacyDisable", false);
                                    itemKey.DeleteValue("ProgrammaticAccessOnly", false);
                                }
                                else
                                {
                                    itemKey.SetValue("HideBasedOnVelocityId", 0x639bc8, RegistryValueKind.DWord);
                                    itemKey.SetValue("LegacyDisable", string.Empty, RegistryValueKind.String);
                                    itemKey.SetValue("ProgrammaticAccessOnly", string.Empty, RegistryValueKind.String);
                                }

                                using (var cmdKey = itemKey.CreateSubKey("command", true))
                                {
                                    cmdKey?.SetValue(string.Empty, commandLine, RegistryValueKind.String);
                                }
                            }
                        }
                    }

                    if (backupStore != null && (isNew || didBlockTerminal))
                    {
                        backupStore.RecordCustomItemCreated(
                            def.DisplayName.Trim(),
                            writtenPaths,
                            didBlockTerminal ? WindowsTerminalClsid : null);
                    }
                });

                string msg = isNew
                    ? $"已添加自定义右键菜单「{def.DisplayName.Trim()}」"
                    : $"已更新自定义右键菜单「{def.DisplayName.Trim()}」";
                if (didBlockTerminal)
                {
                    msg += "，并已屏蔽系统原版「在终端中打开」（重启资源管理器后完全生效）";
                }
                else if (needsRestart)
                {
                    msg += "（重启资源管理器后生效）";
                }

                return ContextMenuActionResult.Ok(msg, needsRestart);
            }
            catch (Exception ex)
            {
                return ContextMenuActionResult.Fail("保存失败: " + ex.Message);
            }
        }

        public async Task<ContextMenuActionResult> SetEnabledAsync(CustomContextMenuDefinition def, bool enable)
        {
            if (def == null || string.IsNullOrWhiteSpace(def.Id))
            {
                return ContextMenuActionResult.Fail("条目无效。");
            }

            try
            {
                await Task.Run(() =>
                {
                    def.IsEnabled = enable;
                    string metaJson = JsonConvert.SerializeObject(def);
                    string verbName = CustomVerbPrefix + def.Id;

                    using (var baseKey = ContextMenuRegistryHelper.OpenBaseKey(ContextMenuHive.CurrentUser))
                    {
                        foreach (var s in AllScenes)
                        {
                            string subKeyPath = ClassesPrefix + s.ClassPath + @"\shell\" + verbName;
                            using (var existing = baseKey.OpenSubKey(subKeyPath, true))
                            {
                                if (existing == null)
                                {
                                    continue;
                                }

                                existing.SetValue(CustomMetaValueName, metaJson, RegistryValueKind.String);
                            }

                            var op = new ContextMenuOpItem
                            {
                                OpType = ContextMenuOpType.SetEnabled,
                                Hive = ContextMenuHive.CurrentUser,
                                EntryKind = ContextMenuEntryKind.ClassicShell,
                                RegistrySubKeyPath = subKeyPath,
                                Enable = enable
                            };
                            ContextMenuRegistryHelper.ExecuteOpLocal(op);
                        }
                    }
                });

                return ContextMenuActionResult.Ok(enable ? $"已启用「{def.DisplayName}」" : $"已禁用「{def.DisplayName}」");
            }
            catch (Exception ex)
            {
                return ContextMenuActionResult.Fail("操作失败: " + ex.Message);
            }
        }

        public async Task<ContextMenuActionResult> DeleteAsync(CustomContextMenuDefinition def, bool restoreReplacedSystem)
        {
            if (def == null || string.IsNullOrWhiteSpace(def.Id))
            {
                return ContextMenuActionResult.Fail("条目无效。");
            }

            bool restoredSystem = false;
            try
            {
                await Task.Run(() =>
                {
                    string verbName = CustomVerbPrefix + def.Id;
                    foreach (var s in AllScenes)
                    {
                        string subKeyPath = ClassesPrefix + s.ClassPath + @"\shell\" + verbName;
                        ContextMenuRegistryHelper.DeleteSubKeyTreeSafe(ContextMenuHive.CurrentUser, subKeyPath, throwOnError: false);
                    }

                    if (restoreReplacedSystem && !string.IsNullOrWhiteSpace(def.ReplacedSystemClsid))
                    {
                        ContextMenuRegistryHelper.SetBlockedClsid(ContextMenuHive.CurrentUser, def.ReplacedSystemClsid, false);
                        restoredSystem = true;
                    }
                });

                string msg = $"已删除自定义菜单「{def.DisplayName}」";
                if (restoredSystem)
                {
                    msg += "，并已恢复系统原版「在终端中打开」（重启资源管理器后生效）";
                }
                return ContextMenuActionResult.Ok(msg, restoredSystem);
            }
            catch (Exception ex)
            {
                return ContextMenuActionResult.Fail("删除失败: " + ex.Message);
            }
        }

        private static string BuildShellCommand(CustomContextMenuDefinition def)
        {
            string exe = def.TargetExecutable.Trim().Trim('"');
            string argsTemplate = (def.Arguments ?? string.Empty).Trim();

            if (def.RunAsAdmin)
            {
                string selfExe = Process.GetCurrentProcess().MainModule.FileName;
                var spec = new LaunchAdminSpec
                {
                    TargetExe = exe,
                    ArgumentsTemplate = argsTemplate
                };
                string specBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(spec)));
                // --raw-path=%V 置于末尾且不加引号，规避 C:\ 盘根目录尾随反斜杠吞掉引号的问题
                return $"\"{selfExe}\" {LaunchAdminCliArg} --spec {specBase64} --raw-path=%V";
            }

            return string.IsNullOrEmpty(argsTemplate)
                ? $"\"{exe}\""
                : $"\"{exe}\" {argsTemplate}";
        }

        private static CustomContextMenuPosition ParsePosition(string value)
        {
            if (string.Equals(value, "Top", StringComparison.OrdinalIgnoreCase))
            {
                return CustomContextMenuPosition.Top;
            }
            if (string.Equals(value, "Bottom", StringComparison.OrdinalIgnoreCase))
            {
                return CustomContextMenuPosition.Bottom;
            }
            return CustomContextMenuPosition.Default;
        }
    }
}
