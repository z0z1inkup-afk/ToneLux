using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace EarTrumpet.DataModel.ContextMenu
{
    public sealed class ContextMenuService
    {
        public const string ElevatedCliArg = "--context-menu-op";

        private readonly ContextMenuScanner _scanner;
        private readonly ContextMenuBackupStore _backupStore;

        public ContextMenuBackupStore BackupStore => _backupStore;

        public ContextMenuService()
            : this(new ContextMenuScanner(), new ContextMenuBackupStore())
        {
        }

        public ContextMenuService(ContextMenuScanner scanner, ContextMenuBackupStore backupStore)
        {
            _scanner = scanner;
            _backupStore = backupStore;
        }

        public static bool IsRunningAsAdministrator()
        {
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    var principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        public static bool TryHandleElevatedCli(string[] args, out int exitCode)
        {
            if (CustomContextMenuService.TryHandleLaunchAdminCli(args, out exitCode))
            {
                return true;
            }

            exitCode = 0;
            if (args == null || args.Length < 3 ||
                !string.Equals(args[0], ElevatedCliArg, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string reqPath = args[1];
            string resPath = args[2];
            var response = new ContextMenuBatchResponse();

            try
            {
                string json = File.ReadAllText(reqPath);
                var request = JsonConvert.DeserializeObject<ContextMenuBatchRequest>(json);
                if (request == null || request.Operations == null)
                {
                    response.AllSucceeded = false;
                    response.ErrorMessage = "无效的操作请求。";
                    exitCode = 1;
                }
                else
                {
                    bool allOk = true;
                    for (int i = 0; i < request.Operations.Count; i++)
                    {
                        var op = request.Operations[i];
                        var itemRes = new ContextMenuOpResult { Index = i, Success = true };
                        try
                        {
                            ContextMenuRegistryHelper.ExecuteOpLocal(op);
                        }
                        catch (Exception ex)
                        {
                            allOk = false;
                            itemRes.Success = false;
                            itemRes.ErrorMessage = ex.Message;
                        }
                        response.Results.Add(itemRes);
                    }

                    response.AllSucceeded = allOk;
                    if (!allOk)
                    {
                        response.ErrorMessage = response.Results.FirstOrDefault(r => !r.Success)?.ErrorMessage;
                    }
                    exitCode = allOk ? 0 : 2;
                }
            }
            catch (Exception ex)
            {
                response.AllSucceeded = false;
                response.ErrorMessage = ex.Message;
                exitCode = 3;
            }

            try
            {
                File.WriteAllText(resPath, JsonConvert.SerializeObject(response));
            }
            catch
            {
            }

            return true;
        }

        public Task<List<ContextMenuEntry>> ScanAsync(CancellationToken ct) => _scanner.ScanAllAsync(ct);

        public bool IsWin11() => ContextMenuNative.IsWindows11();

        public bool IsWin11ClassicMenuEnabled() => ContextMenuRegistryHelper.IsWin11ClassicMenuEnabled();

        public IReadOnlyList<ContextMenuBackupRecord> GetBackupHistory() => _backupStore.LoadHistory();

        public void OpenBackupFolder() => _backupStore.OpenBackupFolder();

        public void RestartExplorer() => ContextMenuNative.RestartExplorer();

        public async Task<ContextMenuActionResult> SetWin11ClassicMenuAsync(bool enable)
        {
            bool prev = IsWin11ClassicMenuEnabled();
            var op = new ContextMenuOpItem
            {
                OpType = ContextMenuOpType.SetWin11ClassicMenu,
                Hive = ContextMenuHive.CurrentUser,
                Enable = enable
            };

            try
            {
                await Task.Run(() => ContextMenuRegistryHelper.ExecuteOpLocal(op));
                _backupStore.RecordWin11ClassicToggle(prev, enable);
                return ContextMenuActionResult.Ok(
                    enable ? "已切换为 Win11 经典右键菜单，重启资源管理器后生效。" : "已恢复 Win11 默认现代右键菜单，重启资源管理器后生效。",
                    needsRestart: true);
            }
            catch (Exception ex)
            {
                return ContextMenuActionResult.Fail("切换失败: " + ex.Message);
            }
        }

        public async Task<ContextMenuActionResult> SetEntryEnabledAsync(ContextMenuEntry entry, bool enable)
        {
            if (entry == null)
            {
                return ContextMenuActionResult.Fail("条目无效。");
            }

            bool prev = entry.IsEnabled;
            if (entry.Kind == ContextMenuEntryKind.SendTo)
            {
                try
                {
                    await Task.Run(() => SetSendToEnabled(entry.FilePath, enable));
                    entry.IsEnabled = enable;
                    _backupStore.RecordToggle(entry, prev, enable);
                    return ContextMenuActionResult.Ok(enable ? "已启用「" + entry.DisplayName + "」" : "已禁用「" + entry.DisplayName + "」");
                }
                catch (Exception ex)
                {
                    return ContextMenuActionResult.Fail("操作失败: " + ex.Message);
                }
            }

            var ops = BuildToggleOps(entry, enable);
            var execRes = await ExecuteRegistryOpsAsync(ops, entry.RequiresAdmin);
            if (!execRes.AllSucceeded)
            {
                return execRes.CancelledByUser
                    ? ContextMenuActionResult.Cancelled()
                    : ContextMenuActionResult.Fail("操作失败: " + execRes.ErrorMessage);
            }

            SyncEntryPathAfterToggle(entry, enable);
            entry.IsEnabled = enable;
            _backupStore.RecordToggle(entry, prev, enable);

            string msg = enable ? "已启用「" + entry.DisplayName + "」" : "已禁用「" + entry.DisplayName + "」";
            if (entry.AdditionalRegistrySubKeyPaths != null && entry.AdditionalRegistrySubKeyPaths.Count > 0)
            {
                msg += $"（已同步 {1 + entry.AdditionalRegistrySubKeyPaths.Count} 个格式注册表项）";
            }
            if (entry.RequiresExplorerRestart)
            {
                msg += "（重启资源管理器后生效）";
            }
            return ContextMenuActionResult.Ok(msg, entry.RequiresExplorerRestart);
        }

        public async Task<ContextMenuActionResult> DeleteEntryAsync(ContextMenuEntry entry, bool createBackup = true)
        {
            if (entry == null)
            {
                return ContextMenuActionResult.Fail("条目无效。");
            }

            if (entry.IsProtected)
            {
                return ContextMenuActionResult.Fail("该项为系统核心右键菜单，已受保护禁止彻底删除（可使用开关禁用）。");
            }

            if (entry.Kind == ContextMenuEntryKind.Win11PackagedCom)
            {
                return await SetEntryEnabledAsync(entry, false);
            }

            if (entry.Kind == ContextMenuEntryKind.SendTo)
            {
                try
                {
                    await Task.Run(() =>
                    {
                        if (createBackup)
                        {
                            var rec = _backupStore.CreateFileDeleteBackup(entry);
                            File.Delete(entry.FilePath);
                            _backupStore.AddRecord(rec);
                        }
                        else
                        {
                            File.Delete(entry.FilePath);
                        }
                    });
                    return ContextMenuActionResult.Ok(
                        createBackup
                            ? "已彻底删除「" + entry.DisplayName + "」，原文件已自动备份。"
                            : "已彻底删除「" + entry.DisplayName + "」（未备份）。");
                }
                catch (Exception ex)
                {
                    return ContextMenuActionResult.Fail("删除失败: " + ex.Message);
                }
            }

            ContextMenuBackupRecord regBackup = null;
            if (createBackup)
            {
                try
                {
                    regBackup = await Task.Run(() => _backupStore.CreateRegistryDeleteBackup(entry));
                }
                catch (Exception ex)
                {
                    return ContextMenuActionResult.Fail(ex.Message);
                }
            }

            var ops = BuildDeleteOps(entry);
            var execRes = await ExecuteRegistryOpsAsync(ops, entry.Hive == ContextMenuHive.LocalMachine);
            if (!execRes.AllSucceeded)
            {
                return execRes.CancelledByUser
                    ? ContextMenuActionResult.Cancelled()
                    : ContextMenuActionResult.Fail("删除失败: " + execRes.ErrorMessage);
            }

            if (createBackup && regBackup != null)
            {
                _backupStore.AddRecord(regBackup);
            }

            string msg = createBackup
                ? "已彻底删除「" + entry.DisplayName + "」，注册表已自动备份至本地 .reg。"
                : "已彻底删除「" + entry.DisplayName + "」（未备份）。";
            if (entry.RequiresExplorerRestart)
            {
                msg += "（重启资源管理器后生效）";
            }
            return ContextMenuActionResult.Ok(msg, entry.RequiresExplorerRestart);
        }

        public async Task<ContextMenuActionResult> SetEntriesEnabledBatchAsync(IEnumerable<ContextMenuEntry> entries, bool enable)
        {
            var targets = (entries ?? Enumerable.Empty<ContextMenuEntry>())
                .Where(e => e != null && !e.IsProtected && e.IsEnabled != enable)
                .ToList();

            string verbText = enable ? "启用" : "禁用";
            if (targets.Count == 0)
            {
                return ContextMenuActionResult.Ok($"当前没有需要{verbText}的项目。");
            }

            int changedCount = 0;
            bool needsRestart = false;
            var errors = new List<string>();
            var hklmEntries = new List<Tuple<ContextMenuEntry, int, int>>();
            var hklmBatchOps = new List<ContextMenuOpItem>();

            foreach (var entry in targets)
            {
                if (entry.Kind == ContextMenuEntryKind.SendTo)
                {
                    try
                    {
                        await Task.Run(() => SetSendToEnabled(entry.FilePath, enable));
                        bool prev = entry.IsEnabled;
                        entry.IsEnabled = enable;
                        _backupStore.RecordToggle(entry, prev, enable);
                        changedCount++;
                    }
                    catch (Exception ex)
                    {
                        errors.Add(entry.DisplayName + ": " + ex.Message);
                    }
                    continue;
                }

                var entryOps = BuildToggleOps(entry, enable);
                if (entry.RequiresAdmin)
                {
                    int startIdx = hklmBatchOps.Count;
                    hklmBatchOps.AddRange(entryOps);
                    hklmEntries.Add(Tuple.Create(entry, startIdx, entryOps.Count));
                }
                else
                {
                    var res = await ExecuteRegistryOpsAsync(entryOps, requiresAdmin: false);
                    if (res.AllSucceeded)
                    {
                        bool prev = entry.IsEnabled;
                        SyncEntryPathAfterToggle(entry, enable);
                        entry.IsEnabled = enable;
                        _backupStore.RecordToggle(entry, prev, enable);
                        changedCount++;
                        if (entry.RequiresExplorerRestart)
                        {
                            needsRestart = true;
                        }
                    }
                    else
                    {
                        errors.Add(entry.DisplayName + ": " + res.ErrorMessage);
                    }
                }
            }

            if (hklmBatchOps.Count > 0)
            {
                var batchRes = await ExecuteRegistryOpsAsync(hklmBatchOps, requiresAdmin: true);
                if (batchRes.CancelledByUser)
                {
                    return changedCount > 0
                        ? ContextMenuActionResult.Ok($"已{verbText} {changedCount} 项用户级菜单；系统级菜单因取消授权未{verbText}。", needsRestart)
                        : ContextMenuActionResult.Cancelled();
                }

                foreach (var slice in hklmEntries)
                {
                    var entry = slice.Item1;
                    if (AreRangeOpsSucceeded(batchRes, slice.Item2, slice.Item3, out string err))
                    {
                        bool prev = entry.IsEnabled;
                        SyncEntryPathAfterToggle(entry, enable);
                        entry.IsEnabled = enable;
                        _backupStore.RecordToggle(entry, prev, enable);
                        changedCount++;
                        if (entry.RequiresExplorerRestart)
                        {
                            needsRestart = true;
                        }
                    }
                    else
                    {
                        errors.Add(entry.DisplayName + ": " + err);
                    }
                }
            }

            if (errors.Count > 0)
            {
                return ContextMenuActionResult.Fail($"已{verbText} {changedCount} 项，{errors.Count} 项失败：" + errors[0]);
            }

            return ContextMenuActionResult.Ok(
                $"已{verbText} {changedCount} 个右键菜单项并自动记录备份（可随时一键还原）" + (needsRestart ? "，重启资源管理器后生效。" : "。"),
                needsRestart);
        }

        private static List<ContextMenuOpItem> BuildToggleOps(ContextMenuEntry entry, bool enable)
        {
            if (entry.Kind == ContextMenuEntryKind.Win11PackagedCom)
            {
                return new List<ContextMenuOpItem>
                {
                    new ContextMenuOpItem
                    {
                        OpType = ContextMenuOpType.SetEnabled,
                        Hive = entry.Hive,
                        EntryKind = entry.Kind,
                        RegistrySubKeyPath = entry.RegistrySubKeyPath,
                        Clsid = entry.Clsid,
                        Enable = enable,
                        IsProtectedOpenNewWindow = false
                    }
                };
            }

            var ops = new List<ContextMenuOpItem>();
            foreach (string path in entry.GetAllRegistrySubKeyPaths())
            {
                ops.Add(new ContextMenuOpItem
                {
                    OpType = ContextMenuOpType.SetEnabled,
                    Hive = entry.Hive,
                    EntryKind = entry.Kind,
                    RegistrySubKeyPath = path,
                    Clsid = entry.Clsid,
                    Enable = enable,
                    IsProtectedOpenNewWindow = ContextMenuRegistryHelper.IsOpenNewWindowPath(path)
                });
            }
            return ops;
        }

        private static List<ContextMenuOpItem> BuildDeleteOps(ContextMenuEntry entry)
        {
            var ops = new List<ContextMenuOpItem>();
            foreach (string path in entry.GetAllRegistrySubKeyPaths())
            {
                ops.Add(new ContextMenuOpItem
                {
                    OpType = ContextMenuOpType.DeleteRegistryTree,
                    Hive = entry.Hive,
                    EntryKind = entry.Kind,
                    RegistrySubKeyPath = path
                });
            }
            return ops;
        }

        private static bool AreRangeOpsSucceeded(ContextMenuBatchResponse batchRes, int startIndex, int count, out string errorMessage)
        {
            errorMessage = null;
            if (count <= 0)
            {
                return true;
            }

            for (int i = startIndex; i < startIndex + count; i++)
            {
                var r = batchRes.Results.FirstOrDefault(x => x.Index == i);
                if (r == null || !r.Success)
                {
                    errorMessage = r?.ErrorMessage ?? batchRes.ErrorMessage ?? "未知错误";
                    return false;
                }
            }
            return true;
        }

        private static void SyncEntryPathAfterToggle(ContextMenuEntry entry, bool enable)
        {
            if (entry.Kind == ContextMenuEntryKind.ClassicShellEx)
            {
                entry.RegistrySubKeyPath = ContextMenuRegistryHelper.ToggleHandlerFolder(entry.RegistrySubKeyPath, enable);
                entry.FullRegistryPath = ContextMenuRegistryHelper.BuildFullRegistryPath(entry.Hive, entry.RegistrySubKeyPath);
                if (entry.AdditionalRegistrySubKeyPaths != null)
                {
                    for (int i = 0; i < entry.AdditionalRegistrySubKeyPaths.Count; i++)
                    {
                        entry.AdditionalRegistrySubKeyPaths[i] = ContextMenuRegistryHelper.ToggleHandlerFolder(entry.AdditionalRegistrySubKeyPaths[i], enable);
                    }
                }
            }
            else if (entry.Kind == ContextMenuEntryKind.ShellNew)
            {
                entry.RegistrySubKeyPath = ContextMenuRegistryHelper.ToggleShellNewFolder(entry.RegistrySubKeyPath, enable);
                entry.FullRegistryPath = ContextMenuRegistryHelper.BuildFullRegistryPath(entry.Hive, entry.RegistrySubKeyPath);
                if (entry.AdditionalRegistrySubKeyPaths != null)
                {
                    for (int i = 0; i < entry.AdditionalRegistrySubKeyPaths.Count; i++)
                    {
                        entry.AdditionalRegistrySubKeyPaths[i] = ContextMenuRegistryHelper.ToggleShellNewFolder(entry.AdditionalRegistrySubKeyPaths[i], enable);
                    }
                }
            }
        }

        public async Task<ContextMenuActionResult> CleanupOrphanedEntriesAsync(IEnumerable<ContextMenuEntry> entries, bool createBackup = true)
        {
            var targets = (entries ?? Enumerable.Empty<ContextMenuEntry>())
                .Where(e => e != null && e.IsOrphaned && !e.IsProtected && e.Kind != ContextMenuEntryKind.Win11PackagedCom)
                .ToList();

            if (targets.Count == 0)
            {
                return ContextMenuActionResult.Ok("当前没有可清理的失效残留项。");
            }

            int deletedCount = 0;
            bool needsRestart = false;
            var errors = new List<string>();
            var hklmItems = new List<Tuple<ContextMenuEntry, ContextMenuBackupRecord, int, int>>();
            var hklmBatchOps = new List<ContextMenuOpItem>();

            foreach (var entry in targets)
            {
                if (entry.Kind == ContextMenuEntryKind.SendTo)
                {
                    try
                    {
                        await Task.Run(() =>
                        {
                            if (createBackup)
                            {
                                var rec = _backupStore.CreateFileDeleteBackup(entry);
                                File.Delete(entry.FilePath);
                                _backupStore.AddRecord(rec);
                            }
                            else
                            {
                                File.Delete(entry.FilePath);
                            }
                        });
                        deletedCount++;
                    }
                    catch (Exception ex)
                    {
                        errors.Add(entry.DisplayName + ": " + ex.Message);
                    }
                    continue;
                }

                ContextMenuBackupRecord regBackup = null;
                if (createBackup)
                {
                    try
                    {
                        regBackup = await Task.Run(() => _backupStore.CreateRegistryDeleteBackup(entry));
                    }
                    catch (Exception ex)
                    {
                        errors.Add(entry.DisplayName + ": " + ex.Message);
                        continue;
                    }
                }

                var entryOps = BuildDeleteOps(entry);
                if (entry.Hive == ContextMenuHive.LocalMachine)
                {
                    int startIdx = hklmBatchOps.Count;
                    hklmBatchOps.AddRange(entryOps);
                    hklmItems.Add(Tuple.Create(entry, regBackup, startIdx, entryOps.Count));
                }
                else
                {
                    var res = await ExecuteRegistryOpsAsync(entryOps, requiresAdmin: false);
                    if (res.AllSucceeded)
                    {
                        if (createBackup && regBackup != null)
                        {
                            _backupStore.AddRecord(regBackup);
                        }
                        deletedCount++;
                        if (entry.RequiresExplorerRestart)
                        {
                            needsRestart = true;
                        }
                    }
                    else
                    {
                        errors.Add(entry.DisplayName + ": " + res.ErrorMessage);
                    }
                }
            }

            if (hklmBatchOps.Count > 0)
            {
                var batchRes = await ExecuteRegistryOpsAsync(hklmBatchOps, requiresAdmin: true);
                if (batchRes.CancelledByUser)
                {
                    return deletedCount > 0
                        ? ContextMenuActionResult.Ok($"已清理 {deletedCount} 项用户级残留；系统级残留因取消授权未清理。", needsRestart)
                        : ContextMenuActionResult.Cancelled();
                }

                foreach (var slice in hklmItems)
                {
                    if (AreRangeOpsSucceeded(batchRes, slice.Item3, slice.Item4, out string err))
                    {
                        if (createBackup && slice.Item2 != null)
                        {
                            _backupStore.AddRecord(slice.Item2);
                        }
                        deletedCount++;
                        if (slice.Item1.RequiresExplorerRestart)
                        {
                            needsRestart = true;
                        }
                    }
                    else
                    {
                        errors.Add(slice.Item1.DisplayName + ": " + err);
                    }
                }
            }

            if (errors.Count > 0)
            {
                return ContextMenuActionResult.Fail($"已清理 {deletedCount} 项，{errors.Count} 项失败：" + errors[0]);
            }

            string summary = createBackup
                ? $"已清理 {deletedCount} 个失效残留项并自动备份（可随时一键还原）"
                : $"已直接清理 {deletedCount} 个失效残留项（未备份）";
            return ContextMenuActionResult.Ok(summary + (needsRestart ? "，重启资源管理器后生效。" : "。"), needsRestart);
        }

        public Task<ContextMenuActionResult> ExportEntryRegAsync(ContextMenuEntry entry, string targetPath)
        {
            return Task.Run(() =>
            {
                try
                {
                    bool ok = ContextMenuRegistryHelper.ExportKeyTreesToRegFile(entry.Hive, entry.GetAllRegistrySubKeyPaths(), targetPath);
                    return ok
                        ? ContextMenuActionResult.Ok("已导出注册表备份到: " + targetPath)
                        : ContextMenuActionResult.Fail("目标注册表项不存在，无法导出。");
                }
                catch (Exception ex)
                {
                    return ContextMenuActionResult.Fail("导出失败: " + ex.Message);
                }
            });
        }

        public async Task<ContextMenuActionResult> RestoreRecordAsync(ContextMenuBackupRecord record)
        {
            if (record == null || record.IsRestored)
            {
                return ContextMenuActionResult.Fail("该记录已还原或无效。");
            }

            return await RestoreRecordsBatchAsync(new[] { record });
        }

        public async Task<ContextMenuActionResult> RestoreAllAsync()
        {
            var pending = _backupStore.LoadHistory()
                .Where(r => !r.IsRestored)
                .OrderByDescending(r => r.TimestampUtc)
                .ToList();

            if (pending.Count == 0)
            {
                return ContextMenuActionResult.Ok("当前没有需要还原的记录。");
            }

            return await RestoreRecordsBatchAsync(pending);
        }

        private async Task<ContextMenuActionResult> RestoreRecordsBatchAsync(IEnumerable<ContextMenuBackupRecord> records)
        {
            var recordList = records.ToList();
            var localFileRecords = new List<ContextMenuBackupRecord>();
            var hkcuItems = new List<Tuple<ContextMenuBackupRecord, List<ContextMenuOpItem>>>();
            var hklmSlices = new List<Tuple<ContextMenuBackupRecord, int, int>>();
            var hklmBatchOps = new List<ContextMenuOpItem>();

            foreach (var rec in recordList)
            {
                if (rec.ActionKind == ContextMenuBackupActionKind.DeleteFile)
                {
                    localFileRecords.Add(rec);
                    continue;
                }

                var ops = BuildRestoreOps(rec);
                if (ops == null || ops.Count == 0)
                {
                    continue;
                }

                if (rec.Hive == ContextMenuHive.LocalMachine)
                {
                    int startIdx = hklmBatchOps.Count;
                    hklmBatchOps.AddRange(ops);
                    hklmSlices.Add(Tuple.Create(rec, startIdx, ops.Count));
                }
                else
                {
                    hkcuItems.Add(Tuple.Create(rec, ops));
                }
            }

            var restoredIds = new List<string>();
            var errors = new List<string>();
            bool needsRestart = false;

            // 1. 还原本地 SendTo 文件
            foreach (var rec in localFileRecords)
            {
                try
                {
                    await Task.Run(() =>
                    {
                        if (!File.Exists(rec.BackupFilePath))
                        {
                            throw new FileNotFoundException("备份文件丢失", rec.BackupFilePath);
                        }
                        string dir = Path.GetDirectoryName(rec.OriginalFilePath);
                        if (!string.IsNullOrEmpty(dir))
                        {
                            Directory.CreateDirectory(dir);
                        }
                        File.Copy(rec.BackupFilePath, rec.OriginalFilePath, overwrite: true);
                    });
                    restoredIds.Add(rec.Id);
                }
                catch (Exception ex)
                {
                    errors.Add(rec.DisplayName + ": " + ex.Message);
                }
            }

            // 2. 还原 HKCU 项（免 UAC）
            foreach (var pair in hkcuItems)
            {
                try
                {
                    await Task.Run(() =>
                    {
                        foreach (var op in pair.Item2)
                        {
                            ContextMenuRegistryHelper.ExecuteOpLocal(op);
                        }
                    });
                    restoredIds.Add(pair.Item1.Id);
                    if ((pair.Item1.ActionKind == ContextMenuBackupActionKind.CreateCustomItem && !string.IsNullOrWhiteSpace(pair.Item1.Clsid)) ||
                        (pair.Item1.EntryKind != ContextMenuEntryKind.ClassicShell &&
                         pair.Item1.EntryKind != ContextMenuEntryKind.OpenWith))
                    {
                        needsRestart = true;
                    }
                }
                catch (Exception ex)
                {
                    errors.Add(pair.Item1.DisplayName + ": " + ex.Message);
                }
            }

            // 3. 还原 HKLM 项（合并为单次 UAC 提权批处理）
            if (hklmBatchOps.Count > 0)
            {
                var res = await ExecuteRegistryOpsAsync(hklmBatchOps, requiresAdmin: true);
                if (res.CancelledByUser)
                {
                    _backupStore.MarkRestored(restoredIds);
                    return restoredIds.Count > 0
                        ? ContextMenuActionResult.Ok($"已还原 {restoredIds.Count} 项用户级改动；系统级项目因取消授权未还原。", needsRestart)
                        : ContextMenuActionResult.Cancelled();
                }

                foreach (var slice in hklmSlices)
                {
                    var rec = slice.Item1;
                    if (AreRangeOpsSucceeded(res, slice.Item2, slice.Item3, out string err))
                    {
                        restoredIds.Add(rec.Id);
                        if (rec.EntryKind != ContextMenuEntryKind.ClassicShell &&
                            rec.EntryKind != ContextMenuEntryKind.OpenWith)
                        {
                            needsRestart = true;
                        }
                    }
                    else
                    {
                        errors.Add(rec.DisplayName + ": " + err);
                    }
                }
            }

            _backupStore.MarkRestored(restoredIds);

            if (errors.Count > 0)
            {
                return ContextMenuActionResult.Fail($"已还原 {restoredIds.Count} 项，{errors.Count} 项失败：" + errors[0]);
            }

            return ContextMenuActionResult.Ok(
                $"已成功还原 {restoredIds.Count} 项更改" + (needsRestart ? "（重启资源管理器后生效）" : "。"),
                needsRestart);
        }

        private static List<ContextMenuOpItem> BuildRestoreOps(ContextMenuBackupRecord rec)
        {
            switch (rec.ActionKind)
            {
                case ContextMenuBackupActionKind.ToggleWin11ClassicMenu:
                    return new List<ContextMenuOpItem>
                    {
                        new ContextMenuOpItem
                        {
                            OpType = ContextMenuOpType.SetWin11ClassicMenu,
                            Hive = ContextMenuHive.CurrentUser,
                            Enable = rec.PreviousEnabled
                        }
                    };

                case ContextMenuBackupActionKind.DeleteRegistry:
                    return new List<ContextMenuOpItem>
                    {
                        new ContextMenuOpItem
                        {
                            OpType = ContextMenuOpType.ImportRegFile,
                            Hive = rec.Hive,
                            BackupRegFilePath = rec.BackupFilePath
                        }
                    };

                case ContextMenuBackupActionKind.CreateCustomItem:
                    var customRestoreOps = new List<ContextMenuOpItem>();
                    foreach (string subPath in rec.GetAllRegistrySubKeyPaths())
                    {
                        customRestoreOps.Add(new ContextMenuOpItem
                        {
                            OpType = ContextMenuOpType.DeleteRegistryTree,
                            Hive = ContextMenuHive.CurrentUser,
                            EntryKind = ContextMenuEntryKind.ClassicShell,
                            RegistrySubKeyPath = subPath
                        });
                    }
                    if (!string.IsNullOrWhiteSpace(rec.Clsid))
                    {
                        customRestoreOps.Add(new ContextMenuOpItem
                        {
                            OpType = ContextMenuOpType.SetEnabled,
                            Hive = ContextMenuHive.CurrentUser,
                            EntryKind = ContextMenuEntryKind.Win11PackagedCom,
                            Clsid = rec.Clsid,
                            Enable = true
                        });
                    }
                    return customRestoreOps;

                case ContextMenuBackupActionKind.ToggleState:
                    if (rec.EntryKind == ContextMenuEntryKind.Win11PackagedCom)
                    {
                        return new List<ContextMenuOpItem>
                        {
                            new ContextMenuOpItem
                            {
                                OpType = ContextMenuOpType.SetEnabled,
                                Hive = rec.Hive,
                                EntryKind = rec.EntryKind,
                                RegistrySubKeyPath = rec.RegistrySubKeyPath,
                                Clsid = rec.Clsid,
                                Enable = rec.PreviousEnabled,
                                IsProtectedOpenNewWindow = false
                            }
                        };
                    }

                    var ops = new List<ContextMenuOpItem>();
                    foreach (string rawPath in rec.GetAllRegistrySubKeyPaths())
                    {
                        string currentRegPath = rawPath;
                        if (rec.EntryKind == ContextMenuEntryKind.ClassicShellEx)
                        {
                            currentRegPath = ContextMenuRegistryHelper.ToggleHandlerFolder(currentRegPath, rec.TargetEnabled);
                        }
                        else if (rec.EntryKind == ContextMenuEntryKind.ShellNew)
                        {
                            currentRegPath = ContextMenuRegistryHelper.ToggleShellNewFolder(currentRegPath, rec.TargetEnabled);
                        }

                        ops.Add(new ContextMenuOpItem
                        {
                            OpType = ContextMenuOpType.SetEnabled,
                            Hive = rec.Hive,
                            EntryKind = rec.EntryKind,
                            RegistrySubKeyPath = currentRegPath,
                            Clsid = rec.Clsid,
                            Enable = rec.PreviousEnabled,
                            IsProtectedOpenNewWindow = ContextMenuRegistryHelper.IsOpenNewWindowPath(rawPath)
                        });
                    }
                    return ops;

                default:
                    return null;
            }
        }

        private static void SetSendToEnabled(string filePath, bool enable)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                throw new FileNotFoundException("找不到 SendTo 快捷方式文件", filePath);
            }

            FileAttributes attrs = File.GetAttributes(filePath);
            if (enable)
            {
                attrs &= ~FileAttributes.Hidden;
            }
            else
            {
                attrs |= FileAttributes.Hidden;
            }
            File.SetAttributes(filePath, attrs);
        }

        private async Task<ContextMenuBatchResponse> ExecuteRegistryOpsAsync(List<ContextMenuOpItem> ops, bool requiresAdmin)
        {
            if (!requiresAdmin || IsRunningAsAdministrator())
            {
                return await Task.Run(() =>
                {
                    var resp = new ContextMenuBatchResponse { AllSucceeded = true };
                    for (int i = 0; i < ops.Count; i++)
                    {
                        var r = new ContextMenuOpResult { Index = i, Success = true };
                        try
                        {
                            ContextMenuRegistryHelper.ExecuteOpLocal(ops[i]);
                        }
                        catch (Exception ex)
                        {
                            resp.AllSucceeded = false;
                            r.Success = false;
                            r.ErrorMessage = ex.Message;
                            if (string.IsNullOrEmpty(resp.ErrorMessage))
                            {
                                resp.ErrorMessage = ex.Message;
                            }
                        }
                        resp.Results.Add(r);
                    }
                    return resp;
                });
            }

            return await RunElevatedBatchAsync(ops);
        }

        private static Task<ContextMenuBatchResponse> RunElevatedBatchAsync(List<ContextMenuOpItem> ops)
        {
            return Task.Run(() =>
            {
                string tempDir = Path.Combine(Path.GetTempPath(), "ToneLux_CM_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                Directory.CreateDirectory(tempDir);
                string reqPath = Path.Combine(tempDir, "req.json");
                string resPath = Path.Combine(tempDir, "res.json");

                try
                {
                    var req = new ContextMenuBatchRequest { Operations = ops };
                    File.WriteAllText(reqPath, JsonConvert.SerializeObject(req));

                    string exePath = Process.GetCurrentProcess().MainModule.FileName;
                    var psi = new ProcessStartInfo
                    {
                        FileName = exePath,
                        Arguments = string.Format("{0} \"{1}\" \"{2}\"", ElevatedCliArg, reqPath, resPath),
                        UseShellExecute = true,
                        Verb = "runas",
                        WindowStyle = ProcessWindowStyle.Hidden
                    };

                    using (var proc = Process.Start(psi))
                    {
                        if (proc == null)
                        {
                            return new ContextMenuBatchResponse { AllSucceeded = false, ErrorMessage = "无法启动提权进程。" };
                        }
                        proc.WaitForExit();
                    }

                    if (File.Exists(resPath))
                    {
                        string resJson = File.ReadAllText(resPath);
                        var resp = JsonConvert.DeserializeObject<ContextMenuBatchResponse>(resJson);
                        if (resp != null)
                        {
                            return resp;
                        }
                    }

                    return new ContextMenuBatchResponse { AllSucceeded = false, ErrorMessage = "提权执行未返回有效结果。" };
                }
                catch (Win32Exception wex) when (wex.NativeErrorCode == 1223)
                {
                    return new ContextMenuBatchResponse { AllSucceeded = false, CancelledByUser = true, ErrorMessage = "已取消管理员授权。" };
                }
                catch (Exception ex)
                {
                    return new ContextMenuBatchResponse { AllSucceeded = false, ErrorMessage = ex.Message };
                }
                finally
                {
                    try
                    {
                        if (Directory.Exists(tempDir))
                        {
                            Directory.Delete(tempDir, recursive: true);
                        }
                    }
                    catch
                    {
                    }
                }
            });
        }
    }
}
