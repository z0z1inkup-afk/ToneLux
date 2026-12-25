using EarTrumpet.DataModel.ContextMenu;
using EarTrumpet.UI.Helpers;
using System;
using System.Windows.Input;

namespace EarTrumpet.UI.ViewModels
{
    public sealed class ContextMenuBackupItemViewModel : BindableBase
    {
        private readonly Action<ContextMenuBackupItemViewModel> _onRestore;

        public ContextMenuBackupRecord Record { get; }

        public string DisplayName => Record.DisplayName;
        public string TimeText => Record.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        public bool IsRestored => Record.IsRestored;
        public bool CanRestore => !Record.IsRestored;

        public string ActionDescription
        {
            get
            {
                switch (Record.ActionKind)
                {
                    case ContextMenuBackupActionKind.ToggleState:
                        return Record.TargetEnabled ? "启用更改（原状态：禁用）" : "禁用更改（原状态：启用）";
                    case ContextMenuBackupActionKind.DeleteRegistry:
                        return "彻底删除注册表项（已自动备份 .reg）";
                    case ContextMenuBackupActionKind.DeleteFile:
                        return "彻底删除 SendTo 项目（已自动备份原文件）";
                    case ContextMenuBackupActionKind.ToggleWin11ClassicMenu:
                        return Record.TargetEnabled ? "切换为 Win11 经典右键菜单" : "恢复 Win11 现代右键菜单";
                    case ContextMenuBackupActionKind.CreateCustomItem:
                        return string.IsNullOrWhiteSpace(Record.Clsid)
                            ? "创建自定义右键菜单项"
                            : "创建自定义右键菜单项（并屏蔽系统原版项）";
                    default:
                        return "已记录更改";
                }
            }
        }

        public string StatusText => Record.IsRestored ? "已还原" : "可还原";

        public ICommand RestoreCommand { get; }

        public ContextMenuBackupItemViewModel(ContextMenuBackupRecord record, Action<ContextMenuBackupItemViewModel> onRestore)
        {
            Record = record;
            _onRestore = onRestore;
            RestoreCommand = new RelayCommand(() => { if (CanRestore) _onRestore?.Invoke(this); });
        }
    }
}
