using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace EarTrumpet.DataModel.Memory
{
    public static class MemoryNative
    {
        private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        private const uint TOKEN_QUERY = 0x0008;
        private const uint SE_PRIVILEGE_ENABLED = 0x00000002;
        private const string SE_PROFILE_SINGLE_PROCESS_NAME = "SeProfileSingleProcessPrivilege";
        private const string SE_INCREASE_QUOTA_NAME = "SeIncreaseQuotaPrivilege";

        private const int SystemMemoryListInformation = 80;
        private const int SystemFileCacheInformationEx = 81;
        private const int SystemCombinePhysicalMemoryInformation = 130;
        private const int SystemRegistryReconciliationInformation = 155;

        private const int MemoryEmptyWorkingSets = 2;
        private const int MemoryFlushModifiedList = 3;
        private const int MemoryPurgeStandbyList = 4;
        private const int MemoryPurgeLowPriorityStandbyList = 5;

        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        private static readonly object s_peakLock = new object();
        private static ulong s_peakSystemCacheBytes;

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PERFORMANCE_INFORMATION
        {
            public uint cb;
            public IntPtr CommitTotal;
            public IntPtr CommitLimit;
            public IntPtr CommitPeak;
            public IntPtr PhysicalTotal;
            public IntPtr PhysicalAvailable;
            public IntPtr SystemCache;
            public IntPtr KernelTotal;
            public IntPtr KernelPaged;
            public IntPtr KernelNonpaged;
            public IntPtr PageSize;
            public uint HandleCount;
            public uint ProcessCount;
            public uint ThreadCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;
            public LUID Luid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_FILECACHE_INFORMATION
        {
            public IntPtr CurrentSize;
            public IntPtr PeakSize;
            public uint PageFaultCount;
            public IntPtr MinimumWorkingSet;
            public IntPtr MaximumWorkingSet;
            public IntPtr CurrentSizeIncludingTransitionInPages;
            public IntPtr PeakSizeIncludingTransitionInPages;
            public uint TransitionRePurposeCount;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORY_COMBINE_INFORMATION_EX
        {
            public IntPtr Handle;
            public UIntPtr PagesCombined;
            public uint Flags;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [DllImport("psapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetPerformanceInfo(out PERFORMANCE_INFORMATION pPerformanceInformation, uint cb);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetSystemFileCacheSize(IntPtr minimumFileCacheSize, IntPtr maximumFileCacheSize, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FlushFileBuffers(IntPtr hFile);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LookupPrivilegeValueW(string lpSystemName, string lpName, out LUID lpLuid);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AdjustTokenPrivileges(
            IntPtr tokenHandle,
            [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
            ref TOKEN_PRIVILEGES newState,
            uint bufferLength,
            IntPtr previousState,
            IntPtr returnLength);

        [DllImport("ntdll.dll")]
        private static extern int NtSetSystemInformation(int systemInformationClass, ref int systemInformation, int systemInformationLength);

        [DllImport("ntdll.dll", EntryPoint = "NtSetSystemInformation")]
        private static extern int NtSetSystemInformationFileCache(int systemInformationClass, ref SYSTEM_FILECACHE_INFORMATION systemInformation, int systemInformationLength);

        [DllImport("ntdll.dll", EntryPoint = "NtSetSystemInformation")]
        private static extern int NtSetSystemInformationCombine(int systemInformationClass, ref MEMORY_COMBINE_INFORMATION_EX systemInformation, int systemInformationLength);

        [DllImport("ntdll.dll", EntryPoint = "NtSetSystemInformation")]
        private static extern int NtSetSystemInformationZero(int systemInformationClass, IntPtr systemInformation, int systemInformationLength);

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

        public static bool IsWindows81OrGreater()
        {
            int build = GetWindowsBuildNumber();
            return build >= 9600;
        }

        public static bool IsWindows10OrGreater()
        {
            int build = GetWindowsBuildNumber();
            return build >= 10240;
        }

        private static int GetWindowsBuildNumber()
        {
            try
            {
                var view = Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Registry32;
                using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                using (var key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", false))
                {
                    if (key != null)
                    {
                        var buildStr = key.GetValue("CurrentBuildNumber") as string;
                        int build;
                        if (int.TryParse(buildStr, out build))
                        {
                            return build;
                        }
                    }
                }
            }
            catch
            {
            }
            return Environment.OSVersion.Version.Build;
        }

        public static bool EnablePrivilege(string privilegeName)
        {
            if (string.IsNullOrWhiteSpace(privilegeName))
            {
                return false;
            }

            IntPtr tokenHandle = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out tokenHandle))
                {
                    return false;
                }

                LUID luid;
                if (!LookupPrivilegeValueW(null, privilegeName, out luid))
                {
                    return false;
                }

                var tp = new TOKEN_PRIVILEGES
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = SE_PRIVILEGE_ENABLED
                };

                if (!AdjustTokenPrivileges(tokenHandle, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero))
                {
                    return false;
                }

                // ERROR_NOT_ALL_ASSIGNED = 1300
                return Marshal.GetLastWin32Error() == 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (tokenHandle != IntPtr.Zero)
                {
                    CloseHandle(tokenHandle);
                }
            }
        }

        public static MemorySnapshot GetMemorySnapshot()
        {
            var snapshot = new MemorySnapshot { CapturedAtUtc = DateTime.UtcNow };

            var memStatus = new MEMORYSTATUSEX();
            memStatus.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            if (GlobalMemoryStatusEx(ref memStatus))
            {
                snapshot.Physical = BuildStats(memStatus.ullTotalPhys, memStatus.ullAvailPhys);
                snapshot.PageFile = BuildStats(memStatus.ullTotalPageFile, memStatus.ullAvailPageFile);
            }

            PERFORMANCE_INFORMATION perfInfo;
            if (GetPerformanceInfo(out perfInfo, (uint)Marshal.SizeOf(typeof(PERFORMANCE_INFORMATION))))
            {
                ulong pageSize = ToUnsignedUInt64(perfInfo.PageSize);
                ulong cacheUsed = ToUnsignedUInt64(perfInfo.SystemCache) * pageSize;

                lock (s_peakLock)
                {
                    if (cacheUsed > s_peakSystemCacheBytes)
                    {
                        s_peakSystemCacheBytes = cacheUsed;
                    }
                }

                ulong cacheDenom = snapshot.Physical.TotalBytes > 0 ? snapshot.Physical.TotalBytes : cacheUsed;
                ulong freeRef = cacheDenom > cacheUsed ? cacheDenom - cacheUsed : 0;
                double pctExact = cacheDenom > 0 ? (cacheUsed * 100.0) / cacheDenom : 0.0;
                int pct = (int)Math.Max(0, Math.Min(100, Math.Round(pctExact)));

                snapshot.SystemCache = new MemoryRegionStats
                {
                    TotalBytes = cacheDenom,
                    UsedBytes = cacheUsed,
                    FreeBytes = freeRef,
                    Percent = pct,
                    PercentExact = pctExact
                };
            }

            return snapshot;
        }

        public static MemoryCleanResult ExecuteCleanLocal(MemoryCleanAreas areas)
        {
            var result = new MemoryCleanResult
            {
                CompletedAtUtc = DateTime.UtcNow
            };

            if (!IsRunningAsAdministrator())
            {
                result.Success = false;
                result.ErrorMessage = "需要管理员权限才能清理系统内存。";
                return result;
            }

            areas &= MemoryCleanAreaMasks.All;
            if (areas == MemoryCleanAreas.None)
            {
                result.Success = false;
                result.ErrorMessage = "请至少选择一个要清理的内存区域。";
                return result;
            }

            EnablePrivilege(SE_PROFILE_SINGLE_PROCESS_NAME);
            EnablePrivilege(SE_INCREASE_QUOTA_NAME);

            var before = GetMemorySnapshot();
            result.BeforePhysicalUsedBytes = before.Physical.UsedBytes;
            result.BeforePhysicalPercent = before.Physical.Percent;
            result.TotalPhysicalBytes = before.Physical.TotalBytes;
            result.ExecutedMask = (int)areas;
            result.ExecutedAreasSummary = MemoryFormatHelper.DescribeAreas(areas);

            // 1. 清理工作集
            if ((areas & MemoryCleanAreas.WorkingSet) != 0)
            {
                TryRunMemoryListCommand(MemoryEmptyWorkingSets, "工作集", result.Warnings);
            }

            // 2. 清理系统文件缓存
            if ((areas & MemoryCleanAreas.SystemFileCache) != 0)
            {
                TryClearSystemFileCache(result.Warnings);
            }

            // 3. 刷写已修改文件缓存（卷缓存）
            if ((areas & MemoryCleanAreas.ModifiedFileCache) != 0)
            {
                TryFlushVolumeCaches(result.Warnings);
            }

            // 4. 刷写已修改页面列表（进阶）
            if ((areas & MemoryCleanAreas.ModifiedPageList) != 0)
            {
                TryRunMemoryListCommand(MemoryFlushModifiedList, "已修改页面列表", result.Warnings);
            }

            // 5. 清空备用列表（进阶）
            if ((areas & MemoryCleanAreas.StandbyList) != 0)
            {
                TryRunMemoryListCommand(MemoryPurgeStandbyList, "备用列表", result.Warnings);
            }

            // 6. 清空无优先级备用列表
            if ((areas & MemoryCleanAreas.StandbyListLowPriority) != 0)
            {
                TryRunMemoryListCommand(MemoryPurgeLowPriorityStandbyList, "备用列表（无优先级）", result.Warnings);
            }

            // 7. 刷写注册表缓存（Win8.1+）
            if ((areas & MemoryCleanAreas.RegistryCache) != 0 && IsWindows81OrGreater())
            {
                try
                {
                    int status = NtSetSystemInformationZero(SystemRegistryReconciliationInformation, IntPtr.Zero, 0);
                    if (status != 0)
                    {
                        string msg = $"注册表缓存清理返回状态 0x{status:X8}";
                        Trace.WriteLine("MemoryNative " + msg);
                        result.Warnings.Add(msg);
                    }
                }
                catch (Exception ex)
                {
                    result.Warnings.Add("注册表缓存清理失败: " + ex.Message);
                }
            }

            // 8. 合并内存列表（Win10+）
            if ((areas & MemoryCleanAreas.CombineMemoryLists) != 0 && IsWindows10OrGreater())
            {
                try
                {
                    var combineInfo = new MEMORY_COMBINE_INFORMATION_EX
                    {
                        Handle = IntPtr.Zero,
                        PagesCombined = UIntPtr.Zero,
                        Flags = 0
                    };
                    int status = NtSetSystemInformationCombine(
                        SystemCombinePhysicalMemoryInformation,
                        ref combineInfo,
                        Marshal.SizeOf(typeof(MEMORY_COMBINE_INFORMATION_EX)));
                    if (status != 0)
                    {
                        // 32 位 WoW64 环境下部分系统会返回非 0，仅记录诊断日志不视为整体失败
                        Trace.WriteLine($"MemoryNative CombineMemoryLists status=0x{status:X8}");
                    }
                }
                catch (Exception ex)
                {
                    Trace.WriteLine("MemoryNative CombineMemoryLists exception: " + ex.Message);
                }
            }

            var after = GetMemorySnapshot();
            result.AfterPhysicalUsedBytes = after.Physical.UsedBytes;
            result.AfterPhysicalPercent = after.Physical.Percent;
            if (after.Physical.TotalBytes > 0)
            {
                result.TotalPhysicalBytes = after.Physical.TotalBytes;
            }
            result.FreedBytes = before.Physical.UsedBytes > after.Physical.UsedBytes
                ? before.Physical.UsedBytes - after.Physical.UsedBytes
                : 0;
            result.CompletedAtUtc = DateTime.UtcNow;
            result.Success = true;
            return result;
        }

        private static void TryRunMemoryListCommand(int command, string displayName, List<string> warnings)
        {
            try
            {
                int cmd = command;
                int status = NtSetSystemInformation(SystemMemoryListInformation, ref cmd, sizeof(int));
                if (status != 0)
                {
                    string msg = $"{displayName}清理返回状态 0x{status:X8}";
                    Trace.WriteLine("MemoryNative " + msg);
                    warnings.Add(msg);
                }
            }
            catch (Exception ex)
            {
                warnings.Add(displayName + "清理失败: " + ex.Message);
            }
        }

        private static void TryClearSystemFileCache(List<string> warnings)
        {
            try
            {
                var flushValue = new IntPtr(-1);
                if (SetSystemFileCacheSize(flushValue, flushValue, 0))
                {
                    return;
                }

                var sfci = new SYSTEM_FILECACHE_INFORMATION
                {
                    MinimumWorkingSet = flushValue,
                    MaximumWorkingSet = flushValue
                };
                int status = NtSetSystemInformationFileCache(
                    SystemFileCacheInformationEx,
                    ref sfci,
                    Marshal.SizeOf(typeof(SYSTEM_FILECACHE_INFORMATION)));
                if (status != 0)
                {
                    string msg = $"系统文件缓存清理返回状态 0x{status:X8}";
                    Trace.WriteLine("MemoryNative " + msg);
                    warnings.Add(msg);
                }
            }
            catch (Exception ex)
            {
                warnings.Add("系统文件缓存清理失败: " + ex.Message);
            }
        }

        private static void TryFlushVolumeCaches(List<string> warnings)
        {
            try
            {
                DriveInfo[] drives = DriveInfo.GetDrives();
                for (int i = 0; i < drives.Length; i++)
                {
                    DriveInfo drive = drives[i];
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
                    {
                        continue;
                    }

                    string root = drive.Name;
                    if (string.IsNullOrEmpty(root) || root.Length < 2)
                    {
                        continue;
                    }

                    string volumePath = @"\\.\" + root.Substring(0, 2);
                    IntPtr handle = CreateFileW(
                        volumePath,
                        GENERIC_WRITE,
                        FILE_SHARE_READ | FILE_SHARE_WRITE,
                        IntPtr.Zero,
                        OPEN_EXISTING,
                        0,
                        IntPtr.Zero);
                    if (handle == INVALID_HANDLE_VALUE || handle == IntPtr.Zero)
                    {
                        continue;
                    }

                    try
                    {
                        FlushFileBuffers(handle);
                    }
                    finally
                    {
                        CloseHandle(handle);
                    }
                }
            }
            catch (Exception ex)
            {
                warnings.Add("已修改文件缓存刷写失败: " + ex.Message);
            }
        }

        private static MemoryRegionStats BuildStats(ulong total, ulong available)
        {
            ulong used = total > available ? total - available : 0;
            double pctExact = total > 0 ? (used * 100.0) / total : 0.0;
            int pct = (int)Math.Max(0, Math.Min(100, Math.Round(pctExact)));
            return new MemoryRegionStats
            {
                TotalBytes = total,
                UsedBytes = used,
                FreeBytes = available,
                Percent = pct,
                PercentExact = pctExact
            };
        }

        private static ulong ToUnsignedUInt64(IntPtr value)
        {
            if (IntPtr.Size == 4)
            {
                return unchecked((uint)value.ToInt32());
            }
            return unchecked((ulong)value.ToInt64());
        }
    }
}
