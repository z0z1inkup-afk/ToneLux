using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace EarTrumpet.DataModel.TrayHide
{
    /// <summary>
    /// 系统托盘图标深度隐藏核心引擎。
    /// 零注入、防杀软误报：仅调用公开 Shell_NotifyIconW(NIM_MODIFY, NIF_STATE [| NIF_GUID], NIS_HIDDEN)
    /// （TB_HIDEBUTTON 仅作 Win10 个别 GUID 图标兜底），内置防闪烁熔断、explorer 重启自愈与 UIPI 诊断日志。
    /// </summary>
    public sealed class SystemTrayManager : IDisposable
    {
        private const uint TB_HIDEBUTTON = 0x0404;
        private const uint NIM_MODIFY = 0x00000001;
        private const uint NIF_STATE = 0x00000008;
        private const uint NIF_GUID = 0x00000020;
        private const uint NIS_HIDDEN = 0x00000001;

        private const long TrayDiagLogMaxBytes = 512 * 1024;
        private const long TrayDiagThrottleWindowMs = 60000;
        private const long FlickerDetectionWindowMs = 15000;
        private const int FlickerReappearThreshold = 2;

        internal struct HwndUidKey : IEquatable<HwndUidKey>
        {
            public long Hwnd;
            public uint UId;

            public HwndUidKey(long hwnd, uint uid)
            {
                Hwnd = hwnd;
                UId = uid;
            }

            public bool Equals(HwndUidKey other)
            {
                return Hwnd == other.Hwnd && UId == other.UId;
            }

            public override bool Equals(object obj)
            {
                return obj is HwndUidKey && Equals((HwndUidKey)obj);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    return (Hwnd.GetHashCode() * 397) ^ (int)UId;
                }
            }
        }

        internal sealed class HiddenEntry
        {
            public string Proc;
            public string DisplayText;
            public uint Pid;
            public IntPtr Toolbar;
            public int Cmd;
            public bool ViaToolbar;
            public bool InOverflow;
            public Guid GuidItem;
            public string ExePath = string.Empty;
            public uint CallbackMessage;
            public uint IconVersion;
            public int IconWidth;
            public int IconHeight;
            public byte[] IconBgra;
            public string FriendlyName = string.Empty;
            public uint? RealUId;
        }

        internal sealed class HiddenEntrySnapshot
        {
            public IntPtr Hwnd;
            public uint UId;
            public HiddenEntry Entry;
        }

        private sealed class FlickerTracker
        {
            public long LastHideTick;
            public long FirstReappearTick;
            public int ReappearCount;
        }

        private struct ThrottleKey : IEquatable<ThrottleKey>
        {
            public string ProcessName;
            public int ErrorCode;

            public ThrottleKey(string processName, int errorCode)
            {
                ProcessName = processName;
                ErrorCode = errorCode;
            }

            public bool Equals(ThrottleKey other)
            {
                return ErrorCode == other.ErrorCode &&
                       string.Equals(ProcessName, other.ProcessName, StringComparison.Ordinal);
            }

            public override bool Equals(object obj)
            {
                return obj is ThrottleKey && Equals((ThrottleKey)obj);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    return ((ProcessName != null ? ProcessName.GetHashCode() : 0) * 397) ^ ErrorCode;
                }
            }
        }

        private sealed class CachedExeIcon
        {
            public int Width;
            public int Height;
            public byte[] Bgra;
        }

        private static readonly object s_gate = new object();
        private static readonly Dictionary<HwndUidKey, HiddenEntry> s_hidden = new Dictionary<HwndUidKey, HiddenEntry>();
        private static readonly Dictionary<HwndUidKey, HiddenEntry> s_tempReleasedAll = new Dictionary<HwndUidKey, HiddenEntry>();
        private static readonly Dictionary<HwndUidKey, HiddenEntry> s_singleTempReleased = new Dictionary<HwndUidKey, HiddenEntry>();
        private static readonly HashSet<string> s_temporaryBypassProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static readonly object s_diagLogFileGate = new object();
        private static readonly Dictionary<string, string> s_lastModifyFailures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, bool> s_lastElevatedBlocked = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<ThrottleKey, long> s_failureThrottleTicks = new Dictionary<ThrottleKey, long>();

        private static readonly Dictionary<HwndUidKey, FlickerTracker> s_flickerTrackers = new Dictionary<HwndUidKey, FlickerTracker>();
        private static readonly Dictionary<HwndUidKey, string> s_antiFlickerSuppressed = new Dictionary<HwndUidKey, string>();

        private static bool s_tempReleaseAllActive;
        private static uint s_lastExplorerPid;

        private static readonly ConcurrentDictionary<string, CachedExeIcon> s_exeIconPixelCache =
            new ConcurrentDictionary<string, CachedExeIcon>(StringComparer.OrdinalIgnoreCase);
        private static readonly object s_enumCacheLock = new object();
        private static List<TrayIconInfo> s_cachedIconsWithPixels;
        private static long s_cachedIconsTick;
        private static int s_warmupInFlight;

        public static bool IsWin11Mode { get; } = Environment.OSVersion.Version.Build >= 22621;

        private static readonly ITrayIconEnumerator s_enumerator =
            IsWin11Mode ? (ITrayIconEnumerator)new Win11TrayEnumerator() : new Win10TrayEnumerator();

        private static volatile SystemTrayManager s_activeInstance;
        private static readonly object s_taskbarRehideExecGate = new object();

        private readonly Dispatcher _dispatcher;
        private readonly Func<TrayHideSettings> _getSettings;
        private readonly ITrayIconEnumerator _enumerator;
        private readonly DispatcherTimer _pollTimer;
        private readonly object _taskbarRehideCtsGate = new object();
        private CancellationTokenSource _taskbarRehideCts;
        private int _pollInFlight;
        private volatile bool _disposed;

        public static event Action HiddenStateChanged;
        public static string LastModifyFailureReason { get; private set; }

        public static string DiagLogFilePath => Path.Combine(TrayRuntimeStateStore.StateDirectory, "tray_diag.log");

        public static bool IsTemporaryReleaseAllActive
        {
            get
            {
                lock (s_gate)
                {
                    return s_tempReleaseAllActive;
                }
            }
        }

        public static int HiddenProcessCount
        {
            get
            {
                lock (s_gate)
                {
                    return s_hidden.Values.Select(v => v.Proc).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                }
            }
        }

        public static int HiddenIconCount
        {
            get
            {
                lock (s_gate)
                {
                    return s_hidden.Count;
                }
            }
        }

        public SystemTrayManager(Dispatcher dispatcher, Func<TrayHideSettings> getSettings)
        {
            _dispatcher = dispatcher ?? throw new ArgumentNullException("dispatcher");
            _getSettings = getSettings ?? throw new ArgumentNullException("getSettings");
            _enumerator = s_enumerator;

            _pollTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(6000)
            };
            _pollTimer.Tick += (s, e) => OnPoll();

            TrayRuntimeStateStore.SetActiveSnapshotCallback(TrayWindowRestoreHelper.EnsureWatchdogRunning);
            s_activeInstance = this;
        }

        public static string GetLastModifyFailure(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName)) return null;
            lock (s_gate)
            {
                string val;
                return s_lastModifyFailures.TryGetValue(processName, out val) ? val : null;
            }
        }

        public static bool HasAnyElevatedBlockedFailure()
        {
            lock (s_gate)
            {
                return s_lastElevatedBlocked.Values.Any(v => v);
            }
        }

        public static bool IsProcessAntiFlickerSuppressed(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName)) return false;
            lock (s_gate)
            {
                PruneDeadAntiFlickerLocked();
                return s_antiFlickerSuppressed.Values.Any(p =>
                    string.Equals(p, processName, StringComparison.OrdinalIgnoreCase));
            }
        }

        public static string GetAntiFlickerReason(string processName)
        {
            if (!IsProcessAntiFlickerSuppressed(processName)) return null;
            return "该软件持续自行重置托盘可见状态（如定时刷新温度/状态），已自动启用防闪烁保护并停止重复隐藏。";
        }

        public static IReadOnlyList<string> GetAllAntiFlickerSuppressedProcesses()
        {
            lock (s_gate)
            {
                PruneDeadAntiFlickerLocked();
                return s_antiFlickerSuppressed.Values
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }

        public static bool ResetAntiFlickerForProcess(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName)) return false;
            bool hadAny;
            lock (s_gate)
            {
                PruneDeadAntiFlickerLocked();
                hadAny = s_antiFlickerSuppressed.Values.Any(p =>
                    string.Equals(p, processName, StringComparison.OrdinalIgnoreCase));
                ClearAntiFlickerForProcessLocked(processName);
            }

            var active = s_activeInstance;
            if (active != null)
            {
                active.Reconcile();
            }
            return hadAny;
        }

        private static void PruneDeadAntiFlickerLocked()
        {
            if (s_antiFlickerSuppressed.Count > 0)
            {
                var dead = s_antiFlickerSuppressed.Keys
                    .Where(k => !TrayNativeMethods.IsWindow(new IntPtr(k.Hwnd)))
                    .ToList();
                foreach (var k in dead) s_antiFlickerSuppressed.Remove(k);
            }
            if (s_flickerTrackers.Count > 0)
            {
                var dead = s_flickerTrackers.Keys
                    .Where(k => !TrayNativeMethods.IsWindow(new IntPtr(k.Hwnd)))
                    .ToList();
                foreach (var k in dead) s_flickerTrackers.Remove(k);
            }
        }

        private static void ClearAntiFlickerForProcessLocked(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName)) return;
            var suppressedKeys = s_antiFlickerSuppressed
                .Where(kv => string.Equals(kv.Value, processName, StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Key)
                .ToList();
            foreach (var k in suppressedKeys)
            {
                s_antiFlickerSuppressed.Remove(k);
                s_flickerTrackers.Remove(k);
            }
        }

        /// <summary>按当前配置对齐托盘图标状态：启用则后台隐藏名单内软件并启动 6s 巡检；否则停表并全还原。</summary>
        public void Reconcile()
        {
            if (_disposed) return;

            var s = _getSettings() ?? TrayHideSettings.CreateDefault();
            var names = new HashSet<string>(s.ProcessNames ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            if (!s.Enabled || names.Count == 0)
            {
                StopPollTimerSafe();
                RestoreAllStatic();
                return;
            }

            RestoreNotIn(names);
            StartPollTimerSafe();

            if (_dispatcher.CheckAccess())
            {
                var namesCopy = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
                Task.Run(() =>
                {
                    try
                    {
                        if (!_disposed)
                        {
                            ApplyHiding(_enumerator, namesCopy);
                        }
                    }
                    catch
                    {
                    }
                });
            }
            else
            {
                ApplyHiding(_enumerator, names);
            }
        }

        private void StartPollTimerSafe()
        {
            if (_dispatcher.CheckAccess())
            {
                if (!_pollTimer.IsEnabled) _pollTimer.Start();
            }
            else
            {
                _dispatcher.BeginInvoke((Action)(() =>
                {
                    if (!_disposed && !_pollTimer.IsEnabled) _pollTimer.Start();
                }));
            }
        }

        private void StopPollTimerSafe()
        {
            if (_dispatcher.CheckAccess())
            {
                _pollTimer.Stop();
            }
            else
            {
                _dispatcher.BeginInvoke((Action)(() => _pollTimer.Stop()));
            }
        }

        private void OnPoll()
        {
            if (_disposed) return;
            var s = _getSettings() ?? TrayHideSettings.CreateDefault();
            if (!s.Enabled || s.ProcessNames == null || s.ProcessNames.Count == 0)
            {
                _pollTimer.Stop();
                return;
            }

            if (Interlocked.CompareExchange(ref _pollInFlight, 1, 0) != 0)
            {
                return;
            }

            var namesCopy = new HashSet<string>(s.ProcessNames, StringComparer.OrdinalIgnoreCase);
            Task.Run(() =>
            {
                try
                {
                    if (_disposed) return;
                    CheckExplorerRestarted();
                    if (_disposed) return;
                    ApplyHiding(_enumerator, namesCopy);
                }
                catch
                {
                }
                finally
                {
                    Volatile.Write(ref _pollInFlight, 0);
                }
            });
        }

        public void RestoreAll()
        {
            StopPollTimerSafe();
            RestoreAllStatic();
        }

        public bool RestoreAllHiddenTrayIconsSync()
        {
            StopPollTimerSafe();
            return RestoreAllStatic();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (ReferenceEquals(s_activeInstance, this))
            {
                s_activeInstance = null;
            }

            lock (_taskbarRehideCtsGate)
            {
                if (_taskbarRehideCts != null)
                {
                    _taskbarRehideCts.Cancel();
                    _taskbarRehideCts.Dispose();
                    _taskbarRehideCts = null;
                }
            }

            StopPollTimerSafe();
            RestoreAllStatic();
            TrayRuntimeStateStore.FlushSync();
        }

        public static void NotifyTaskbarCreated()
        {
            var inst = s_activeInstance;
            if (inst != null)
            {
                inst.ScheduleTaskbarCreatedRehide();
            }
        }

        private static bool IsAnyTemporaryReleaseActive()
        {
            lock (s_gate)
            {
                return s_tempReleaseAllActive ||
                       s_tempReleasedAll.Count > 0 ||
                       s_singleTempReleased.Count > 0;
            }
        }

        private static void NotifyHiddenStateChanged()
        {
            var handler = HiddenStateChanged;
            if (handler == null) return;

            var inst = s_activeInstance;
            if (inst != null && !inst._dispatcher.CheckAccess())
            {
                inst._dispatcher.BeginInvoke((Action)(() =>
                {
                    var h = HiddenStateChanged;
                    if (h != null) h();
                }));
                return;
            }

            handler();
        }

        internal void ScheduleTaskbarCreatedRehide()
        {
            if (_disposed) return;

            CancellationToken token;
            lock (_taskbarRehideCtsGate)
            {
                if (_disposed) return;
                if (_taskbarRehideCts != null)
                {
                    _taskbarRehideCts.Cancel();
                    _taskbarRehideCts.Dispose();
                }
                _taskbarRehideCts = new CancellationTokenSource();
                token = _taskbarRehideCts.Token;
            }

            Task.Run(() => RunTaskbarCreatedRehideAsync(token));
        }

        private async Task RunTaskbarCreatedRehideAsync(CancellationToken token)
        {
            try
            {
                await Task.Delay(1200, token).ConfigureAwait(false);
                ExecuteTaskbarCreatedRehidePass(token);

                await Task.Delay(1800, token).ConfigureAwait(false);
                ExecuteTaskbarCreatedRehidePass(token);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }

        private void ExecuteTaskbarCreatedRehidePass(CancellationToken token)
        {
            if (_disposed || token.IsCancellationRequested) return;

            var s = _getSettings() ?? TrayHideSettings.CreateDefault();
            if (!s.Enabled || s.ProcessNames == null || s.ProcessNames.Count == 0 || IsAnyTemporaryReleaseActive())
            {
                return;
            }

            lock (s_taskbarRehideExecGate)
            {
                if (_disposed || token.IsCancellationRequested) return;
                s = _getSettings() ?? TrayHideSettings.CreateDefault();
                if (!s.Enabled || s.ProcessNames == null || s.ProcessNames.Count == 0 || IsAnyTemporaryReleaseActive())
                {
                    return;
                }

                var names = new HashSet<string>(s.ProcessNames, StringComparer.OrdinalIgnoreCase);
                CheckExplorerRestarted();

                List<KeyValuePair<HwndUidKey, HiddenEntry>> knownEntries;
                lock (s_gate)
                {
                    PruneAndDeduplicateLocked(s_hidden);
                    knownEntries = s_hidden
                        .Where(kv =>
                            names.Contains(kv.Value.Proc) &&
                            !s_temporaryBypassProcesses.Contains(kv.Value.Proc) &&
                            IsHiddenEntryAlive(kv.Key, kv.Value))
                        .ToList();
                }

                foreach (var kv in knownEntries)
                {
                    if (_disposed || token.IsCancellationRequested || IsAnyTemporaryReleaseActive()) return;
                    try { RehideEntry(kv.Key, kv.Value); }
                    catch { }
                }

                if (_disposed || token.IsCancellationRequested || IsAnyTemporaryReleaseActive()) return;
                ApplyHiding(_enumerator, names);
            }
        }

        public static List<TrayIconInfo> EnumerateIcons(bool withIcons)
        {
            var list = s_enumerator.GetTrayIcons(withIcons, null).ToList();
            if (withIcons)
            {
                lock (s_enumCacheLock)
                {
                    s_cachedIconsWithPixels = list;
                    s_cachedIconsTick = TrayNativeMethods.GetMonotonicMs();
                }
            }
            return list;
        }

        public static bool TryPeekCachedProcessIcon(
            string processName,
            out int width,
            out int height,
            out byte[] premultipliedBgra,
            out string exePath)
        {
            width = 0;
            height = 0;
            premultipliedBgra = null;
            exePath = null;
            if (string.IsNullOrWhiteSpace(processName)) return false;

            lock (s_gate)
            {
                var dicts = new[] { s_hidden, s_tempReleasedAll, s_singleTempReleased };
                foreach (var dict in dicts)
                {
                    foreach (var entry in dict.Values)
                    {
                        if (!string.Equals(entry.Proc, processName, StringComparison.OrdinalIgnoreCase)) continue;
                        if (string.IsNullOrWhiteSpace(exePath) && !string.IsNullOrWhiteSpace(entry.ExePath))
                        {
                            exePath = entry.ExePath;
                        }
                        if (entry.IconBgra != null && entry.IconWidth > 0 && entry.IconHeight > 0)
                        {
                            width = entry.IconWidth;
                            height = entry.IconHeight;
                            premultipliedBgra = entry.IconBgra;
                            return true;
                        }
                    }
                }
            }

            lock (s_enumCacheLock)
            {
                if (s_cachedIconsWithPixels != null)
                {
                    foreach (var item in s_cachedIconsWithPixels)
                    {
                        if (!string.Equals(item.ProcessName, processName, StringComparison.OrdinalIgnoreCase)) continue;
                        if (string.IsNullOrWhiteSpace(exePath) && !string.IsNullOrWhiteSpace(item.ExePath))
                        {
                            exePath = item.ExePath;
                        }
                        if (item.IconBgra != null && item.IconWidth > 0 && item.IconHeight > 0)
                        {
                            width = item.IconWidth;
                            height = item.IconHeight;
                            premultipliedBgra = item.IconBgra;
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        public static bool TryGetCachedIconsSnapshot(out List<TrayIconInfo> icons, out long ageMs)
        {
            lock (s_enumCacheLock)
            {
                if (s_cachedIconsWithPixels != null)
                {
                    icons = new List<TrayIconInfo>(s_cachedIconsWithPixels);
                    ageMs = Math.Max(0, TrayNativeMethods.GetMonotonicMs() - s_cachedIconsTick);
                    return true;
                }
            }
            icons = new List<TrayIconInfo>();
            ageMs = long.MaxValue;
            return false;
        }

        public static void TriggerBackgroundIconCacheWarmup(int minIntervalMs = 6000)
        {
            var inst = s_activeInstance;
            if (inst != null && Volatile.Read(ref inst._pollInFlight) != 0)
            {
                return;
            }

            lock (s_enumCacheLock)
            {
                if (s_cachedIconsWithPixels != null &&
                    (TrayNativeMethods.GetMonotonicMs() - s_cachedIconsTick) < minIntervalMs)
                {
                    return;
                }
            }

            if (Interlocked.CompareExchange(ref s_warmupInFlight, 1, 0) != 0)
            {
                return;
            }

            Task.Run(() =>
            {
                try { EnumerateIcons(true); }
                catch { }
                finally { Interlocked.Exchange(ref s_warmupInFlight, 0); }
            });
        }

        internal static bool IsHiddenByUs(IntPtr ownerHwnd, uint uid, Guid guidItem = default(Guid))
        {
            lock (s_gate)
            {
                if (s_hidden.ContainsKey(new HwndUidKey(ownerHwnd.ToInt64(), uid)))
                {
                    return true;
                }
                if (guidItem != Guid.Empty)
                {
                    foreach (var kv in s_hidden)
                    {
                        if (kv.Value.GuidItem == guidItem && IsHiddenEntryAlive(kv.Key, kv.Value))
                        {
                            return true;
                        }
                    }
                }
                return false;
            }
        }

        internal static List<HiddenEntrySnapshot> GetHiddenEntriesSnapshot()
        {
            lock (s_gate)
            {
                PruneAndDeduplicateLocked(s_hidden);
                var result = new List<HiddenEntrySnapshot>(s_hidden.Count);
                var seenGuids = new HashSet<Guid>();
                foreach (var kv in s_hidden)
                {
                    if (kv.Value.GuidItem != Guid.Empty && !seenGuids.Add(kv.Value.GuidItem))
                    {
                        continue;
                    }
                    result.Add(new HiddenEntrySnapshot
                    {
                        Hwnd = new IntPtr(kv.Key.Hwnd),
                        UId = kv.Key.UId,
                        Entry = kv.Value
                    });
                }
                return result;
            }
        }

        internal static string ResolveProcessName(uint pid)
        {
            string proc = TrayNativeMethods.GetProcessExeName(pid);
            if (string.IsNullOrWhiteSpace(proc))
            {
                try
                {
                    using (var p = Process.GetProcessById((int)pid))
                    {
                        proc = p.ProcessName;
                    }
                }
                catch
                {
                    proc = null;
                }
            }
            return proc;
        }

        internal static bool SendTimeout(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, out IntPtr result)
        {
            return TrayNativeMethods.SendMessageTimeoutW(
                hwnd,
                msg,
                wParam,
                lParam,
                TrayNativeMethods.SMTO_ABORTIFHUNG,
                250,
                out result) != IntPtr.Zero;
        }

        private static void CheckExplorerRestarted()
        {
            IntPtr tray = TrayNativeMethods.FindWindowW("Shell_TrayWnd", null);
            if (tray == IntPtr.Zero) return;
            uint explorerPid;
            TrayNativeMethods.GetWindowThreadProcessId(tray, out explorerPid);
            if (explorerPid == 0) return;

            bool cleared = false;
            lock (s_gate)
            {
                if (s_lastExplorerPid != 0 && s_lastExplorerPid != explorerPid)
                {
                    s_hidden.Clear();
                    s_tempReleaseAllActive = false;
                    s_tempReleasedAll.Clear();
                    s_singleTempReleased.Clear();
                    s_temporaryBypassProcesses.Clear();
                    s_flickerTrackers.Clear();
                    s_antiFlickerSuppressed.Clear();
                    cleared = true;
                }
                s_lastExplorerPid = explorerPid;
            }

            if (cleared)
            {
                SyncRuntimeSnapshot();
                NotifyHiddenStateChanged();
            }
        }

        private static void ApplyHiding(ITrayIconEnumerator enumerator, HashSet<string> names)
        {
            HashSet<string> effectiveNames;
            lock (s_gate)
            {
                effectiveNames = new HashSet<string>(
                    names.Where(n => !s_temporaryBypassProcesses.Contains(n)),
                    StringComparer.OrdinalIgnoreCase);
            }
            if (effectiveNames.Count == 0) return;

            bool stateChanged = false;
            foreach (var icon in enumerator.GetTrayIcons(false, effectiveNames))
            {
                if (icon.IsHidden || !effectiveNames.Contains(icon.ProcessName)) continue;

                var targetKey = new HwndUidKey(icon.OwnerHwnd.ToInt64(), icon.UId);
                bool skipIcon = false;
                bool triggeredAntiFlicker = false;

                lock (s_gate)
                {
                    PruneDeadAntiFlickerLocked();
                    HiddenEntry prevHidden;
                    if (s_antiFlickerSuppressed.ContainsKey(targetKey))
                    {
                        skipIcon = true;
                    }
                    else if (icon.GuidItem != Guid.Empty && HasTempReleasedGuidLocked(icon.GuidItem))
                    {
                        skipIcon = true;
                    }
                    else if (s_hidden.TryGetValue(targetKey, out prevHidden) && prevHidden.Pid == icon.Pid)
                    {
                        long now = TrayNativeMethods.GetMonotonicMs();
                        FlickerTracker tracker;
                        if (!s_flickerTrackers.TryGetValue(targetKey, out tracker))
                        {
                            tracker = new FlickerTracker();
                            s_flickerTrackers[targetKey] = tracker;
                        }

                        if (tracker.LastHideTick != 0 && (now - tracker.LastHideTick) <= FlickerDetectionWindowMs)
                        {
                            if (tracker.ReappearCount == 0 || (now - tracker.FirstReappearTick) > FlickerDetectionWindowMs)
                            {
                                tracker.FirstReappearTick = now;
                                tracker.ReappearCount = 1;
                            }
                            else
                            {
                                tracker.ReappearCount++;
                            }

                            if (tracker.ReappearCount >= FlickerReappearThreshold)
                            {
                                s_antiFlickerSuppressed[targetKey] = icon.ProcessName;
                                s_hidden.Remove(targetKey);
                                s_flickerTrackers.Remove(targetKey);
                                triggeredAntiFlicker = true;
                                stateChanged = true;
                            }
                        }
                    }
                }

                if (skipIcon) continue;
                if (triggeredAntiFlicker)
                {
                    RecordModifyFailure(
                        "AntiFlicker",
                        icon.ProcessName,
                        icon.OwnerHwnd,
                        icon.UId,
                        icon.GuidItem,
                        0,
                        false,
                        "检测到目标软件持续自行重置托盘可见状态（定时刷新清除 NIS_HIDDEN），已自动启用防闪烁保护并停止重复隐藏");
                    continue;
                }

                bool viaToolbar = false;
                int hideErr;
                bool targetElevated;
                string hideReason;
                if (!SetIconHidden(icon.OwnerHwnd, icon.UId, true, icon.GuidItem, out hideErr, out targetElevated, out hideReason, icon.RealUId))
                {
                    if (icon.Toolbar != IntPtr.Zero && icon.CommandId != 0)
                    {
                        IntPtr dummy;
                        SendTimeout(icon.Toolbar, TB_HIDEBUTTON, new IntPtr(icon.CommandId), new IntPtr(1), out dummy);
                        viaToolbar = true;
                        RecordModifyFailure("HideFallbackToolbar", icon.ProcessName, icon.OwnerHwnd, icon.UId, icon.GuidItem, hideErr, targetElevated, hideReason);
                    }
                    else
                    {
                        RecordModifyFailure("Hide", icon.ProcessName, icon.OwnerHwnd, icon.UId, icon.GuidItem, hideErr, targetElevated, hideReason);
                        continue;
                    }
                }

                lock (s_gate)
                {
                    s_lastElevatedBlocked.Remove(icon.ProcessName);
                }

                string exePath = !string.IsNullOrWhiteSpace(icon.ExePath)
                    ? icon.ExePath
                    : (TrayNativeMethods.GetProcessFullPath(icon.Pid) ?? string.Empty);
                int iw = icon.IconWidth;
                int ih = icon.IconHeight;
                byte[] bgra = icon.IconBgra;
                if (bgra == null || iw <= 0 || ih <= 0)
                {
                    if (!TryGetIconPixels(icon.RawHIcon, icon.Pid, out iw, out ih, out bgra) &&
                        !string.IsNullOrWhiteSpace(exePath))
                    {
                        TryGetExeIconPixels(exePath, out iw, out ih, out bgra);
                    }
                }
                string friendly = TrayNativeMethods.ResolveAppFriendlyName(
                    icon.ProcessName,
                    string.IsNullOrWhiteSpace(exePath) ? null : exePath);

                lock (s_gate)
                {
                    if (icon.GuidItem != Guid.Empty)
                    {
                        if (HasTempReleasedGuidLocked(icon.GuidItem)) continue;

                        var staleKeys = s_hidden
                            .Where(kv => kv.Value.GuidItem == icon.GuidItem && !kv.Key.Equals(targetKey))
                            .Select(kv => kv.Key)
                            .ToList();
                        foreach (var sk in staleKeys)
                        {
                            s_hidden.Remove(sk);
                        }
                    }

                    s_hidden[targetKey] = new HiddenEntry
                    {
                        Proc = icon.ProcessName,
                        DisplayText = icon.DisplayText,
                        Pid = icon.Pid,
                        Toolbar = icon.Toolbar,
                        Cmd = icon.CommandId,
                        ViaToolbar = viaToolbar,
                        InOverflow = icon.InOverflow,
                        GuidItem = icon.GuidItem,
                        ExePath = exePath,
                        CallbackMessage = icon.CallbackMessage,
                        IconVersion = icon.IconVersion,
                        IconWidth = iw,
                        IconHeight = ih,
                        IconBgra = bgra,
                        FriendlyName = friendly,
                        RealUId = icon.RealUId
                    };

                    FlickerTracker tr;
                    if (!s_flickerTrackers.TryGetValue(targetKey, out tr))
                    {
                        tr = new FlickerTracker();
                        s_flickerTrackers[targetKey] = tr;
                    }
                    tr.LastHideTick = TrayNativeMethods.GetMonotonicMs();
                    stateChanged = true;
                }
            }

            if (stateChanged)
            {
                SyncRuntimeSnapshot();
                NotifyHiddenStateChanged();
            }
        }

        /// <summary>
        /// 纯只读探测目标 (hWnd, uID)（或 GuidItem）是否确实注册了有效托盘图标。
        /// 严禁发送 NIM_MODIFY 做存在性探测。
        /// </summary>
        internal static bool ProbeIconExists(IntPtr hwnd, uint uid, Guid guidItem = default(Guid))
        {
            if (guidItem == Guid.Empty && (hwnd == IntPtr.Zero || !TrayNativeMethods.IsWindow(hwnd)))
            {
                return false;
            }

            var identifier = new TrayNativeMethods.NOTIFYICONIDENTIFIER
            {
                cbSize = (uint)Marshal.SizeOf(typeof(TrayNativeMethods.NOTIFYICONIDENTIFIER)),
                hWnd = guidItem != Guid.Empty ? IntPtr.Zero : hwnd,
                uID = guidItem != Guid.Empty ? 0u : uid,
                guidItem = guidItem
            };
            TrayNativeMethods.RECT rect;
            return TrayNativeMethods.Shell_NotifyIconGetRect(ref identifier, out rect) == 0;
        }

        internal static bool SetIconHidden(
            IntPtr hwnd,
            uint uid,
            bool hidden,
            Guid guidItem,
            out int lastError,
            out bool targetElevated,
            out string failureReason,
            uint? realUid = null)
        {
            uint effectiveUid = (guidItem != Guid.Empty && realUid.HasValue) ? realUid.Value : uid;
            var nid = new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf(typeof(NOTIFYICONDATAW)),
                hWnd = hwnd,
                uID = effectiveUid,
                uFlags = guidItem != Guid.Empty ? (NIF_STATE | NIF_GUID) : NIF_STATE,
                dwState = hidden ? NIS_HIDDEN : 0u,
                dwStateMask = NIS_HIDDEN,
                guidItem = guidItem,
                szTip = string.Empty,
                szInfo = string.Empty,
                szInfoTitle = string.Empty
            };

            if (Win32.Shell_NotifyIconW(NIM_MODIFY, ref nid))
            {
                lastError = 0;
                targetElevated = false;
                failureReason = null;
                return true;
            }

            lastError = Marshal.GetLastWin32Error();
            targetElevated = TrayNativeMethods.IsTargetWindowElevatedBlocked(hwnd);
            failureReason = targetElevated
                ? string.Format("目标进程以管理员权限(High IL)运行，当前普通权限下 Shell_NotifyIconW(NIM_MODIFY) 被系统拒绝（Win32Error={0}）", lastError)
                : string.Format("Shell_NotifyIconW(NIM_MODIFY, NIF_STATE, NIS_HIDDEN) 返回 false（Win32Error={0}）", lastError);
            return false;
        }

        private static void RecordModifyFailure(
            string operation,
            string processName,
            IntPtr hwnd,
            uint uid,
            Guid guidItem,
            int lastError,
            bool targetElevated,
            string failureReason)
        {
            if (string.IsNullOrWhiteSpace(failureReason)) return;

            string proc = string.IsNullOrWhiteSpace(processName) ? "unknown" : processName;
            string summary = string.Format(
                "[{0}] {1} (hwnd=0x{2:X}, uid={3}, guid={4:D}): {5}",
                operation, proc, hwnd.ToInt64(), uid, guidItem, failureReason);
            var throttleKey = new ThrottleKey(proc.ToUpperInvariant(), lastError);
            long now = TrayNativeMethods.GetMonotonicMs();
            bool shouldLog;

            lock (s_gate)
            {
                LastModifyFailureReason = summary;
                s_lastModifyFailures[proc] = summary;
                if (targetElevated)
                {
                    s_lastElevatedBlocked[proc] = true;
                }

                long lastTick;
                if (s_failureThrottleTicks.TryGetValue(throttleKey, out lastTick) &&
                    (now - lastTick) < TrayDiagThrottleWindowMs)
                {
                    shouldLog = false;
                }
                else
                {
                    s_failureThrottleTicks[throttleKey] = now;
                    shouldLog = true;
                    if (s_failureThrottleTicks.Count > 256)
                    {
                        var staleKeys = s_failureThrottleTicks
                            .Where(kv => (now - kv.Value) > 600000)
                            .Select(kv => kv.Key)
                            .ToList();
                        foreach (var sk in staleKeys)
                        {
                            s_failureThrottleTicks.Remove(sk);
                        }
                    }
                }
            }

            if (!shouldLog) return;

            Trace.WriteLine("[ToneLux.Tray] " + summary);
            lock (s_diagLogFileGate)
            {
                try
                {
                    string dir = TrayRuntimeStateStore.StateDirectory;
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    string logPath = Path.Combine(dir, "tray_diag.log");
                    if (File.Exists(logPath) && new FileInfo(logPath).Length >= TrayDiagLogMaxBytes)
                    {
                        string bakPath = logPath + ".bak";
                        try
                        {
                            if (File.Exists(bakPath)) File.Delete(bakPath);
                            File.Move(logPath, bakPath);
                        }
                        catch
                        {
                            File.WriteAllText(logPath, string.Empty, new UTF8Encoding(false));
                        }
                    }
                    File.AppendAllText(
                        logPath,
                        string.Format("[{0:yyyy-MM-dd HH:mm:ss.fff}] {1}{2}", DateTime.Now, summary, Environment.NewLine),
                        new UTF8Encoding(false));
                }
                catch
                {
                }
            }
        }

        private static IntPtr ResolveLiveProcessWindow(uint pid)
        {
            if (pid == 0 || !TrayNativeMethods.IsProcessAlive(pid)) return IntPtr.Zero;

            IntPtr msgHwnd = IntPtr.Zero;
            int guard = 0;
            while (guard++ < 2048)
            {
                msgHwnd = TrayNativeMethods.FindWindowExW(TrayNativeMethods.HWND_MESSAGE, msgHwnd, null, null);
                if (msgHwnd == IntPtr.Zero) break;
                uint wPid;
                TrayNativeMethods.GetWindowThreadProcessId(msgHwnd, out wPid);
                if (wPid == pid) return msgHwnd;
            }

            IntPtr found = IntPtr.Zero;
            TrayNativeMethods.EnumWindows((h, lParam) =>
            {
                uint wPid;
                TrayNativeMethods.GetWindowThreadProcessId(h, out wPid);
                if (wPid == pid)
                {
                    found = h;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private static void RestoreEntry(HwndUidKey key, HiddenEntry entry)
        {
            if (entry.ViaToolbar)
            {
                if (TrayNativeMethods.IsWindow(entry.Toolbar))
                {
                    IntPtr dummy;
                    SendTimeout(entry.Toolbar, TB_HIDEBUTTON, new IntPtr(entry.Cmd), IntPtr.Zero, out dummy);
                }
                return;
            }

            IntPtr hwnd = new IntPtr(key.Hwnd);
            IntPtr effectiveHwnd = TrayNativeMethods.IsWindow(hwnd)
                ? hwnd
                : (entry.GuidItem != Guid.Empty ? ResolveLiveProcessWindow(entry.Pid) : IntPtr.Zero);
            if (TrayNativeMethods.IsWindow(effectiveHwnd) || entry.GuidItem != Guid.Empty)
            {
                int err;
                bool elevated;
                string reason;
                if (!SetIconHidden(effectiveHwnd, key.UId, false, entry.GuidItem, out err, out elevated, out reason, entry.RealUId))
                {
                    uint fallbackUid = entry.RealUId ?? key.UId;
                    if (entry.GuidItem == Guid.Empty ||
                        !TrayNativeMethods.IsWindow(effectiveHwnd) ||
                        !SetIconHidden(effectiveHwnd, fallbackUid, false, Guid.Empty, out err, out elevated, out reason))
                    {
                        RecordModifyFailure("Restore", entry.Proc, effectiveHwnd, fallbackUid, entry.GuidItem, err, elevated, reason);
                    }
                }
            }
        }

        private static void RestoreNotIn(HashSet<string> keepNames)
        {
            List<KeyValuePair<HwndUidKey, HiddenEntry>> toRestore;
            lock (s_gate)
            {
                toRestore = s_hidden.Where(kv => !keepNames.Contains(kv.Value.Proc)).ToList();
                foreach (var kv in toRestore)
                {
                    s_hidden.Remove(kv.Key);
                }
                var removedSuppressed = s_antiFlickerSuppressed
                    .Where(kv => !keepNames.Contains(kv.Value))
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (var k in removedSuppressed)
                {
                    s_antiFlickerSuppressed.Remove(k);
                    s_flickerTrackers.Remove(k);
                }
                var removedElevated = s_lastElevatedBlocked.Keys
                    .Where(k => !keepNames.Contains(k))
                    .ToList();
                foreach (var k in removedElevated)
                {
                    s_lastElevatedBlocked.Remove(k);
                }
            }

            foreach (var kv in toRestore)
            {
                RestoreEntry(kv.Key, kv.Value);
            }
            if (toRestore.Count > 0)
            {
                SyncRuntimeSnapshot();
                NotifyHiddenStateChanged();
            }
        }

        public static void ClearTemporaryBypass(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName)) return;
            lock (s_gate)
            {
                s_temporaryBypassProcesses.Remove(processName);
            }
        }

        public bool RestoreForProcess(uint pid, string processName, bool temporaryBypass = false)
        {
            return RestoreForProcessStatic(pid, processName, temporaryBypass);
        }

        public static bool RestoreForProcessStatic(uint pid, string processName, bool temporaryBypass = false)
        {
            List<KeyValuePair<HwndUidKey, HiddenEntry>> toRestore;
            lock (s_gate)
            {
                if (!string.IsNullOrWhiteSpace(processName))
                {
                    ClearAntiFlickerForProcessLocked(processName);
                    s_lastElevatedBlocked.Remove(processName);
                }
                if (temporaryBypass && !string.IsNullOrWhiteSpace(processName))
                {
                    s_temporaryBypassProcesses.Add(processName);
                }

                toRestore = s_hidden
                    .Where(kv =>
                        (pid != 0 && kv.Value.Pid == pid) ||
                        (!string.IsNullOrWhiteSpace(processName) &&
                         string.Equals(kv.Value.Proc, processName, StringComparison.OrdinalIgnoreCase)))
                    .ToList();

                foreach (var kv in toRestore)
                {
                    s_hidden.Remove(kv.Key);
                }
            }

            foreach (var kv in toRestore)
            {
                try { RestoreEntry(kv.Key, kv.Value); }
                catch { }
            }

            if (toRestore.Count > 0)
            {
                SyncRuntimeSnapshot();
                NotifyHiddenStateChanged();
                return true;
            }
            return false;
        }

        public void ApplyHidingForProcessIfConfigured(string processName)
        {
            if (_disposed || string.IsNullOrWhiteSpace(processName)) return;
            var s = _getSettings() ?? TrayHideSettings.CreateDefault();
            if (!s.Enabled || s.ProcessNames == null || s.ProcessNames.Count == 0) return;

            string clean = TrayHideSettings.CleanProcessName(processName);
            if (clean.Length == 0 || !s.ProcessNames.Contains(clean, StringComparer.OrdinalIgnoreCase)) return;

            ClearTemporaryBypass(clean);
            lock (s_gate)
            {
                ClearAntiFlickerForProcessLocked(clean);
            }
            CheckExplorerRestarted();
            ApplyHiding(_enumerator, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { clean });
            StartPollTimerSafe();
        }

        public static bool RestoreAllStatic()
        {
            List<KeyValuePair<HwndUidKey, HiddenEntry>> all;
            lock (s_gate)
            {
                s_temporaryBypassProcesses.Clear();
                s_tempReleaseAllActive = false;
                all = new List<KeyValuePair<HwndUidKey, HiddenEntry>>(
                    s_hidden.Count + s_tempReleasedAll.Count + s_singleTempReleased.Count);
                all.AddRange(s_hidden);
                all.AddRange(s_tempReleasedAll);
                all.AddRange(s_singleTempReleased);
                s_hidden.Clear();
                s_tempReleasedAll.Clear();
                s_singleTempReleased.Clear();
                s_flickerTrackers.Clear();
                s_antiFlickerSuppressed.Clear();
                s_lastElevatedBlocked.Clear();
            }

            if (all.Count == 0)
            {
                SyncRuntimeSnapshot();
                NotifyHiddenStateChanged();
                return true;
            }

            bool allOk = true;
            foreach (var kv in all)
            {
                try { RestoreEntry(kv.Key, kv.Value); }
                catch { allOk = false; }
            }
            SyncRuntimeSnapshot();
            NotifyHiddenStateChanged();
            return allOk;
        }

        public static IReadOnlyList<SecondaryTrayItem> GetSecondaryTrayItemsStatic(TrayHideSettings settings)
        {
            var s = settings ?? TrayHideSettings.CreateDefault();
            var list = new List<SecondaryTrayItem>();
            var presentProcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            lock (s_gate)
            {
                PruneAndDeduplicateLocked(s_hidden);
                PruneAndDeduplicateLocked(s_tempReleasedAll);
                PruneAndDeduplicateLocked(s_singleTempReleased);

                var seenKeys = new HashSet<HwndUidKey>();
                var seenGuids = new HashSet<Guid>();

                Action<Dictionary<HwndUidKey, HiddenEntry>, bool> appendFrom = (dict, tempRel) =>
                {
                    foreach (var kv in dict)
                    {
                        if (!seenKeys.Add(kv.Key)) continue;
                        var e = kv.Value;
                        if (e.GuidItem != Guid.Empty && !seenGuids.Add(e.GuidItem)) continue;

                        presentProcs.Add(e.Proc);
                        string exe = !string.IsNullOrWhiteSpace(e.ExePath) ? e.ExePath : s.GetKnownExePath(e.Proc);
                        string friendly = !string.IsNullOrWhiteSpace(e.FriendlyName)
                            ? e.FriendlyName
                            : TrayNativeMethods.ResolveAppFriendlyName(e.Proc, string.IsNullOrWhiteSpace(exe) ? null : exe);

                        list.Add(new SecondaryTrayItem(
                            e.Proc,
                            friendly,
                            string.IsNullOrWhiteSpace(e.DisplayText) ? friendly : e.DisplayText,
                            exe,
                            e.Pid,
                            new IntPtr(kv.Key.Hwnd),
                            kv.Key.UId,
                            e.GuidItem,
                            e.Toolbar,
                            e.Cmd,
                            e.ViaToolbar,
                            e.InOverflow,
                            e.CallbackMessage,
                            e.IconVersion,
                            e.IconWidth,
                            e.IconHeight,
                            e.IconBgra,
                            true,
                            tempRel,
                            e.RealUId));
                    }
                };

                appendFrom(s_hidden, false);
                appendFrom(s_tempReleasedAll, true);
                appendFrom(s_singleTempReleased, true);
            }

            if (s.Enabled && s.EnableResidentMonitor && s.ProcessNames != null)
            {
                foreach (string proc in s.ProcessNames)
                {
                    if (presentProcs.Contains(proc)) continue;
                    if (IsProcessRunningByName(proc)) continue;

                    string exe = s.GetKnownExePath(proc);
                    string friendly = TrayNativeMethods.ResolveAppFriendlyName(proc, string.IsNullOrWhiteSpace(exe) ? null : exe);
                    int iw = 0;
                    int ih = 0;
                    byte[] bgra = null;
                    if (!string.IsNullOrWhiteSpace(exe))
                    {
                        TryGetExeIconPixels(exe, out iw, out ih, out bgra);
                    }

                    list.Add(new SecondaryTrayItem(
                        proc,
                        friendly,
                        "未运行 · 左键点击启动",
                        exe,
                        0,
                        IntPtr.Zero,
                        0,
                        Guid.Empty,
                        IntPtr.Zero,
                        0,
                        false,
                        false,
                        0,
                        0,
                        iw,
                        ih,
                        bgra,
                        false,
                        false));
                }
            }

            return list
                .OrderByDescending(i => i.IsRunning)
                .ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static TrayResidentMonitorSummary GetResidentMonitorSummary(TrayHideSettings settings)
        {
            var summary = new TrayResidentMonitorSummary();
            var s = settings ?? TrayHideSettings.CreateDefault();
            if (!s.Enabled || !s.EnableResidentMonitor || s.ProcessNames == null || s.ProcessNames.Count == 0)
            {
                return summary;
            }

            var hiddenProcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            lock (s_gate)
            {
                PruneAndDeduplicateLocked(s_hidden);
                foreach (var kv in s_hidden) hiddenProcs.Add(kv.Value.Proc);
                foreach (var kv in s_tempReleasedAll) hiddenProcs.Add(kv.Value.Proc);
                foreach (var kv in s_singleTempReleased) hiddenProcs.Add(kv.Value.Proc);
            }

            int running = 0;
            foreach (string proc in s.ProcessNames)
            {
                if (hiddenProcs.Contains(proc) || IsProcessRunningByName(proc))
                {
                    running++;
                }
                else
                {
                    string exe = s.GetKnownExePath(proc);
                    summary.MissingDisplayNames.Add(
                        TrayNativeMethods.ResolveAppFriendlyName(proc, string.IsNullOrWhiteSpace(exe) ? null : exe));
                }
            }

            summary.Enabled = true;
            summary.TotalExpected = s.ProcessNames.Count;
            summary.RunningCount = running;
            return summary;
        }

        public bool ToggleTemporaryReleaseAll()
        {
            bool nowReleased;
            List<KeyValuePair<HwndUidKey, HiddenEntry>> toAct;
            lock (s_gate)
            {
                if (!s_tempReleaseAllActive)
                {
                    if (s_hidden.Count == 0) return false;
                    s_tempReleaseAllActive = true;
                    nowReleased = true;
                    toAct = s_hidden.ToList();
                    foreach (var kv in toAct)
                    {
                        s_hidden.Remove(kv.Key);
                        s_tempReleasedAll[kv.Key] = kv.Value;
                        s_temporaryBypassProcesses.Add(kv.Value.Proc);
                    }
                }
                else
                {
                    s_tempReleaseAllActive = false;
                    nowReleased = false;
                    toAct = s_tempReleasedAll.ToList();
                    s_tempReleasedAll.Clear();
                    foreach (var kv in toAct)
                    {
                        if (!s_singleTempReleased.Values.Any(x => string.Equals(x.Proc, kv.Value.Proc, StringComparison.OrdinalIgnoreCase)))
                        {
                            s_temporaryBypassProcesses.Remove(kv.Value.Proc);
                        }
                        if (IsHiddenEntryAlive(kv.Key, kv.Value))
                        {
                            s_hidden[kv.Key] = kv.Value;
                        }
                    }
                }
            }

            foreach (var kv in toAct)
            {
                try
                {
                    if (nowReleased) RestoreEntry(kv.Key, kv.Value);
                    else if (IsHiddenEntryAlive(kv.Key, kv.Value)) RehideEntry(kv.Key, kv.Value);
                }
                catch
                {
                }
            }
            SyncRuntimeSnapshot();
            NotifyHiddenStateChanged();
            return nowReleased;
        }

        public static bool TemporarilyReleaseSingleIcon(SecondaryTrayItem item)
        {
            if (item == null) return false;
            if (item.GuidItem == Guid.Empty && (item.OwnerHwnd == IntPtr.Zero || !TrayNativeMethods.IsWindow(item.OwnerHwnd)))
            {
                return false;
            }

            var key = new HwndUidKey(item.OwnerHwnd.ToInt64(), item.UId);
            HiddenEntry entry = null;
            lock (s_gate)
            {
                HiddenEntry found;
                if (s_hidden.TryGetValue(key, out found))
                {
                    s_hidden.Remove(key);
                    s_singleTempReleased[key] = found;
                    s_temporaryBypassProcesses.Add(found.Proc);
                    entry = found;
                }
                else if (item.GuidItem != Guid.Empty)
                {
                    var byGuid = s_hidden.FirstOrDefault(kv => kv.Value.GuidItem == item.GuidItem);
                    if (byGuid.Value != null)
                    {
                        key = byGuid.Key;
                        s_hidden.Remove(key);
                        s_singleTempReleased[key] = byGuid.Value;
                        s_temporaryBypassProcesses.Add(byGuid.Value.Proc);
                        entry = byGuid.Value;
                    }
                }
                if (entry == null)
                {
                    HiddenEntry existing;
                    if (s_singleTempReleased.TryGetValue(key, out existing))
                    {
                        entry = existing;
                    }
                }
            }

            if (entry == null)
            {
                entry = new HiddenEntry
                {
                    Proc = item.ProcessName,
                    DisplayText = item.Tooltip,
                    Pid = item.Pid,
                    Toolbar = item.Toolbar,
                    Cmd = item.CommandId,
                    ViaToolbar = item.ViaToolbar,
                    InOverflow = item.InOverflow,
                    GuidItem = item.GuidItem,
                    ExePath = item.ExePath,
                    CallbackMessage = item.CallbackMessage,
                    IconVersion = item.IconVersion,
                    IconWidth = item.IconWidth,
                    IconHeight = item.IconHeight,
                    IconBgra = item.IconBgra,
                    FriendlyName = item.DisplayName,
                    RealUId = item.RealUId
                };
                lock (s_gate)
                {
                    s_singleTempReleased[key] = entry;
                    s_temporaryBypassProcesses.Add(item.ProcessName);
                }
            }

            try { RestoreEntry(key, entry); }
            catch { }
            SyncRuntimeSnapshot();
            NotifyHiddenStateChanged();
            return true;
        }

        public static bool RehideSingleIcon(SecondaryTrayItem item)
        {
            if (item == null || (item.OwnerHwnd == IntPtr.Zero && item.GuidItem == Guid.Empty)) return false;
            var key = new HwndUidKey(item.OwnerHwnd.ToInt64(), item.UId);
            HiddenEntry entry = null;
            lock (s_gate)
            {
                HiddenEntry found;
                if (!s_singleTempReleased.TryGetValue(key, out found) && item.GuidItem != Guid.Empty)
                {
                    var byGuid = s_singleTempReleased.FirstOrDefault(kv => kv.Value.GuidItem == item.GuidItem);
                    if (byGuid.Value != null)
                    {
                        key = byGuid.Key;
                        found = byGuid.Value;
                    }
                }
                if (found != null)
                {
                    s_singleTempReleased.Remove(key);
                    entry = found;
                    if (!s_tempReleaseAllActive &&
                        !s_singleTempReleased.Values.Any(x => string.Equals(x.Proc, found.Proc, StringComparison.OrdinalIgnoreCase)))
                    {
                        s_temporaryBypassProcesses.Remove(found.Proc);
                    }
                    if (IsHiddenEntryAlive(key, found))
                    {
                        s_hidden[key] = found;
                    }
                }
            }

            if (entry != null && IsHiddenEntryAlive(key, entry))
            {
                try { RehideEntry(key, entry); }
                catch { }
            }
            SyncRuntimeSnapshot();
            NotifyHiddenStateChanged();
            return entry != null;
        }

        private static void RehideEntry(HwndUidKey key, HiddenEntry entry)
        {
            if (entry.ViaToolbar)
            {
                if (TrayNativeMethods.IsWindow(entry.Toolbar))
                {
                    IntPtr dummy;
                    SendTimeout(entry.Toolbar, TB_HIDEBUTTON, new IntPtr(entry.Cmd), new IntPtr(1), out dummy);
                }
                return;
            }
            IntPtr hwnd = new IntPtr(key.Hwnd);
            IntPtr effectiveHwnd = TrayNativeMethods.IsWindow(hwnd)
                ? hwnd
                : (entry.GuidItem != Guid.Empty ? ResolveLiveProcessWindow(entry.Pid) : IntPtr.Zero);
            if (TrayNativeMethods.IsWindow(effectiveHwnd) || entry.GuidItem != Guid.Empty)
            {
                int err;
                bool elevated;
                string reason;
                if (!SetIconHidden(effectiveHwnd, key.UId, true, entry.GuidItem, out err, out elevated, out reason, entry.RealUId))
                {
                    uint fallbackUid = entry.RealUId ?? key.UId;
                    if (entry.GuidItem == Guid.Empty ||
                        !TrayNativeMethods.IsWindow(effectiveHwnd) ||
                        !SetIconHidden(effectiveHwnd, fallbackUid, true, Guid.Empty, out err, out elevated, out reason))
                    {
                        RecordModifyFailure("Rehide", entry.Proc, effectiveHwnd, fallbackUid, entry.GuidItem, err, elevated, reason);
                    }
                }
            }
        }

        private static bool IsHiddenEntryAlive(HwndUidKey key, HiddenEntry entry)
        {
            IntPtr hwnd = new IntPtr(key.Hwnd);
            if (TrayNativeMethods.IsWindow(hwnd)) return true;
            if (entry.GuidItem == Guid.Empty) return false;
            bool procAlive = (entry.Pid != 0 && TrayNativeMethods.IsProcessAlive(entry.Pid)) ||
                             (!string.IsNullOrWhiteSpace(entry.Proc) && IsProcessRunningByName(entry.Proc));
            return procAlive && ProbeIconExists(IntPtr.Zero, 0, entry.GuidItem);
        }

        private static bool HasTempReleasedGuidLocked(Guid guidItem)
        {
            if (guidItem == Guid.Empty) return false;
            foreach (var kv in s_tempReleasedAll)
            {
                if (kv.Value.GuidItem == guidItem && IsHiddenEntryAlive(kv.Key, kv.Value)) return true;
            }
            foreach (var kv in s_singleTempReleased)
            {
                if (kv.Value.GuidItem == guidItem && IsHiddenEntryAlive(kv.Key, kv.Value)) return true;
            }
            return false;
        }

        private static void PruneAndDeduplicateLocked(Dictionary<HwndUidKey, HiddenEntry> dict)
        {
            if (dict.Count == 0) return;
            var toRemove = new List<HwndUidKey>();
            var seenGuids = new HashSet<Guid>();
            foreach (var kv in dict)
            {
                if (!IsHiddenEntryAlive(kv.Key, kv.Value))
                {
                    toRemove.Add(kv.Key);
                    continue;
                }
                if (kv.Value.GuidItem != Guid.Empty && !seenGuids.Add(kv.Value.GuidItem))
                {
                    toRemove.Add(kv.Key);
                }
            }
            foreach (var k in toRemove) dict.Remove(k);
        }

        private static bool IsProcessRunningByName(string processName)
        {
            try
            {
                var procs = Process.GetProcessesByName(TrayHideSettings.CleanProcessName(processName));
                try
                {
                    foreach (var p in procs)
                    {
                        if (TrayNativeMethods.IsProcessAlive((uint)p.Id)) return true;
                    }
                }
                finally
                {
                    foreach (var p in procs)
                    {
                        try { p.Dispose(); }
                        catch { }
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private static void SyncRuntimeSnapshot()
        {
            List<HiddenTrayIconRecord> records;
            lock (s_gate)
            {
                records = new List<HiddenTrayIconRecord>(s_hidden.Count);
                foreach (var kv in s_hidden)
                {
                    records.Add(new HiddenTrayIconRecord
                    {
                        Hwnd = kv.Key.Hwnd,
                        UId = (kv.Value.GuidItem != Guid.Empty && kv.Value.RealUId.HasValue) ? kv.Value.RealUId.Value : kv.Key.UId,
                        Guid = kv.Value.GuidItem != Guid.Empty ? kv.Value.GuidItem.ToString("D") : string.Empty,
                        Pid = kv.Value.Pid,
                        ProcessName = kv.Value.Proc ?? string.Empty,
                        IsWin11Mode = IsWin11Mode,
                        ViaToolbar = kv.Value.ViaToolbar,
                        ToolbarHwnd = kv.Value.Toolbar.ToInt64(),
                        CommandId = kv.Value.Cmd
                    });
                }
            }
            TrayRuntimeStateStore.UpdateTrayIcons(records);
        }

        internal static bool TryGetIconPixels(IntPtr hIcon, uint ownerPid, out int w, out int h, out byte[] bgra)
        {
            w = 0;
            h = 0;
            bgra = null;

            if (hIcon != IntPtr.Zero && TryIconToBgra(hIcon, out w, out h, out bgra))
            {
                return true;
            }

            string path = TrayNativeMethods.GetProcessFullPath(ownerPid);
            if (string.IsNullOrWhiteSpace(path)) return false;
            return TryGetExeIconPixels(path, out w, out h, out bgra);
        }

        internal static bool TryGetExeIconPixels(string exePath, out int w, out int h, out byte[] bgra)
        {
            w = 0;
            h = 0;
            bgra = null;
            if (string.IsNullOrWhiteSpace(exePath)) return false;

            CachedExeIcon cached;
            if (s_exeIconPixelCache.TryGetValue(exePath, out cached))
            {
                w = cached.Width;
                h = cached.Height;
                bgra = cached.Bgra;
                return bgra != null;
            }

            var large = new IntPtr[1];
            var small = new IntPtr[1];
            bool ok = false;
            try
            {
                uint extracted = Win32.ExtractIconExW(exePath, 0, large, small, 1);
                if (extracted > 0)
                {
                    if (small[0] != IntPtr.Zero)
                    {
                        ok = TryIconToBgra(small[0], out w, out h, out bgra);
                    }
                    if (!ok && large[0] != IntPtr.Zero)
                    {
                        ok = TryIconToBgra(large[0], out w, out h, out bgra);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                if (small[0] != IntPtr.Zero) Win32.DestroyIcon(small[0]);
                if (large[0] != IntPtr.Zero) Win32.DestroyIcon(large[0]);
            }

            if (s_exeIconPixelCache.Count > 256)
            {
                s_exeIconPixelCache.Clear();
            }
            s_exeIconPixelCache[exePath] = new CachedExeIcon { Width = w, Height = h, Bgra = bgra };
            return ok;
        }

        private static bool TryIconToBgra(IntPtr hIcon, out int w, out int h, out byte[] bgra)
        {
            w = 0;
            h = 0;
            bgra = null;
            ICONINFO ii;
            if (!Win32.GetIconInfo(hIcon, out ii)) return false;

            try
            {
                if (ii.hbmColor == IntPtr.Zero) return false;
                BITMAP bm;
                if (Win32.GetObjectW(ii.hbmColor, Marshal.SizeOf(typeof(BITMAP)), out bm) == 0) return false;

                w = bm.bmWidth;
                h = bm.bmHeight;
                if (w <= 0 || h <= 0 || w > 256 || h > 256) return false;

                byte[] pixels = ReadBits(ii.hbmColor, w, h);
                if (pixels == null) return false;

                bool hasAlpha = false;
                for (int i = 3; i < pixels.Length; i += 4)
                {
                    if (pixels[i] != 0)
                    {
                        hasAlpha = true;
                        break;
                    }
                }

                if (!hasAlpha)
                {
                    byte[] mask = ii.hbmMask != IntPtr.Zero ? ReadBits(ii.hbmMask, w, h) : null;
                    for (int i = 0; i < w * h; i++)
                    {
                        bool opaque = mask == null || mask[i * 4] == 0;
                        pixels[i * 4 + 3] = (byte)(opaque ? 255 : 0);
                        if (!opaque)
                        {
                            pixels[i * 4] = 0;
                            pixels[i * 4 + 1] = 0;
                            pixels[i * 4 + 2] = 0;
                        }
                    }
                }
                else
                {
                    bool straight = false;
                    for (int i = 0; i < w * h; i++)
                    {
                        byte a = pixels[i * 4 + 3];
                        if (pixels[i * 4] > a || pixels[i * 4 + 1] > a || pixels[i * 4 + 2] > a)
                        {
                            straight = true;
                            break;
                        }
                    }
                    if (straight)
                    {
                        for (int i = 0; i < w * h; i++)
                        {
                            int a = pixels[i * 4 + 3];
                            pixels[i * 4] = (byte)(pixels[i * 4] * a / 255);
                            pixels[i * 4 + 1] = (byte)(pixels[i * 4 + 1] * a / 255);
                            pixels[i * 4 + 2] = (byte)(pixels[i * 4 + 2] * a / 255);
                        }
                    }
                }

                bgra = pixels;
                return true;
            }
            finally
            {
                if (ii.hbmColor != IntPtr.Zero) Win32.DeleteObject(ii.hbmColor);
                if (ii.hbmMask != IntPtr.Zero) Win32.DeleteObject(ii.hbmMask);
            }
        }

        private static byte[] ReadBits(IntPtr hbm, int w, int h)
        {
            var bi = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                biWidth = w,
                biHeight = -h,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };
            var buf = new byte[w * h * 4];
            IntPtr hdc = TrayNativeMethods.GetDC(IntPtr.Zero);
            try
            {
                int lines = Win32.GetDIBits(hdc, hbm, 0, (uint)h, buf, ref bi, 0);
                return lines == 0 ? null : buf;
            }
            finally
            {
                TrayNativeMethods.ReleaseDC(IntPtr.Zero, hdc);
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATAW
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szTip;
            public uint dwState;
            public uint dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string szInfo;
            public uint uTimeoutOrVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ICONINFO
        {
            public bool fIcon;
            public uint xHotspot;
            public uint yHotspot;
            public IntPtr hbmMask;
            public IntPtr hbmColor;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAP
        {
            public int bmType;
            public int bmWidth;
            public int bmHeight;
            public int bmWidthBytes;
            public ushort bmPlanes;
            public ushort bmBitsPixel;
            public IntPtr bmBits;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        private static class Win32
        {
            [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

            [DllImport("user32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

            [DllImport("user32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool DestroyIcon(IntPtr hIcon);

            [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
            public static extern uint ExtractIconExW(string lpszFile, int nIconIndex, IntPtr[] phiconLarge, IntPtr[] phiconSmall, uint nIcons);

            [DllImport("gdi32.dll")]
            public static extern int GetObjectW(IntPtr h, int c, out BITMAP pv);

            [DllImport("gdi32.dll")]
            public static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint cLines, byte[] lpvBits, ref BITMAPINFOHEADER lpbmi, uint usage);

            [DllImport("gdi32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool DeleteObject(IntPtr ho);
        }
    }
}
