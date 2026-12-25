using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace EarTrumpet.DataModel.ContextMenu
{
    public sealed class ContextMenuBackupStore
    {
        private readonly object _lock = new object();

        public string RootDirectory { get; }
        public string RegBackupDirectory { get; }
        public string FileBackupDirectory { get; }
        public string HistoryFilePath { get; }

        public ContextMenuBackupStore(string customRootDirectory = null)
        {
            RootDirectory = string.IsNullOrWhiteSpace(customRootDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ToneLux", "ContextMenuBackups")
                : customRootDirectory;
            RegBackupDirectory = Path.Combine(RootDirectory, "reg");
            FileBackupDirectory = Path.Combine(RootDirectory, "files");
            HistoryFilePath = Path.Combine(RootDirectory, "history.json");
        }

        public List<ContextMenuBackupRecord> LoadHistory()
        {
            lock (_lock)
            {
                return LoadHistoryUnsafe()
                    .OrderByDescending(r => r.TimestampUtc)
                    .ToList();
            }
        }

        public ContextMenuBackupRecord RecordToggle(ContextMenuEntry entry, bool previousEnabled, bool targetEnabled)
        {
            var extraPaths = entry.AdditionalRegistrySubKeyPaths != null && entry.AdditionalRegistrySubKeyPaths.Count > 0
                ? new List<string>(entry.AdditionalRegistrySubKeyPaths)
                : null;

            var record = new ContextMenuBackupRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                TimestampUtc = DateTime.UtcNow,
                DisplayName = entry.DisplayName,
                Category = entry.Category,
                EntryKind = entry.Kind,
                ActionKind = ContextMenuBackupActionKind.ToggleState,
                Hive = entry.Hive,
                RegistrySubKeyPath = entry.RegistrySubKeyPath,
                AdditionalRegistrySubKeyPaths = extraPaths,
                Clsid = entry.Clsid,
                OriginalFilePath = entry.FilePath,
                PreviousEnabled = previousEnabled,
                TargetEnabled = targetEnabled,
                IsRestored = false
            };

            AddRecord(record);
            return record;
        }

        public ContextMenuBackupRecord RecordWin11ClassicToggle(bool previousEnabled, bool targetEnabled)
        {
            var record = new ContextMenuBackupRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                TimestampUtc = DateTime.UtcNow,
                DisplayName = "Win11 经典右键菜单",
                Category = ContextMenuCategory.Win11Modern,
                EntryKind = ContextMenuEntryKind.Win11PackagedCom,
                ActionKind = ContextMenuBackupActionKind.ToggleWin11ClassicMenu,
                Hive = ContextMenuHive.CurrentUser,
                RegistrySubKeyPath = ContextMenuRegistryHelper.Win11ClassicClsidSubKey,
                PreviousEnabled = previousEnabled,
                TargetEnabled = targetEnabled,
                IsRestored = false
            };

            AddRecord(record);
            return record;
        }

        public ContextMenuBackupRecord RecordCustomItemCreated(string displayName, List<string> subKeyPaths, string replacedSystemClsid)
        {
            string primaryPath = subKeyPaths != null && subKeyPaths.Count > 0 ? subKeyPaths[0] : null;
            List<string> extraPaths = subKeyPaths != null && subKeyPaths.Count > 1
                ? subKeyPaths.Skip(1).ToList()
                : null;

            var record = new ContextMenuBackupRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                TimestampUtc = DateTime.UtcNow,
                DisplayName = displayName,
                Category = ContextMenuCategory.Background,
                EntryKind = ContextMenuEntryKind.ClassicShell,
                ActionKind = ContextMenuBackupActionKind.CreateCustomItem,
                Hive = ContextMenuHive.CurrentUser,
                RegistrySubKeyPath = primaryPath,
                AdditionalRegistrySubKeyPaths = extraPaths,
                Clsid = replacedSystemClsid,
                PreviousEnabled = false,
                TargetEnabled = true,
                IsRestored = false
            };

            AddRecord(record);
            return record;
        }

        public ContextMenuBackupRecord CreateRegistryDeleteBackup(ContextMenuEntry entry)
        {
            Directory.CreateDirectory(RegBackupDirectory);
            string safeName = SanitizeFileName(entry.DisplayName);
            string fileName = DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + safeName + "_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".reg";
            string regFilePath = Path.Combine(RegBackupDirectory, fileName);

            bool exported = ContextMenuRegistryHelper.ExportKeyTreesToRegFile(entry.Hive, entry.GetAllRegistrySubKeyPaths(), regFilePath);
            if (!exported || !File.Exists(regFilePath) || new FileInfo(regFilePath).Length == 0)
            {
                throw new InvalidOperationException("自动导出注册表备份失败，已中止删除以防数据丢失。");
            }

            var extraPaths = entry.AdditionalRegistrySubKeyPaths != null && entry.AdditionalRegistrySubKeyPaths.Count > 0
                ? new List<string>(entry.AdditionalRegistrySubKeyPaths)
                : null;

            return new ContextMenuBackupRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                TimestampUtc = DateTime.UtcNow,
                DisplayName = entry.DisplayName,
                Category = entry.Category,
                EntryKind = entry.Kind,
                ActionKind = ContextMenuBackupActionKind.DeleteRegistry,
                Hive = entry.Hive,
                RegistrySubKeyPath = entry.RegistrySubKeyPath,
                AdditionalRegistrySubKeyPaths = extraPaths,
                Clsid = entry.Clsid,
                OriginalFilePath = entry.FilePath,
                BackupFilePath = regFilePath,
                PreviousEnabled = entry.IsEnabled,
                TargetEnabled = false,
                IsRestored = false
            };
        }

        public ContextMenuBackupRecord CreateFileDeleteBackup(ContextMenuEntry entry)
        {
            if (string.IsNullOrWhiteSpace(entry.FilePath) || !File.Exists(entry.FilePath))
            {
                throw new FileNotFoundException("找不到要删除的文件", entry.FilePath);
            }

            Directory.CreateDirectory(FileBackupDirectory);
            string origName = Path.GetFileName(entry.FilePath);
            string backupName = DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 6) + "_" + origName;
            string backupPath = Path.Combine(FileBackupDirectory, backupName);
            File.Copy(entry.FilePath, backupPath, overwrite: true);

            if (!File.Exists(backupPath))
            {
                throw new InvalidOperationException("文件备份失败，已中止删除。");
            }

            return new ContextMenuBackupRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                TimestampUtc = DateTime.UtcNow,
                DisplayName = entry.DisplayName,
                Category = entry.Category,
                EntryKind = entry.Kind,
                ActionKind = ContextMenuBackupActionKind.DeleteFile,
                Hive = ContextMenuHive.FileSystem,
                OriginalFilePath = entry.FilePath,
                BackupFilePath = backupPath,
                PreviousEnabled = entry.IsEnabled,
                TargetEnabled = false,
                IsRestored = false
            };
        }

        public void AddRecord(ContextMenuBackupRecord record)
        {
            if (record == null)
            {
                return;
            }

            lock (_lock)
            {
                var list = LoadHistoryUnsafe();
                list.Add(record);
                SaveHistoryUnsafe(list);
            }
        }

        public void MarkRestored(IEnumerable<string> recordIds)
        {
            if (recordIds == null)
            {
                return;
            }

            var idSet = new HashSet<string>(recordIds, StringComparer.OrdinalIgnoreCase);
            if (idSet.Count == 0)
            {
                return;
            }

            lock (_lock)
            {
                var list = LoadHistoryUnsafe();
                DateTime now = DateTime.UtcNow;
                bool changed = false;
                foreach (var rec in list)
                {
                    if (idSet.Contains(rec.Id) && !rec.IsRestored)
                    {
                        rec.IsRestored = true;
                        rec.RestoredAtUtc = now;
                        changed = true;
                    }
                }

                if (changed)
                {
                    SaveHistoryUnsafe(list);
                }
            }
        }

        public void OpenBackupFolder()
        {
            Directory.CreateDirectory(RootDirectory);
            ContextMenuNative.OpenFileLocation(RootDirectory);
        }

        private List<ContextMenuBackupRecord> LoadHistoryUnsafe()
        {
            try
            {
                if (!File.Exists(HistoryFilePath))
                {
                    return new List<ContextMenuBackupRecord>();
                }

                string json = File.ReadAllText(HistoryFilePath);
                if (string.IsNullOrWhiteSpace(json))
                {
                    return new List<ContextMenuBackupRecord>();
                }

                return JsonConvert.DeserializeObject<List<ContextMenuBackupRecord>>(json) ?? new List<ContextMenuBackupRecord>();
            }
            catch
            {
                return new List<ContextMenuBackupRecord>();
            }
        }

        private void SaveHistoryUnsafe(List<ContextMenuBackupRecord> records)
        {
            Directory.CreateDirectory(RootDirectory);
            string tmpPath = HistoryFilePath + ".tmp";
            string json = JsonConvert.SerializeObject(records, Formatting.Indented);
            File.WriteAllText(tmpPath, json);
            if (File.Exists(HistoryFilePath))
            {
                File.Replace(tmpPath, HistoryFilePath, null);
            }
            else
            {
                File.Move(tmpPath, HistoryFilePath);
            }
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return "item";
            }

            char[] invalid = Path.GetInvalidFileNameChars();
            var chars = new char[Math.Min(name.Length, 32)];
            for (int i = 0; i < chars.Length; i++)
            {
                char c = name[i];
                chars[i] = Array.IndexOf(invalid, c) >= 0 || char.IsWhiteSpace(c) ? '_' : c;
            }
            return new string(chars).Trim('_');
        }
    }
}
