using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace EarTrumpet.DataModel.TrayHide
{
    /// <summary>
    /// Windows 10（及 Build &lt; 22621）系统托盘图标枚举器：
    /// 只读读取 SysPager / NotifyIconOverflowWindow 下 ToolbarWindow32 与 TBBUTTON 元数据并即时释放句柄。
    /// 支持 x86 宿主在 64 位 Windows 10 下通过纯只读 NtWow64ReadVirtualMemory64 读取 64 位 explorer.exe。
    /// </summary>
    public sealed class Win10TrayEnumerator : ITrayIconEnumerator
    {
        private const uint TB_BUTTONCOUNT = 0x0418;
        private const uint TB_GETBUTTON = 0x0417;
        private const byte TBSTATE_HIDDEN = 0x08;
        private const uint MEM_COMMIT_RESERVE = 0x3000;
        private const uint MEM_RELEASE = 0x8000;
        private const uint PAGE_READWRITE = 0x04;
        private const int TrayDataFullReadSize64 = 0x460;
        private const int TrayDataGuidOffset64 = 0x444;
        private const int TrayDataFullReadSize32 = 0x460;
        private const int TrayDataGuidOffset32 = 0x438;
        private const uint NIS_HIDDEN = 0x00000001;

        private static readonly int[] s_tipReadSizes = new int[] { 512, 256, 128, 64 };

        public IEnumerable<TrayIconInfo> GetTrayIcons(bool withIcons = true, HashSet<string> processFilter = null)
        {
            var list = new List<TrayIconInfo>();
            try
            {
                ReadToolbar(FindUserToolbar(), false, withIcons, processFilter, list);
                ReadToolbar(FindOverflowToolbar(), true, withIcons, processFilter, list);
            }
            catch
            {
                // explorer 异常或权限不足时返回已读取部分
            }
            return list;
        }

        private static IntPtr FindUserToolbar()
        {
            IntPtr tray = TrayNativeMethods.FindWindowW("Shell_TrayWnd", null);
            if (tray == IntPtr.Zero) return IntPtr.Zero;
            IntPtr notify = TrayNativeMethods.FindWindowExW(tray, IntPtr.Zero, "TrayNotifyWnd", null);
            if (notify == IntPtr.Zero) return IntPtr.Zero;
            IntPtr pager = TrayNativeMethods.FindWindowExW(notify, IntPtr.Zero, "SysPager", null);
            return pager != IntPtr.Zero
                ? TrayNativeMethods.FindWindowExW(pager, IntPtr.Zero, "ToolbarWindow32", null)
                : TrayNativeMethods.FindWindowExW(notify, IntPtr.Zero, "ToolbarWindow32", null);
        }

        private static IntPtr FindOverflowToolbar()
        {
            IntPtr ov = TrayNativeMethods.FindWindowW("NotifyIconOverflowWindow", null);
            return ov == IntPtr.Zero
                ? IntPtr.Zero
                : TrayNativeMethods.FindWindowExW(ov, IntPtr.Zero, "ToolbarWindow32", null);
        }

        private static bool IsTargetProcess64Bit(IntPtr hProc)
        {
            if (IntPtr.Size == 8)
            {
                bool targetWow64;
                if (TrayNativeMethods.IsWow64Process(hProc, out targetWow64))
                {
                    return !targetWow64;
                }
                return true;
            }

            if (!Environment.Is64BitOperatingSystem)
            {
                return false;
            }

            bool isTargetWow64;
            if (TrayNativeMethods.IsWow64Process(hProc, out isTargetWow64))
            {
                return !isTargetWow64;
            }
            return true;
        }

        private static bool ReadMemory(IntPtr hProc, bool useWow64Read, ulong address, byte[] buffer, int size)
        {
            if (address == 0 || size <= 0)
            {
                return false;
            }

            if (useWow64Read)
            {
                ulong bytesRead;
                int status = TrayNativeMethods.NtWow64ReadVirtualMemory64(
                    hProc,
                    address,
                    buffer,
                    (ulong)size,
                    out bytesRead);
                return status == 0 && bytesRead > 0;
            }

            IntPtr read;
            return Win32.ReadProcessMemory(hProc, new IntPtr(unchecked((long)address)), buffer, size, out read);
        }

        private static void ReadToolbar(
            IntPtr toolbar,
            bool inOverflow,
            bool withIcons,
            HashSet<string> processFilter,
            List<TrayIconInfo> output)
        {
            if (toolbar == IntPtr.Zero) return;

            IntPtr cntPtr;
            if (!SystemTrayManager.SendTimeout(toolbar, TB_BUTTONCOUNT, IntPtr.Zero, IntPtr.Zero, out cntPtr))
            {
                return;
            }

            int count = cntPtr.ToInt32();
            if (count <= 0 || count > 512) return;

            uint explorerPid;
            TrayNativeMethods.GetWindowThreadProcessId(toolbar, out explorerPid);
            IntPtr hProc = TrayNativeMethods.OpenProcess(
                TrayNativeMethods.PROCESS_VM_OPERATION | TrayNativeMethods.PROCESS_VM_READ,
                false,
                explorerPid);
            if (hProc == IntPtr.Zero) return;

            bool targetIs64 = IsTargetProcess64Bit(hProc);
            bool useWow64Read = (IntPtr.Size == 4) && targetIs64;
            int tbSize = targetIs64 ? 32 : 20;
            int tdFullSize = targetIs64 ? TrayDataFullReadSize64 : TrayDataFullReadSize32;

            IntPtr remote = IntPtr.Zero;
            uint selfPid = TrayNativeMethods.CurrentProcessId;
            try
            {
                remote = Win32.VirtualAllocEx(hProc, IntPtr.Zero, (UIntPtr)64, MEM_COMMIT_RESERVE, PAGE_READWRITE);
                if (remote == IntPtr.Zero) return;

                var tbBuf = new byte[tbSize];
                var tdBuf = new byte[tdFullSize];
                var strBuf = new byte[512];

                for (int i = 0; i < count; i++)
                {
                    IntPtr okPtr;
                    if (!SystemTrayManager.SendTimeout(toolbar, TB_GETBUTTON, new IntPtr(i), remote, out okPtr) || okPtr == IntPtr.Zero)
                    {
                        break;
                    }

                    ulong remoteAddr = unchecked((ulong)remote.ToInt64());
                    if (!ReadMemory(hProc, useWow64Read, remoteAddr, tbBuf, tbSize))
                    {
                        continue;
                    }

                    int cmdId;
                    byte fsState;
                    ulong dwData;
                    ulong iString;
                    if (targetIs64)
                    {
                        cmdId = BitConverter.ToInt32(tbBuf, 4);
                        fsState = tbBuf[8];
                        dwData = BitConverter.ToUInt64(tbBuf, 16);
                        iString = BitConverter.ToUInt64(tbBuf, 24);
                    }
                    else
                    {
                        cmdId = BitConverter.ToInt32(tbBuf, 4);
                        fsState = tbBuf[8];
                        dwData = BitConverter.ToUInt32(tbBuf, 12);
                        iString = BitConverter.ToUInt32(tbBuf, 16);
                    }

                    if (dwData == 0) continue;

                    int tdReadLen = 0;
                    if (ReadMemory(hProc, useWow64Read, dwData, tdBuf, tdFullSize))
                    {
                        tdReadLen = tdFullSize;
                    }
                    else if (ReadMemory(hProc, useWow64Read, dwData, tdBuf, 48))
                    {
                        tdReadLen = 48;
                    }
                    else
                    {
                        continue;
                    }

                    long ownerHwndVal;
                    uint uid;
                    uint callbackMsg;
                    uint dwState;
                    uint iconVer;
                    long hIconRawVal;
                    if (targetIs64)
                    {
                        ownerHwndVal = BitConverter.ToInt64(tdBuf, 0);
                        uid = BitConverter.ToUInt32(tdBuf, 8);
                        callbackMsg = BitConverter.ToUInt32(tdBuf, 12);
                        dwState = BitConverter.ToUInt32(tdBuf, 16);
                        iconVer = BitConverter.ToUInt32(tdBuf, 20);
                        hIconRawVal = BitConverter.ToInt64(tdBuf, 24);
                    }
                    else
                    {
                        ownerHwndVal = BitConverter.ToUInt32(tdBuf, 0);
                        uid = BitConverter.ToUInt32(tdBuf, 4);
                        callbackMsg = BitConverter.ToUInt32(tdBuf, 8);
                        dwState = BitConverter.ToUInt32(tdBuf, 12);
                        iconVer = BitConverter.ToUInt32(tdBuf, 16);
                        hIconRawVal = BitConverter.ToUInt32(tdBuf, 20);
                    }

                    if (iconVer > 4) iconVer = 0;
                    if (ownerHwndVal == 0) continue;

                    IntPtr ownerHwnd = new IntPtr(ownerHwndVal);
                    if (!TrayNativeMethods.IsWindow(ownerHwnd)) continue;

                    uint ownerPid;
                    TrayNativeMethods.GetWindowThreadProcessId(ownerHwnd, out ownerPid);
                    if (ownerPid == 0 || ownerPid == selfPid) continue;

                    string proc = SystemTrayManager.ResolveProcessName(ownerPid);
                    if (string.IsNullOrWhiteSpace(proc)) continue;
                    if (string.Equals(proc, "explorer", StringComparison.OrdinalIgnoreCase)) continue;
                    if (processFilter != null && !processFilter.Contains(proc)) continue;

                    Guid guidItem = TryExtractVerifiedGuid(tdBuf, tdReadLen, ownerHwnd, uid, dwState, targetIs64);
                    bool hiddenState = (fsState & TBSTATE_HIDDEN) != 0;
                    bool ours = SystemTrayManager.IsHiddenByUs(ownerHwnd, uid, guidItem);
                    if (hiddenState && !ours) continue;

                    string tip = string.Empty;
                    if (iString > 65536)
                    {
                        tip = ReadWideString(hProc, useWow64Read, iString, strBuf);
                    }
                    tip = tip.Replace('\r', ' ').Replace('\n', ' ').Trim();
                    if (tip.Length > 80) tip = tip.Substring(0, 80);

                    string exePath = TrayNativeMethods.GetProcessFullPath(ownerPid);
                    int iw = 0;
                    int ih = 0;
                    byte[] bgra = null;
                    if (withIcons)
                    {
                        SystemTrayManager.TryGetIconPixels(new IntPtr(hIconRawVal), ownerPid, out iw, out ih, out bgra);
                    }

                    output.Add(new TrayIconInfo
                    {
                        ProcessName = proc,
                        DisplayText = string.IsNullOrWhiteSpace(tip) ? proc : tip,
                        Pid = ownerPid,
                        OwnerHwnd = ownerHwnd,
                        UId = uid,
                        CommandId = cmdId,
                        Toolbar = toolbar,
                        GuidItem = guidItem,
                        RealUId = guidItem != Guid.Empty ? (uint?)uid : null,
                        InOverflow = inOverflow,
                        IsHidden = hiddenState,
                        IconWidth = iw,
                        IconHeight = ih,
                        IconBgra = bgra,
                        CallbackMessage = callbackMsg,
                        IconVersion = iconVer,
                        ExePath = exePath ?? string.Empty,
                        RawHIcon = new IntPtr(hIconRawVal)
                    });
                }
            }
            finally
            {
                if (remote != IntPtr.Zero)
                {
                    Win32.VirtualFreeEx(hProc, remote, UIntPtr.Zero, MEM_RELEASE);
                }
                TrayNativeMethods.CloseHandle(hProc);
            }
        }

        private static string ReadWideString(IntPtr hProc, bool useWow64Read, ulong address, byte[] buf)
        {
            foreach (int size in s_tipReadSizes)
            {
                if (ReadMemory(hProc, useWow64Read, address, buf, size))
                {
                    string s = Encoding.Unicode.GetString(buf, 0, size);
                    int nul = s.IndexOf('\0');
                    return nul >= 0 ? s.Substring(0, nul) : s;
                }
            }
            return string.Empty;
        }

        private static Guid ReadGuidAt(byte[] buffer, int offset)
        {
            var bytes = new byte[16];
            Buffer.BlockCopy(buffer, offset, bytes, 0, 16);
            return new Guid(bytes);
        }

        private static Guid TryExtractVerifiedGuid(
            byte[] tdBuf,
            int tdReadLen,
            IntPtr ownerHwnd,
            uint uid,
            uint dwState,
            bool targetIs64)
        {
            int primaryOffset = targetIs64 ? TrayDataGuidOffset64 : TrayDataGuidOffset32;
            if (tdReadLen < primaryOffset + 16)
            {
                return Guid.Empty;
            }

            Guid primary = ReadGuidAt(tdBuf, primaryOffset);
            if (primary != Guid.Empty && IsShellRectGuidValid(primary))
            {
                return primary;
            }

            if ((dwState & NIS_HIDDEN) == 0 && !IsShellRectUidValid(ownerHwnd, uid))
            {
                int startOffset = targetIs64 ? 0x420 : 0x410;
                int maxOffset = Math.Min(0x450, tdReadLen - 16);
                for (int offset = startOffset; offset <= maxOffset; offset += 4)
                {
                    if (offset == primaryOffset) continue;
                    bool allZero = true;
                    for (int k = 0; k < 16; k++)
                    {
                        if (tdBuf[offset + k] != 0)
                        {
                            allZero = false;
                            break;
                        }
                    }
                    if (allZero) continue;

                    Guid candidate = ReadGuidAt(tdBuf, offset);
                    if (IsShellRectGuidValid(candidate))
                    {
                        return candidate;
                    }
                }
            }

            return Guid.Empty;
        }

        private static bool IsShellRectGuidValid(Guid guidItem)
        {
            var identifier = new TrayNativeMethods.NOTIFYICONIDENTIFIER
            {
                cbSize = (uint)Marshal.SizeOf(typeof(TrayNativeMethods.NOTIFYICONIDENTIFIER)),
                hWnd = IntPtr.Zero,
                uID = 0u,
                guidItem = guidItem
            };
            TrayNativeMethods.RECT rect;
            return TrayNativeMethods.Shell_NotifyIconGetRect(ref identifier, out rect) >= 0;
        }

        private static bool IsShellRectUidValid(IntPtr ownerHwnd, uint uid)
        {
            var identifier = new TrayNativeMethods.NOTIFYICONIDENTIFIER
            {
                cbSize = (uint)Marshal.SizeOf(typeof(TrayNativeMethods.NOTIFYICONIDENTIFIER)),
                hWnd = ownerHwnd,
                uID = uid,
                guidItem = Guid.Empty
            };
            TrayNativeMethods.RECT rect;
            return TrayNativeMethods.Shell_NotifyIconGetRect(ref identifier, out rect) >= 0;
        }

        private static class Win32
        {
            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);

            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool VirtualFreeEx(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint dwFreeType);

            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, int nSize, out IntPtr lpNumberOfBytesRead);
        }
    }
}
