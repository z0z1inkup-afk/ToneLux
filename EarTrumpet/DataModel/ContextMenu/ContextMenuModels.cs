using System;
using System.Collections.Generic;

namespace EarTrumpet.DataModel.ContextMenu
{
    public enum ContextMenuCategory
    {
        All,
        Win11Modern,
        File,
        Folder,
        Background,
        DriveAndAll,
        ShellNew,
        SendTo,
        OpenWith,
        DisabledOnly,
        OrphanedOnly,
        FileTypeSpecific
    }

    public enum ContextMenuEntryKind
    {
        Win11PackagedCom,
        ClassicShell,
        ClassicShellEx,
        ShellNew,
        SendTo,
        OpenWith
    }

    public enum ContextMenuHive
    {
        CurrentUser,
        LocalMachine,
        FileSystem
    }

    public enum ContextMenuBackupActionKind
    {
        ToggleState,
        DeleteRegistry,
        DeleteFile,
        ToggleWin11ClassicMenu,
        CreateCustomItem
    }

    public enum CustomContextMenuPosition
    {
        Default = 0,
        Top = 1,
        Bottom = 2
    }

    [Flags]
    public enum CustomContextMenuTargetScene
    {
        None = 0,
        DirectoryBackground = 1 << 0,
        DesktopBackgroundOnly = 1 << 1,
        Directory = 1 << 2,
        File = 1 << 3,
        Drive = 1 << 4
    }

    public sealed class CustomContextMenuDefinition
    {
        public string Id { get; set; }
        public string DisplayName { get; set; }
        public string TargetExecutable { get; set; }
        public string Arguments { get; set; }
        public string IconPath { get; set; }
        public CustomContextMenuTargetScene Scenes { get; set; } = CustomContextMenuTargetScene.DirectoryBackground;
        public bool RunAsAdmin { get; set; }
        public bool ShiftOnly { get; set; }
        public CustomContextMenuPosition Position { get; set; } = CustomContextMenuPosition.Default;
        public bool IsEnabled { get; set; } = true;
        public string ReplacedSystemClsid { get; set; }
        public string ReplacedSystemName { get; set; }
    }

    public enum ContextMenuOpType
    {
        SetEnabled,
        DeleteRegistryTree,
        ImportRegFile,
        SetWin11ClassicMenu
    }

    public sealed class ContextMenuEntry
    {
        public string Id { get; set; }
        public string DisplayName { get; set; }
        public string SubTitle { get; set; }
        public ContextMenuCategory Category { get; set; }
        public ContextMenuEntryKind Kind { get; set; }
        public ContextMenuHive Hive { get; set; }
        public string RegistrySubKeyPath { get; set; }
        public string FullRegistryPath { get; set; }
        public string Clsid { get; set; }
        public string FilePath { get; set; }
        public string IconLocation { get; set; }
        public string FallbackExtension { get; set; }
        public bool IsEnabled { get; set; }
        public bool IsProtected { get; set; }
        public bool RequiresAdmin { get; set; }
        public bool RequiresExplorerRestart { get; set; }
        public bool IsSubMenu { get; set; }
        public bool IsOrphaned { get; set; }
        public string OrphanReason { get; set; }
        public List<string> AdditionalRegistrySubKeyPaths { get; set; } = new List<string>();
        public List<string> AssociatedTargets { get; set; } = new List<string>();
        public string SoftwareGroupKey { get; set; }
        public string SoftwareGroupName { get; set; }
        public string SoftwareGroupSubtitle { get; set; }
        public string SoftwareGroupIconLocation { get; set; }
        public bool IsSystemBuiltInGroup { get; set; }
        public string SearchKeywords { get; set; }

        public List<string> GetAllRegistrySubKeyPaths()
        {
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(RegistrySubKeyPath) && seen.Add(RegistrySubKeyPath))
            {
                list.Add(RegistrySubKeyPath);
            }
            if (AdditionalRegistrySubKeyPaths != null)
            {
                foreach (string p in AdditionalRegistrySubKeyPaths)
                {
                    if (!string.IsNullOrWhiteSpace(p) && seen.Add(p))
                    {
                        list.Add(p);
                    }
                }
            }
            return list;
        }
    }

    public sealed class ContextMenuBackupRecord
    {
        public string Id { get; set; }
        public DateTime TimestampUtc { get; set; }
        public string DisplayName { get; set; }
        public ContextMenuCategory Category { get; set; }
        public ContextMenuEntryKind EntryKind { get; set; }
        public ContextMenuBackupActionKind ActionKind { get; set; }
        public ContextMenuHive Hive { get; set; }
        public string RegistrySubKeyPath { get; set; }
        public List<string> AdditionalRegistrySubKeyPaths { get; set; }
        public string Clsid { get; set; }
        public string OriginalFilePath { get; set; }
        public string BackupFilePath { get; set; }
        public bool PreviousEnabled { get; set; }
        public bool TargetEnabled { get; set; }
        public bool IsRestored { get; set; }
        public DateTime? RestoredAtUtc { get; set; }

        public List<string> GetAllRegistrySubKeyPaths()
        {
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(RegistrySubKeyPath) && seen.Add(RegistrySubKeyPath))
            {
                list.Add(RegistrySubKeyPath);
            }
            if (AdditionalRegistrySubKeyPaths != null)
            {
                foreach (string p in AdditionalRegistrySubKeyPaths)
                {
                    if (!string.IsNullOrWhiteSpace(p) && seen.Add(p))
                    {
                        list.Add(p);
                    }
                }
            }
            return list;
        }
    }

    public sealed class ContextMenuOpItem
    {
        public ContextMenuOpType OpType { get; set; }
        public ContextMenuHive Hive { get; set; }
        public ContextMenuEntryKind EntryKind { get; set; }
        public string RegistrySubKeyPath { get; set; }
        public string Clsid { get; set; }
        public bool Enable { get; set; }
        public string BackupRegFilePath { get; set; }
        public bool IsProtectedOpenNewWindow { get; set; }
    }

    public sealed class ContextMenuBatchRequest
    {
        public List<ContextMenuOpItem> Operations { get; set; } = new List<ContextMenuOpItem>();
    }

    public sealed class ContextMenuOpResult
    {
        public int Index { get; set; }
        public bool Success { get; set; }
        public string ErrorMessage { get; set; }
    }

    public sealed class ContextMenuBatchResponse
    {
        public bool AllSucceeded { get; set; }
        public bool CancelledByUser { get; set; }
        public List<ContextMenuOpResult> Results { get; set; } = new List<ContextMenuOpResult>();
        public string ErrorMessage { get; set; }
    }

    public sealed class ContextMenuActionResult
    {
        public bool Success { get; set; }
        public bool CancelledByUser { get; set; }
        public bool NeedsExplorerRestart { get; set; }
        public string Message { get; set; }

        public static ContextMenuActionResult Ok(string message = null, bool needsRestart = false)
        {
            return new ContextMenuActionResult
            {
                Success = true,
                NeedsExplorerRestart = needsRestart,
                Message = message
            };
        }

        public static ContextMenuActionResult Cancelled(string message = "已取消操作")
        {
            return new ContextMenuActionResult
            {
                Success = false,
                CancelledByUser = true,
                Message = message
            };
        }

        public static ContextMenuActionResult Fail(string message)
        {
            return new ContextMenuActionResult
            {
                Success = false,
                Message = message
            };
        }
    }
}
