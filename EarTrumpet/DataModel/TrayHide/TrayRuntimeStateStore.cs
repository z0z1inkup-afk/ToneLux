using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;

namespace EarTrumpet.DataModel.TrayHide
{
    [DataContract]
    public sealed class HiddenTrayIconRecord
    {
        [DataMember(Order = 1)] public long Hwnd { get; set; }
        [DataMember(Order = 2)] public uint UId { get; set; }
        [DataMember(Order = 3)] public string Guid { get; set; } = string.Empty;
        [DataMember(Order = 4)] public uint Pid { get; set; }
        [DataMember(Order = 5)] public string ProcessName { get; set; } = string.Empty;
        [DataMember(Order = 6)] public bool IsWin11Mode { get; set; }
        [DataMember(Order = 7)] public bool ViaToolbar { get; set; }
        [DataMember(Order = 8)] public long ToolbarHwnd { get; set; }
        [DataMember(Order = 9)] public int CommandId { get; set; }
    }

    [DataContract]
    public sealed class TrayRuntimeStateSnapshot
    {
        [DataMember(Order = 1)] public int SchemaVersion { get; set; } = 1;
        [DataMember(Order = 2)] public uint HostPid { get; set; }
        [DataMember(Order = 3)] public string UpdatedAtUtc { get; set; } = string.Empty;
        [DataMember(Order = 4)] public List<HiddenTrayIconRecord> TrayIcons { get; set; } = new List<HiddenTrayIconRecord>();
    }

    /// <summary>
    /// 托盘隐藏运行态快照异步合并原子落盘存储（用于异常崩溃/强杀后看门狗与重启自愈）。
    /// </summary>
    public static class TrayRuntimeStateStore
    {
        private static readonly object s_memGate = new object();
        private static readonly object s_ioGate = new object();
        private static readonly List<HiddenTrayIconRecord> s_currentRecords = new List<HiddenTrayIconRecord>();
        private static bool s_dirty;
        private static int s_flushScheduled;
        private static Action<string> s_onActiveSnapshotCallback;

        public static string StateDirectory => ResolveStateDirectory();
        public static string StateFilePath => Path.Combine(StateDirectory, "tray_runtime_state.json");
        public static string RecoveryLogPath => Path.Combine(StateDirectory, "tray_recovery.log");

        private static string ResolveStateDirectory()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                localAppData = Path.GetTempPath();
            }
            return Path.Combine(localAppData, "ToneLux");
        }

        public static void SetActiveSnapshotCallback(Action<string> callback)
        {
            s_onActiveSnapshotCallback = callback;
        }

        public static void UpdateTrayIcons(List<HiddenTrayIconRecord> records)
        {
            bool hasRecords;
            lock (s_memGate)
            {
                s_currentRecords.Clear();
                if (records != null && records.Count > 0)
                {
                    s_currentRecords.AddRange(records);
                }
                hasRecords = s_currentRecords.Count > 0;
                s_dirty = true;
            }

            if (hasRecords)
            {
                ScheduleBackgroundFlush();
                try
                {
                    var cb = s_onActiveSnapshotCallback;
                    if (cb != null)
                    {
                        cb(StateFilePath);
                    }
                }
                catch
                {
                    // 看门狗拉起失败不影响主流程
                }
            }
            else
            {
                FlushSync();
            }
        }

        public static void FlushSync()
        {
            DrainBackgroundFlush();
        }

        private static void ScheduleBackgroundFlush()
        {
            if (Interlocked.CompareExchange(ref s_flushScheduled, 1, 0) != 0)
            {
                return;
            }

            ThreadPool.QueueUserWorkItem(_ => DrainBackgroundFlush());
        }

        private static void DrainBackgroundFlush()
        {
            try
            {
                while (true)
                {
                    List<HiddenTrayIconRecord> snapshotCopy;
                    lock (s_memGate)
                    {
                        if (!s_dirty)
                        {
                            break;
                        }
                        s_dirty = false;
                        snapshotCopy = new List<HiddenTrayIconRecord>(s_currentRecords);
                    }

                    FlushSnapshotLocked(snapshotCopy);
                }
            }
            finally
            {
                Interlocked.Exchange(ref s_flushScheduled, 0);

                bool needReschedule;
                lock (s_memGate)
                {
                    needReschedule = s_dirty;
                }
                if (needReschedule)
                {
                    ScheduleBackgroundFlush();
                }
            }
        }

        private static void FlushSnapshotLocked(List<HiddenTrayIconRecord> records)
        {
            lock (s_ioGate)
            {
                string path = StateFilePath;
                if (records == null || records.Count == 0)
                {
                    TryDeleteFile(path);
                    return;
                }

                try
                {
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    var snap = new TrayRuntimeStateSnapshot
                    {
                        SchemaVersion = 1,
                        HostPid = TrayNativeMethods.CurrentProcessId,
                        UpdatedAtUtc = DateTime.UtcNow.ToString("o"),
                        TrayIcons = records
                    };

                    string json = SerializeToJsonString(snap);
                    string tmpPath = path + ".tmp";
                    File.WriteAllText(tmpPath, json, new UTF8Encoding(false));

                    if (File.Exists(path))
                    {
                        try
                        {
                            File.Replace(tmpPath, path, null);
                            return;
                        }
                        catch
                        {
                            TryDeleteFile(path);
                        }
                    }

                    File.Move(tmpPath, path);
                }
                catch
                {
                    // 快照写入失败不影响隐藏功能运行
                }
            }
        }

        public static TrayRuntimeStateSnapshot TryLoad(string customPath = null)
        {
            string path = string.IsNullOrWhiteSpace(customPath) ? StateFilePath : customPath;
            lock (s_ioGate)
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        return null;
                    }

                    byte[] bytes = File.ReadAllBytes(path);
                    if (bytes.Length == 0)
                    {
                        return null;
                    }

                    using (var ms = new MemoryStream(bytes))
                    {
                        var serializer = new DataContractJsonSerializer(typeof(TrayRuntimeStateSnapshot));
                        return serializer.ReadObject(ms) as TrayRuntimeStateSnapshot;
                    }
                }
                catch
                {
                    return null;
                }
            }
        }

        public static void Clear(string customPath = null)
        {
            string path = string.IsNullOrWhiteSpace(customPath) ? StateFilePath : customPath;
            lock (s_ioGate)
            {
                TryDeleteFile(path);
                TryDeleteFile(path + ".tmp");
            }
        }

        public static void AppendRecoveryLog(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            try
            {
                string logPath = RecoveryLogPath;
                string dir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                if (File.Exists(logPath) && new FileInfo(logPath).Length >= 256 * 1024)
                {
                    File.WriteAllText(logPath, string.Empty, new UTF8Encoding(false));
                }

                string line = string.Format("[{0:yyyy-MM-dd HH:mm:ss.fff}] {1}{2}", DateTime.Now, message, Environment.NewLine);
                File.AppendAllText(logPath, line, new UTF8Encoding(false));
            }
            catch
            {
                // 日志写入失败忽略
            }
        }

        private static string SerializeToJsonString(TrayRuntimeStateSnapshot snap)
        {
            using (var ms = new MemoryStream())
            {
                var serializer = new DataContractJsonSerializer(typeof(TrayRuntimeStateSnapshot));
                serializer.WriteObject(ms, snap);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // ignore
            }
        }
    }
}
