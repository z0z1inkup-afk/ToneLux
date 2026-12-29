using Microsoft.Win32;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace EarTrumpet.DataModel.TrayHide
{
    /// <summary>
    /// Windows 11 (22H2+ Build &gt;= 22621) 系统托盘图标枚举器：
    /// 1. 通过原生 COM VTable 调用 IUIAutomation（零 RCW），兼容 x86/x64 双 VARIANT 布局；
    /// 2. 结合 HKCU\Control Panel\NotifyIconSettings、运行中进程顶层及 HWND_MESSAGE 窗口枚举定位候选句柄与 uID；
    /// 3. 100% 使用纯只读的 Shell_NotifyIconGetRect（零副作用、严禁发送 NIM_MODIFY）锁定有效 (hWnd, uID)。
    /// </summary>
    public sealed class Win11TrayEnumerator : ITrayIconEnumerator
    {
        private const int TreeScopeDescendants = 4;
        private const int UiaControlTypePropertyId = 30003;
        private const int UiaButtonControlTypeId = 50000;
        private const int CoInitMultiThreaded = 0;
        private const int CoInitApartmentThreaded = 2;
        private const int RpcEChangedMode = unchecked((int)0x80010106);
        private const int CoENotInitialized = unchecked((int)0x800401F0);

        private sealed class VersionInfoCacheEntry
        {
            public string FileDesc;
            public string ProdName;
        }

        private static readonly ConcurrentDictionary<string, VersionInfoCacheEntry> s_versionInfoCache =
            new ConcurrentDictionary<string, VersionInfoCacheEntry>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<Guid, string> s_knownFolderCache =
            new ConcurrentDictionary<Guid, string>();

        private static readonly HashSet<string> s_ignoredSystemProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "explorer", "svchost", "conhost", "csrss", "dwm", "winlogon", "fontdrvhost",
            "sihost", "ctfmon", "dllhost", "RuntimeBroker", "SearchHost", "SearchApp",
            "StartMenuExperienceHost", "ShellExperienceHost", "TextInputHost", "LockApp",
            "ApplicationFrameHost", "SystemSettings", "WmiPrvSE", "backgroundTaskHost",
            "MsMpEng", "smartscreen", "CompPkgSrv", "WidgetService", "Widgets",
            "msedgewebview2", "Taskmgr", "audiodg", "spoolsv", "SearchIndexer",
            "AggregatorHost", "ShellHost"
        };

        private static readonly uint[] CommonProbeUIds = new uint[]
        {
            0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10,
            11, 12, 13, 14, 15, 16, 17, 18, 19, 20,
            21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32,
            64, 100, 101, 102,
            128, 129, 130, 131, 132, 133, 134, 135,
            200, 1000, 1001, 1024, 1025, 1026,
            2000, 3000, 4096, 5000
        };

        private sealed class UiaTrayButton
        {
            public string Name;
            public string AutomationId;
            public bool InOverflow;

            public UiaTrayButton(string name, string automationId, bool inOverflow)
            {
                Name = name;
                AutomationId = automationId;
                InOverflow = inOverflow;
            }
        }

        private sealed class RegistryTrayMeta
        {
            public string ProcessName;
            public string ExePath;
            public string InitialTooltip;
            public uint? UId;
            public bool IsPromoted;
            public Guid GuidItem;

            public RegistryTrayMeta(string processName, string exePath, string initialTooltip, uint? uId, bool isPromoted, Guid guidItem)
            {
                ProcessName = processName;
                ExePath = exePath;
                InitialTooltip = initialTooltip;
                UId = uId;
                IsPromoted = isPromoted;
                GuidItem = guidItem;
            }
        }

        private sealed class IconHit
        {
            public IntPtr Hwnd;
            public uint UId;
            public Guid GuidItem;
            public uint? RealUId;

            public IconHit(IntPtr hwnd, uint uid, Guid guidItem, uint? realUId)
            {
                Hwnd = hwnd;
                UId = uid;
                GuidItem = guidItem;
                RealUId = realUId;
            }
        }

        private struct HwndUidKey : IEquatable<HwndUidKey>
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

        private sealed class ProcessWindowGroup
        {
            private bool _versionLoaded;
            private string _fileDescription = string.Empty;
            private string _productName = string.Empty;

            public uint Pid;
            public string ProcessName;
            public string ExePath;
            public string MainTitle = string.Empty;
            public List<IntPtr> Hwnds = new List<IntPtr>();

            public string FileDescription
            {
                get { EnsureVersionInfoLoaded(); return _fileDescription; }
            }

            public string ProductName
            {
                get { EnsureVersionInfoLoaded(); return _productName; }
            }

            private void EnsureVersionInfoLoaded()
            {
                if (_versionLoaded) return;
                _versionLoaded = true;
                if (string.IsNullOrWhiteSpace(ExePath)) return;

                VersionInfoCacheEntry cached;
                if (s_versionInfoCache.TryGetValue(ExePath, out cached))
                {
                    _fileDescription = cached.FileDesc;
                    _productName = cached.ProdName;
                    return;
                }

                if (File.Exists(ExePath))
                {
                    try
                    {
                        var fvi = FileVersionInfo.GetVersionInfo(ExePath);
                        _fileDescription = fvi.FileDescription != null ? fvi.FileDescription.Trim() : string.Empty;
                        _productName = fvi.ProductName != null ? fvi.ProductName.Trim() : string.Empty;
                    }
                    catch
                    {
                    }

                    if (s_versionInfoCache.Count > 256)
                    {
                        s_versionInfoCache.Clear();
                    }
                    s_versionInfoCache[ExePath] = new VersionInfoCacheEntry
                    {
                        FileDesc = _fileDescription,
                        ProdName = _productName
                    };
                }
            }
        }

        public IEnumerable<TrayIconInfo> GetTrayIcons(bool withIcons = true, HashSet<string> processFilter = null)
        {
            var results = new List<TrayIconInfo>();
            var matchedKeys = new HashSet<HwndUidKey>();
            var matchedGuids = new HashSet<Guid>();

            // 1. 先纳入本程序已深度隐藏且仍存活的图标
            foreach (var item in SystemTrayManager.GetHiddenEntriesSnapshot())
            {
                if (item.Entry.GuidItem != Guid.Empty && !matchedGuids.Add(item.Entry.GuidItem))
                {
                    continue;
                }
                if (!matchedKeys.Add(new HwndUidKey(item.Hwnd.ToInt64(), item.UId)))
                {
                    continue;
                }
                if (processFilter != null && !processFilter.Contains(item.Entry.Proc))
                {
                    continue;
                }

                int iw = 0;
                int ih = 0;
                byte[] bgra = null;
                if (withIcons)
                {
                    if (item.Entry.IconBgra != null && item.Entry.IconWidth > 0 && item.Entry.IconHeight > 0)
                    {
                        iw = item.Entry.IconWidth;
                        ih = item.Entry.IconHeight;
                        bgra = item.Entry.IconBgra;
                    }
                    else
                    {
                        SystemTrayManager.TryGetIconPixels(IntPtr.Zero, item.Entry.Pid, out iw, out ih, out bgra);
                    }
                }

                results.Add(new TrayIconInfo
                {
                    ProcessName = item.Entry.Proc,
                    DisplayText = string.IsNullOrWhiteSpace(item.Entry.DisplayText) ? item.Entry.Proc : item.Entry.DisplayText,
                    Pid = item.Entry.Pid,
                    OwnerHwnd = item.Hwnd,
                    UId = item.UId,
                    CommandId = item.Entry.Cmd,
                    Toolbar = IntPtr.Zero,
                    GuidItem = item.Entry.GuidItem,
                    RealUId = item.Entry.RealUId,
                    InOverflow = item.Entry.InOverflow,
                    IsHidden = true,
                    IconWidth = iw,
                    IconHeight = ih,
                    IconBgra = bgra,
                    ExePath = item.Entry.ExePath ?? string.Empty
                });
            }

            // 2 & 3. 并行读取 Win11 NotifyIconSettings、运行中进程窗口集合与原生 VTable IUIAutomation 按钮
            var regTask = Task.Run(() => ReadNotifyIconSettings());
            var procTask = Task.Run(() => CollectRunningProcessWindows(processFilter));
            var uiaTask = Task.Run(() => ReadUiaTrayButtons());
            Task.WhenAll(regTask, procTask, uiaTask).GetAwaiter().GetResult();

            List<RegistryTrayMeta> regEntries = regTask.Result;
            Dictionary<uint, ProcessWindowGroup> procGroups = procTask.Result;
            List<UiaTrayButton> uiaButtons = uiaTask.Result;

            var regExePathByProc = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in regEntries)
            {
                if (!regExePathByProc.ContainsKey(r.ProcessName) &&
                    !string.IsNullOrWhiteSpace(r.ExePath) &&
                    File.Exists(r.ExePath))
                {
                    regExePathByProc[r.ProcessName] = r.ExePath;
                }
            }

            if (procGroups.Count == 0)
            {
                return results;
            }

            var usedUiaIndices = new HashSet<int>();
            var byProcName = new Dictionary<string, List<ProcessWindowGroup>>(StringComparer.OrdinalIgnoreCase);
            foreach (var grp in procGroups.Values)
            {
                List<ProcessWindowGroup> list;
                if (!byProcName.TryGetValue(grp.ProcessName, out list))
                {
                    list = new List<ProcessWindowGroup>();
                    byProcName[grp.ProcessName] = list;
                }
                list.Add(grp);
            }

            // 4. 第一轮：以 NotifyIconSettings 为线索精准试探运行中软件的 (hWnd, uID / GuidItem)
            var regByProc = regEntries
                .Where(r => processFilter == null || processFilter.Contains(r.ProcessName))
                .GroupBy(r => r.ProcessName, StringComparer.OrdinalIgnoreCase);

            foreach (var group in regByProc)
            {
                string procName = group.Key;
                List<ProcessWindowGroup> runningGroups;
                if (!byProcName.TryGetValue(procName, out runningGroups) || runningGroups.Count == 0)
                {
                    continue;
                }

                var nonGuidRegUIds = new List<uint>();
                var candidateUIds = new List<uint>();
                var candidateGuids = new List<Guid>();
                var guidToRegUIds = new Dictionary<Guid, List<uint>>();
                bool allRegHaveGuid = true;

                foreach (var reg in group)
                {
                    if (reg.GuidItem != Guid.Empty)
                    {
                        if (!candidateGuids.Contains(reg.GuidItem))
                        {
                            candidateGuids.Add(reg.GuidItem);
                        }
                        if (reg.UId.HasValue)
                        {
                            List<uint> uidList;
                            if (!guidToRegUIds.TryGetValue(reg.GuidItem, out uidList))
                            {
                                uidList = new List<uint>();
                                guidToRegUIds[reg.GuidItem] = uidList;
                            }
                            if (!uidList.Contains(reg.UId.Value))
                            {
                                uidList.Add(reg.UId.Value);
                            }
                        }
                    }
                    else
                    {
                        allRegHaveGuid = false;
                        if (reg.UId.HasValue && !nonGuidRegUIds.Contains(reg.UId.Value))
                        {
                            nonGuidRegUIds.Add(reg.UId.Value);
                        }
                    }
                }

                foreach (uint u in nonGuidRegUIds)
                {
                    if (!candidateUIds.Contains(u)) candidateUIds.Add(u);
                }
                foreach (uint u in CommonProbeUIds)
                {
                    if (!candidateUIds.Contains(u)) candidateUIds.Add(u);
                }

                foreach (var pGroup in runningGroups)
                {
                    var foundHits = ProbeProcessIcons(
                        pGroup,
                        candidateUIds,
                        candidateGuids,
                        matchedKeys,
                        matchedGuids,
                        guidToRegUIds,
                        allRegHaveGuid,
                        nonGuidRegUIds,
                        false,
                        null,
                        true);

                    if (foundHits.Count == 0 &&
                        !(allRegHaveGuid && candidateGuids.Count > 0 && candidateGuids.All(matchedGuids.Contains)))
                    {
                        List<IntPtr> childHwnds = CollectChildWindowsForGroup(pGroup, 64);
                        if (childHwnds.Count > 0)
                        {
                            pGroup.Hwnds.AddRange(childHwnds);
                            foundHits = ProbeProcessIcons(
                                pGroup,
                                candidateUIds,
                                candidateGuids,
                                matchedKeys,
                                matchedGuids,
                                guidToRegUIds,
                                allRegHaveGuid,
                                nonGuidRegUIds,
                                false,
                                childHwnds,
                                true);
                        }
                    }

                    string fallbackRegExe;
                    string effectiveExePath = !string.IsNullOrWhiteSpace(pGroup.ExePath)
                        ? pGroup.ExePath
                        : (group.Select(r => r.ExePath).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
                            ?? (regExePathByProc.TryGetValue(pGroup.ProcessName, out fallbackRegExe) ? fallbackRegExe : string.Empty));

                    foreach (var hit in foundHits)
                    {
                        matchedKeys.Add(new HwndUidKey(hit.Hwnd.ToInt64(), hit.UId));

                        int uiaIdx = FindBestMatchingUiaIndex(uiaButtons, usedUiaIndices, pGroup, group.FirstOrDefault());
                        string display;
                        bool inOverflow = !group.Any(r => r.IsPromoted);

                        if (uiaIdx >= 0)
                        {
                            usedUiaIndices.Add(uiaIdx);
                            display = uiaButtons[uiaIdx].Name;
                            inOverflow = uiaButtons[uiaIdx].InOverflow;
                        }
                        else
                        {
                            display = group
                                .Select(r => r.InitialTooltip)
                                .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))
                                ?? (!string.IsNullOrWhiteSpace(pGroup.FileDescription) ? pGroup.FileDescription : pGroup.ProcessName);
                        }

                        display = CleanTip(display, pGroup.ProcessName);

                        int iw = 0;
                        int ih = 0;
                        byte[] bgra = null;
                        if (withIcons)
                        {
                            if (string.IsNullOrWhiteSpace(effectiveExePath) ||
                                !SystemTrayManager.TryGetExeIconPixels(effectiveExePath, out iw, out ih, out bgra))
                            {
                                SystemTrayManager.TryGetIconPixels(IntPtr.Zero, pGroup.Pid, out iw, out ih, out bgra);
                            }
                        }

                        results.Add(new TrayIconInfo
                        {
                            ProcessName = pGroup.ProcessName,
                            DisplayText = display,
                            Pid = pGroup.Pid,
                            OwnerHwnd = hit.Hwnd,
                            UId = hit.UId,
                            CommandId = 0,
                            Toolbar = IntPtr.Zero,
                            GuidItem = hit.GuidItem,
                            RealUId = hit.RealUId,
                            InOverflow = inOverflow,
                            IsHidden = false,
                            IconWidth = iw,
                            IconHeight = ih,
                            IconBgra = bgra,
                            ExePath = effectiveExePath
                        });
                    }
                }
            }

            // 5. 第二轮：针对未被注册表命中的 UIA 实时按钮，按名称反向匹配存活进程并探测 uID
            var allRunningGroups = procGroups.Values.ToList();
            for (int i = 0; i < uiaButtons.Count; i++)
            {
                if (usedUiaIndices.Contains(i)) continue;
                var btn = uiaButtons[i];

                var candidates = RankProcessesForUiaName(btn.Name, allRunningGroups);
                bool matched = false;
                foreach (var pGroup in candidates)
                {
                    if (results.Any(r => r.Pid == pGroup.Pid))
                    {
                        matched = true;
                        break;
                    }

                    var hits = ProbeProcessIcons(
                        pGroup,
                        CommonProbeUIds,
                        new List<Guid>(),
                        matchedKeys,
                        matchedGuids,
                        null,
                        false,
                        null,
                        true,
                        null,
                        true);

                    if (hits.Count == 0)
                    {
                        var childHwnds = CollectChildWindowsForGroup(pGroup, 32);
                        if (childHwnds.Count > 0)
                        {
                            pGroup.Hwnds.AddRange(childHwnds);
                            hits = ProbeProcessIcons(
                                pGroup,
                                CommonProbeUIds,
                                new List<Guid>(),
                                matchedKeys,
                                matchedGuids,
                                null,
                                false,
                                null,
                                true,
                                childHwnds,
                                true);
                        }
                    }

                    if (hits.Count > 0)
                    {
                        var hit = hits[0];
                        int iw = 0;
                        int ih = 0;
                        byte[] bgra = null;
                        if (withIcons)
                        {
                            if (string.IsNullOrWhiteSpace(pGroup.ExePath) ||
                                !SystemTrayManager.TryGetExeIconPixels(pGroup.ExePath, out iw, out ih, out bgra))
                            {
                                SystemTrayManager.TryGetIconPixels(IntPtr.Zero, pGroup.Pid, out iw, out ih, out bgra);
                            }
                        }

                        results.Add(new TrayIconInfo
                        {
                            ProcessName = pGroup.ProcessName,
                            DisplayText = CleanTip(btn.Name, pGroup.ProcessName),
                            Pid = pGroup.Pid,
                            OwnerHwnd = hit.Hwnd,
                            UId = hit.UId,
                            CommandId = 0,
                            Toolbar = IntPtr.Zero,
                            GuidItem = hit.GuidItem,
                            RealUId = hit.RealUId,
                            InOverflow = btn.InOverflow,
                            IsHidden = false,
                            IconWidth = iw,
                            IconHeight = ih,
                            IconBgra = bgra,
                            ExePath = pGroup.ExePath
                        });
                        usedUiaIndices.Add(i);
                        matched = true;
                        break;
                    }
                }

                if (matched) continue;
            }

            return results;
        }

        private static List<IconHit> ProbeProcessIcons(
            ProcessWindowGroup pGroup,
            IReadOnlyList<uint> candidateUIds,
            IReadOnlyList<Guid> candidateGuids,
            HashSet<HwndUidKey> alreadyMatched,
            HashSet<Guid> matchedGuids,
            Dictionary<Guid, List<uint>> guidToRegUIds,
            bool skipCommonProbeIfGuidHit,
            IReadOnlyList<uint> nonGuidRegUIds,
            bool stopAtFirstHit,
            IReadOnlyList<IntPtr> targetHwnds,
            bool probeHwndAsUId)
        {
            var hits = new List<IconHit>();
            IReadOnlyList<IntPtr> hwnds = targetHwnds ?? pGroup.Hwnds;

            // 1. 优先按 GuidItem 探测（优先绑定不可见后台消息窗口）
            foreach (Guid guid in candidateGuids)
            {
                if (guid == Guid.Empty || matchedGuids.Contains(guid))
                {
                    continue;
                }

                uint syntheticUid = unchecked((uint)guid.GetHashCode());
                IntPtr preferredHost = IntPtr.Zero;
                IntPtr fallbackHost = IntPtr.Zero;
                foreach (IntPtr hwnd in hwnds)
                {
                    if (!TrayNativeMethods.IsWindow(hwnd)) continue;
                    if (alreadyMatched.Contains(new HwndUidKey(hwnd.ToInt64(), syntheticUid)))
                    {
                        continue;
                    }
                    if (fallbackHost == IntPtr.Zero) fallbackHost = hwnd;
                    if (!TrayNativeMethods.IsWindowVisible(hwnd))
                    {
                        preferredHost = hwnd;
                        break;
                    }
                }

                IntPtr bindHwnd = preferredHost != IntPtr.Zero ? preferredHost : fallbackHost;
                if (bindHwnd != IntPtr.Zero && SystemTrayManager.ProbeIconExists(bindHwnd, 0, guid))
                {
                    matchedGuids.Add(guid);
                    alreadyMatched.Add(new HwndUidKey(bindHwnd.ToInt64(), syntheticUid));
                    uint? realUid = null;
                    List<uint> assocUids;
                    if (guidToRegUIds != null && guidToRegUIds.TryGetValue(guid, out assocUids))
                    {
                        if (assocUids.Count > 0) realUid = assocUids[0];
                        foreach (uint u in assocUids)
                        {
                            alreadyMatched.Add(new HwndUidKey(bindHwnd.ToInt64(), u));
                        }
                    }
                    hits.Add(new IconHit(bindHwnd, syntheticUid, guid, realUid));
                    if (stopAtFirstHit) return hits;
                }
            }

            if (skipCommonProbeIfGuidHit &&
                candidateGuids.Count > 0 &&
                candidateGuids.All(matchedGuids.Contains) &&
                (nonGuidRegUIds == null || nonGuidRegUIds.Count == 0))
            {
                return hits;
            }

            IReadOnlyList<uint> uidsToProbe = (skipCommonProbeIfGuidHit && hits.Count > 0)
                ? (nonGuidRegUIds ?? new uint[0])
                : candidateUIds;

            if (uidsToProbe.Count == 0 && !probeHwndAsUId)
            {
                return hits;
            }

            foreach (IntPtr hwnd in hwnds)
            {
                if (!TrayNativeMethods.IsWindow(hwnd)) continue;

                if (probeHwndAsUId)
                {
                    uint hwndAsUid = unchecked((uint)hwnd.ToInt64());
                    var hwndKey = new HwndUidKey(hwnd.ToInt64(), hwndAsUid);
                    if (hwndAsUid != 0 && !alreadyMatched.Contains(hwndKey))
                    {
                        if (SystemTrayManager.ProbeIconExists(hwnd, hwndAsUid))
                        {
                            alreadyMatched.Add(hwndKey);
                            hits.Add(new IconHit(hwnd, hwndAsUid, Guid.Empty, null));
                            if (stopAtFirstHit) return hits;
                        }
                    }
                }

                foreach (uint uid in uidsToProbe)
                {
                    var key = new HwndUidKey(hwnd.ToInt64(), uid);
                    if (alreadyMatched.Contains(key))
                    {
                        continue;
                    }

                    if (SystemTrayManager.ProbeIconExists(hwnd, uid))
                    {
                        alreadyMatched.Add(key);
                        hits.Add(new IconHit(hwnd, uid, Guid.Empty, null));
                        if (stopAtFirstHit) return hits;
                    }
                }
            }

            return hits;
        }

        private static List<IntPtr> CollectChildWindowsForGroup(ProcessWindowGroup pGroup, int maxNewHwnds)
        {
            var childHwnds = new List<IntPtr>();
            if (pGroup.Hwnds.Count == 0 || maxNewHwnds <= 0)
            {
                return childHwnds;
            }

            var existing = new HashSet<IntPtr>(pGroup.Hwnds);
            var added = new HashSet<IntPtr>();
            var parentSnapshot = pGroup.Hwnds.ToArray();

            foreach (IntPtr parentHwnd in parentSnapshot)
            {
                if (childHwnds.Count >= maxNewHwnds) break;
                if (parentHwnd == IntPtr.Zero || !TrayNativeMethods.IsWindow(parentHwnd)) continue;

                TrayNativeMethods.EnumChildWindows(parentHwnd, (child, lParam) =>
                {
                    if (child == IntPtr.Zero || !TrayNativeMethods.IsWindow(child))
                    {
                        return true;
                    }
                    uint childPid;
                    TrayNativeMethods.GetWindowThreadProcessId(child, out childPid);
                    if (childPid != pGroup.Pid)
                    {
                        return true;
                    }
                    if (!existing.Contains(child) && added.Add(child))
                    {
                        childHwnds.Add(child);
                        if (childHwnds.Count >= maxNewHwnds)
                        {
                            return false;
                        }
                    }
                    return true;
                }, IntPtr.Zero);
            }

            return childHwnds;
        }

        private static int FindBestMatchingUiaIndex(
            List<UiaTrayButton> buttons,
            HashSet<int> usedIndices,
            ProcessWindowGroup pGroup,
            RegistryTrayMeta regMeta)
        {
            int bestIdx = -1;
            int bestScore = 0;
            for (int i = 0; i < buttons.Count; i++)
            {
                if (usedIndices.Contains(i)) continue;
                int score = ScoreNameMatch(buttons[i].Name, pGroup, regMeta != null ? regMeta.InitialTooltip : null);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestIdx = i;
                }
            }
            return bestScore >= 2 ? bestIdx : -1;
        }

        private static IEnumerable<ProcessWindowGroup> RankProcessesForUiaName(
            string uiaName,
            IEnumerable<ProcessWindowGroup> groups)
        {
            return groups
                .Select(g => new { Group = g, Score = ScoreNameMatch(uiaName, g, null) })
                .Where(x => x.Score >= 2)
                .OrderByDescending(x => x.Score)
                .Select(x => x.Group);
        }

        private static int ScoreNameMatch(string uiaName, ProcessWindowGroup pGroup, string regTooltip)
        {
            if (string.IsNullOrWhiteSpace(uiaName)) return 0;

            if (!string.IsNullOrWhiteSpace(regTooltip))
            {
                if (string.Equals(uiaName, regTooltip, StringComparison.OrdinalIgnoreCase)) return 10;
                if (TrayNativeMethods.ContainsIgnoreCase(uiaName, regTooltip) ||
                    TrayNativeMethods.ContainsIgnoreCase(regTooltip, uiaName)) return 7;
            }

            if (!string.IsNullOrWhiteSpace(pGroup.FileDescription))
            {
                if (string.Equals(uiaName, pGroup.FileDescription, StringComparison.OrdinalIgnoreCase)) return 9;
                if (TrayNativeMethods.ContainsIgnoreCase(uiaName, pGroup.FileDescription) ||
                    TrayNativeMethods.ContainsIgnoreCase(pGroup.FileDescription, uiaName)) return 6;
            }

            if (!string.IsNullOrWhiteSpace(pGroup.ProductName))
            {
                if (string.Equals(uiaName, pGroup.ProductName, StringComparison.OrdinalIgnoreCase)) return 8;
                if (TrayNativeMethods.ContainsIgnoreCase(uiaName, pGroup.ProductName) ||
                    TrayNativeMethods.ContainsIgnoreCase(pGroup.ProductName, uiaName)) return 5;
            }

            if (TrayNativeMethods.ContainsIgnoreCase(uiaName, pGroup.ProcessName))
            {
                return 4;
            }

            if (!string.IsNullOrWhiteSpace(pGroup.MainTitle) &&
                (TrayNativeMethods.ContainsIgnoreCase(uiaName, pGroup.MainTitle) ||
                 TrayNativeMethods.ContainsIgnoreCase(pGroup.MainTitle, uiaName)))
            {
                return 3;
            }

            string compactUia = CompactToken(uiaName);
            if (compactUia.Length >= 3)
            {
                string compactDesc = CompactToken(pGroup.FileDescription);
                if (compactDesc.Length >= 3 &&
                    (TrayNativeMethods.ContainsIgnoreCase(compactUia, compactDesc) ||
                     TrayNativeMethods.ContainsIgnoreCase(compactDesc, compactUia)))
                {
                    return 6;
                }

                string compactProd = CompactToken(pGroup.ProductName);
                if (compactProd.Length >= 3 &&
                    (TrayNativeMethods.ContainsIgnoreCase(compactUia, compactProd) ||
                     TrayNativeMethods.ContainsIgnoreCase(compactProd, compactUia)))
                {
                    return 5;
                }

                string compactProc = CompactToken(pGroup.ProcessName);
                if (compactProc.Length >= 3 &&
                    TrayNativeMethods.ContainsIgnoreCase(compactUia, compactProc))
                {
                    return 4;
                }
            }

            return 0;
        }

        private static string CompactToken(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            return new string(text.Where(c => !char.IsWhiteSpace(c) && c != '-' && c != '_' && c != '.').ToArray());
        }

        private static string CleanTip(string raw, string fallbackProc)
        {
            string tip = (raw ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (tip.Length > 80) tip = tip.Substring(0, 80);
            return string.IsNullOrWhiteSpace(tip) ? fallbackProc : tip;
        }

        private static Dictionary<uint, ProcessWindowGroup> CollectRunningProcessWindows(HashSet<string> processFilter)
        {
            var map = new Dictionary<uint, ProcessWindowGroup>();
            var skippedPids = new HashSet<uint>();
            uint selfPid = TrayNativeMethods.CurrentProcessId;

            Action<IntPtr> addHwnd = hwnd =>
            {
                if (hwnd == IntPtr.Zero || !TrayNativeMethods.IsWindow(hwnd)) return;
                uint pid;
                TrayNativeMethods.GetWindowThreadProcessId(hwnd, out pid);
                if (pid == 0 || pid == selfPid || skippedPids.Contains(pid)) return;

                ProcessWindowGroup grp;
                if (!map.TryGetValue(pid, out grp))
                {
                    string exePath = TrayNativeMethods.GetProcessFullPath(pid);
                    string proc = !string.IsNullOrWhiteSpace(exePath)
                        ? Path.GetFileNameWithoutExtension(exePath)
                        : SystemTrayManager.ResolveProcessName(pid);

                    if (string.IsNullOrWhiteSpace(proc) ||
                        string.Equals(proc, "explorer", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(proc, "ToneLux", StringComparison.OrdinalIgnoreCase) ||
                        (processFilter == null && s_ignoredSystemProcesses.Contains(proc)) ||
                        (processFilter != null && !processFilter.Contains(proc)))
                    {
                        skippedPids.Add(pid);
                        return;
                    }

                    grp = new ProcessWindowGroup
                    {
                        Pid = pid,
                        ProcessName = proc,
                        ExePath = exePath ?? string.Empty,
                        MainTitle = TrayNativeMethods.GetWindowTitle(hwnd)
                    };
                    map[pid] = grp;
                }

                if (!grp.Hwnds.Contains(hwnd))
                {
                    grp.Hwnds.Add(hwnd);
                }
            };

            TrayNativeMethods.EnumWindows((hWnd, lParam) =>
            {
                addHwnd(hWnd);
                return true;
            }, IntPtr.Zero);

            IntPtr msgHwnd = IntPtr.Zero;
            int guard = 0;
            while (guard++ < 4096)
            {
                msgHwnd = TrayNativeMethods.FindWindowExW(TrayNativeMethods.HWND_MESSAGE, msgHwnd, null, null);
                if (msgHwnd == IntPtr.Zero) break;
                addHwnd(msgHwnd);
            }

            return map;
        }

        private static List<RegistryTrayMeta> ReadNotifyIconSettings()
        {
            var list = new List<RegistryTrayMeta>();
            try
            {
                using (RegistryKey root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings", false))
                {
                    if (root == null) return list;

                    foreach (string subName in root.GetSubKeyNames())
                    {
                        try
                        {
                            using (RegistryKey sub = root.OpenSubKey(subName, false))
                            {
                                if (sub == null) continue;

                                string rawExe = sub.GetValue("ExecutablePath") as string;
                                if (string.IsNullOrWhiteSpace(rawExe)) continue;

                                string resolvedExe = ResolveKnownFolderPrefix(rawExe);
                                string procName = Path.GetFileNameWithoutExtension(resolvedExe);
                                if (string.IsNullOrWhiteSpace(procName) ||
                                    string.Equals(procName, "explorer", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(procName, "ToneLux", StringComparison.OrdinalIgnoreCase))
                                {
                                    continue;
                                }

                                uint? uid = null;
                                object uidObj = sub.GetValue("UID");
                                if (uidObj is int) uid = unchecked((uint)(int)uidObj);
                                else if (uidObj is long) uid = unchecked((uint)(long)uidObj);

                                int promotedVal = 0;
                                object promotedObj = sub.GetValue("IsPromoted");
                                if (promotedObj is int) promotedVal = (int)promotedObj;
                                bool isPromoted = promotedVal != 0;

                                string tooltip = (sub.GetValue("InitialTooltip") as string ?? string.Empty).Trim();

                                Guid iconGuid = Guid.Empty;
                                string gs = sub.GetValue("IconGuid") as string;
                                Guid parsed;
                                if (!string.IsNullOrEmpty(gs) && Guid.TryParse(gs, out parsed))
                                {
                                    iconGuid = parsed;
                                }

                                list.Add(new RegistryTrayMeta(procName, resolvedExe, tooltip, uid, isPromoted, iconGuid));
                            }
                        }
                        catch
                        {
                            // 跳过异常子键
                        }
                    }
                }
            }
            catch
            {
                // ignore
            }
            return list;
        }

        private static string ResolveKnownFolderPrefix(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return path;
            if (path.Length >= 38 && path[0] == '{' && path[37] == '}')
            {
                Guid folderGuid;
                if (Guid.TryParse(path.Substring(0, 38), out folderGuid))
                {
                    string cachedFolder;
                    if (s_knownFolderCache.TryGetValue(folderGuid, out cachedFolder))
                    {
                        return cachedFolder + path.Substring(38);
                    }

                    IntPtr pPath = IntPtr.Zero;
                    try
                    {
                        if (Win32.SHGetKnownFolderPath(ref folderGuid, 0, IntPtr.Zero, out pPath) == 0 && pPath != IntPtr.Zero)
                        {
                            string folder = Marshal.PtrToStringUni(pPath);
                            if (!string.IsNullOrEmpty(folder))
                            {
                                s_knownFolderCache[folderGuid] = folder;
                                return folder + path.Substring(38);
                            }
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        if (pPath != IntPtr.Zero) Marshal.FreeCoTaskMem(pPath);
                    }
                }
            }
            return Environment.ExpandEnvironmentVariables(path);
        }

        internal static bool TryFindVisibleTrayIconPoint(string processName, string displayHint, out TrayNativeMethods.POINT clickPoint)
        {
            clickPoint = default(TrayNativeMethods.POINT);
            bool comInitializedHere = false;
            Guid clsidUia = new Guid("ff48dba4-60ef-4201-aa87-54103eef594e");
            Guid iidUia = new Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");
            IntPtr pUia = IntPtr.Zero;
            IntPtr pTrueCond = IntPtr.Zero;
            IntPtr pRootEl = IntPtr.Zero;
            IntPtr pArray = IntPtr.Zero;

            try
            {
                int hr = Win32.CoCreateInstance(ref clsidUia, IntPtr.Zero, 1, ref iidUia, out pUia);
                if (hr == CoENotInitialized)
                {
                    int initHr = Win32.CoInitializeEx(IntPtr.Zero, CoInitMultiThreaded);
                    if (initHr == RpcEChangedMode)
                    {
                        initHr = Win32.CoInitializeEx(IntPtr.Zero, CoInitApartmentThreaded);
                    }
                    if (initHr == 0 || initHr == 1) comInitializedHere = true;
                    if (initHr != RpcEChangedMode)
                    {
                        hr = Win32.CoCreateInstance(ref clsidUia, IntPtr.Zero, 1, ref iidUia, out pUia);
                    }
                }
                if (hr != 0 || pUia == IntPtr.Zero) return false;

                IntPtr uiaVtbl = Marshal.ReadIntPtr(pUia);
                pTrueCond = CreateButtonOrTrueCondition(pUia, uiaVtbl);
                if (pTrueCond == IntPtr.Zero) return false;

                var elementFromHandle = (UiaElementFromHandleDelegate)Marshal.GetDelegateForFunctionPointer(
                    Marshal.ReadIntPtr(uiaVtbl, 6 * IntPtr.Size),
                    typeof(UiaElementFromHandleDelegate));
                IntPtr shellTray = TrayNativeMethods.FindWindowW("Shell_TrayWnd", null);
                if (shellTray == IntPtr.Zero) return false;

                if (elementFromHandle(pUia, shellTray, out pRootEl) != 0 || pRootEl == IntPtr.Zero) return false;
                IntPtr elVtbl = Marshal.ReadIntPtr(pRootEl);
                var findAll = (UiaFindAllDelegate)Marshal.GetDelegateForFunctionPointer(
                    Marshal.ReadIntPtr(elVtbl, 6 * IntPtr.Size),
                    typeof(UiaFindAllDelegate));
                if (findAll(pRootEl, TreeScopeDescendants, pTrueCond, out pArray) != 0 || pArray == IntPtr.Zero) return false;

                IntPtr arrVtbl = Marshal.ReadIntPtr(pArray);
                var getLength = (UiaArrayLengthDelegate)Marshal.GetDelegateForFunctionPointer(
                    Marshal.ReadIntPtr(arrVtbl, 3 * IntPtr.Size),
                    typeof(UiaArrayLengthDelegate));
                var getElement = (UiaArrayGetElementDelegate)Marshal.GetDelegateForFunctionPointer(
                    Marshal.ReadIntPtr(arrVtbl, 4 * IntPtr.Size),
                    typeof(UiaArrayGetElementDelegate));
                int len;
                if (getLength(pArray, out len) != 0 || len <= 0) return false;

                int bestScore = 0;
                TrayNativeMethods.POINT bestPt = default(TrayNativeMethods.POINT);
                int cap = Math.Min(len, 256);
                for (int i = 0; i < cap; i++)
                {
                    IntPtr pItem = IntPtr.Zero;
                    try
                    {
                        if (getElement(pArray, i, out pItem) != 0 || pItem == IntPtr.Zero) continue;
                        IntPtr itemVtbl = Marshal.ReadIntPtr(pItem);
                        var getCtrlType = (UiaGetIntDelegate)Marshal.GetDelegateForFunctionPointer(
                            Marshal.ReadIntPtr(itemVtbl, 21 * IntPtr.Size),
                            typeof(UiaGetIntDelegate));
                        int ctrlType;
                        if (getCtrlType(pItem, out ctrlType) != 0 || ctrlType != UiaButtonControlTypeId) continue;

                        string autoId = ReadBstrProperty(pItem, itemVtbl, 29);
                        if (!autoId.StartsWith("NotifyItemIcon", StringComparison.OrdinalIgnoreCase)) continue;

                        string name = ReadBstrProperty(pItem, itemVtbl, 23).Trim();
                        if (string.IsNullOrWhiteSpace(name)) continue;

                        int score = 0;
                        if (!string.IsNullOrWhiteSpace(displayHint))
                        {
                            if (string.Equals(name, displayHint, StringComparison.OrdinalIgnoreCase)) score = 10;
                            else if (TrayNativeMethods.ContainsIgnoreCase(name, displayHint) ||
                                     TrayNativeMethods.ContainsIgnoreCase(displayHint, name)) score = 7;
                        }
                        if (score == 0 && TrayNativeMethods.ContainsIgnoreCase(name, processName))
                        {
                            score = 5;
                        }
                        if (score <= bestScore) continue;

                        var getRect = (UiaGetRectDelegate)Marshal.GetDelegateForFunctionPointer(
                            Marshal.ReadIntPtr(itemVtbl, 43 * IntPtr.Size),
                            typeof(UiaGetRectDelegate));
                        TrayNativeMethods.RECT rect;
                        if (getRect(pItem, out rect) != 0 || rect.Width <= 0 || rect.Height <= 0) continue;

                        var pt = new TrayNativeMethods.POINT
                        {
                            X = (rect.Left + rect.Right) / 2,
                            Y = (rect.Top + rect.Bottom) / 2
                        };
                        var getClickable = (UiaGetClickablePointDelegate)Marshal.GetDelegateForFunctionPointer(
                            Marshal.ReadIntPtr(itemVtbl, 84 * IntPtr.Size),
                            typeof(UiaGetClickablePointDelegate));
                        TrayNativeMethods.POINT cPt;
                        int got;
                        if (getClickable(pItem, out cPt, out got) == 0 && got != 0 && rect.Contains(cPt, 4))
                        {
                            pt = cPt;
                        }

                        bestScore = score;
                        bestPt = pt;
                    }
                    finally
                    {
                        ReleaseCom(pItem);
                    }
                }

                if (bestScore > 0)
                {
                    clickPoint = bestPt;
                    return true;
                }
            }
            catch
            {
            }
            finally
            {
                ReleaseCom(pArray);
                ReleaseCom(pRootEl);
                ReleaseCom(pTrueCond);
                ReleaseCom(pUia);
                if (comInitializedHere) Win32.CoUninitialize();
            }
            return false;
        }

        private static List<UiaTrayButton> ReadUiaTrayButtons()
        {
            var buttons = new List<UiaTrayButton>();
            bool comInitializedHere = false;

            Guid clsidUia = new Guid("ff48dba4-60ef-4201-aa87-54103eef594e");
            Guid iidUia = new Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");

            IntPtr pUia = IntPtr.Zero;
            IntPtr pTrueCond = IntPtr.Zero;

            try
            {
                int hr = Win32.CoCreateInstance(ref clsidUia, IntPtr.Zero, 1, ref iidUia, out pUia);
                if (hr == CoENotInitialized)
                {
                    int initHr = Win32.CoInitializeEx(IntPtr.Zero, CoInitMultiThreaded);
                    if (initHr == RpcEChangedMode)
                    {
                        initHr = Win32.CoInitializeEx(IntPtr.Zero, CoInitApartmentThreaded);
                    }
                    if (initHr == 0 || initHr == 1)
                    {
                        comInitializedHere = true;
                    }
                    if (initHr != RpcEChangedMode)
                    {
                        hr = Win32.CoCreateInstance(ref clsidUia, IntPtr.Zero, 1, ref iidUia, out pUia);
                    }
                }
                if (hr != 0 || pUia == IntPtr.Zero) return buttons;

                IntPtr uiaVtbl = Marshal.ReadIntPtr(pUia);
                pTrueCond = CreateButtonOrTrueCondition(pUia, uiaVtbl);
                if (pTrueCond == IntPtr.Zero) return buttons;

                var elementFromHandle = (UiaElementFromHandleDelegate)Marshal.GetDelegateForFunctionPointer(
                    Marshal.ReadIntPtr(uiaVtbl, 6 * IntPtr.Size),
                    typeof(UiaElementFromHandleDelegate));

                IntPtr shellTray = TrayNativeMethods.FindWindowW("Shell_TrayWnd", null);
                if (shellTray != IntPtr.Zero)
                {
                    CollectButtonsFromRoot(pUia, elementFromHandle, pTrueCond, shellTray, false, buttons);
                }

                IntPtr overflowTop = TrayNativeMethods.FindWindowW("TopLevelWindowForOverflowXamlIsland", null);
                if (overflowTop != IntPtr.Zero)
                {
                    IntPtr bridge = TrayNativeMethods.FindWindowExW(
                        overflowTop, IntPtr.Zero, "Windows.UI.Composition.DesktopWindowContentBridge", null);
                    IntPtr target = bridge != IntPtr.Zero ? bridge : overflowTop;
                    CollectButtonsFromRoot(pUia, elementFromHandle, pTrueCond, target, true, buttons);
                }
            }
            catch
            {
            }
            finally
            {
                ReleaseCom(pTrueCond);
                ReleaseCom(pUia);
                if (comInitializedHere)
                {
                    Win32.CoUninitialize();
                }
            }

            return buttons;
        }

        private static void CollectButtonsFromRoot(
            IntPtr pUia,
            UiaElementFromHandleDelegate elementFromHandle,
            IntPtr pTrueCond,
            IntPtr hwndRoot,
            bool inOverflow,
            List<UiaTrayButton> output)
        {
            IntPtr pRootEl = IntPtr.Zero;
            IntPtr pArray = IntPtr.Zero;

            try
            {
                if (elementFromHandle(pUia, hwndRoot, out pRootEl) != 0 || pRootEl == IntPtr.Zero)
                {
                    return;
                }

                IntPtr elVtbl = Marshal.ReadIntPtr(pRootEl);
                var findAll = (UiaFindAllDelegate)Marshal.GetDelegateForFunctionPointer(
                    Marshal.ReadIntPtr(elVtbl, 6 * IntPtr.Size),
                    typeof(UiaFindAllDelegate));

                if (findAll(pRootEl, TreeScopeDescendants, pTrueCond, out pArray) != 0 || pArray == IntPtr.Zero)
                {
                    return;
                }

                IntPtr arrVtbl = Marshal.ReadIntPtr(pArray);
                var getLength = (UiaArrayLengthDelegate)Marshal.GetDelegateForFunctionPointer(
                    Marshal.ReadIntPtr(arrVtbl, 3 * IntPtr.Size),
                    typeof(UiaArrayLengthDelegate));
                var getElement = (UiaArrayGetElementDelegate)Marshal.GetDelegateForFunctionPointer(
                    Marshal.ReadIntPtr(arrVtbl, 4 * IntPtr.Size),
                    typeof(UiaArrayGetElementDelegate));

                int len;
                if (getLength(pArray, out len) != 0 || len <= 0)
                {
                    return;
                }

                int cap = Math.Min(len, 512);
                for (int i = 0; i < cap; i++)
                {
                    IntPtr pItem = IntPtr.Zero;
                    try
                    {
                        if (getElement(pArray, i, out pItem) != 0 || pItem == IntPtr.Zero) continue;

                        IntPtr itemVtbl = Marshal.ReadIntPtr(pItem);
                        var getCtrlType = (UiaGetIntDelegate)Marshal.GetDelegateForFunctionPointer(
                            Marshal.ReadIntPtr(itemVtbl, 21 * IntPtr.Size),
                            typeof(UiaGetIntDelegate));
                        int ctrlType;
                        if (getCtrlType(pItem, out ctrlType) != 0 || ctrlType != UiaButtonControlTypeId) continue;

                        string autoId = ReadBstrProperty(pItem, itemVtbl, 29);
                        if (!inOverflow)
                        {
                            if (!autoId.StartsWith("NotifyItemIcon", StringComparison.OrdinalIgnoreCase)) continue;
                        }
                        else
                        {
                            if (!string.IsNullOrEmpty(autoId) &&
                                !autoId.StartsWith("NotifyItemIcon", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                        }

                        string name = ReadBstrProperty(pItem, itemVtbl, 23);
                        if (string.IsNullOrWhiteSpace(name)) continue;

                        output.Add(new UiaTrayButton(name.Trim(), autoId, inOverflow));
                    }
                    finally
                    {
                        ReleaseCom(pItem);
                    }
                }
            }
            finally
            {
                ReleaseCom(pArray);
                ReleaseCom(pRootEl);
            }
        }

        private static string ReadBstrProperty(IntPtr pElement, IntPtr vtbl, int slot)
        {
            IntPtr bstr = IntPtr.Zero;
            try
            {
                var getter = (UiaGetBstrDelegate)Marshal.GetDelegateForFunctionPointer(
                    Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size),
                    typeof(UiaGetBstrDelegate));
                if (getter(pElement, out bstr) == 0 && bstr != IntPtr.Zero)
                {
                    return Marshal.PtrToStringBSTR(bstr) ?? string.Empty;
                }
            }
            catch
            {
            }
            finally
            {
                if (bstr != IntPtr.Zero)
                {
                    Marshal.FreeBSTR(bstr);
                }
            }
            return string.Empty;
        }

        private static IntPtr CreateButtonOrTrueCondition(IntPtr pUia, IntPtr uiaVtbl)
        {
            try
            {
                IntPtr slotPtr = Marshal.ReadIntPtr(uiaVtbl, 23 * IntPtr.Size);
                IntPtr pBtnCond;
                if (IntPtr.Size == 8)
                {
                    var create64 = (UiaCreatePropertyCondition64Delegate)Marshal.GetDelegateForFunctionPointer(
                        slotPtr, typeof(UiaCreatePropertyCondition64Delegate));
                    var val64 = new VariantI4_64 { vt = 3, lVal = UiaButtonControlTypeId };
                    if (create64(pUia, UiaControlTypePropertyId, val64, out pBtnCond) == 0 && pBtnCond != IntPtr.Zero)
                    {
                        return pBtnCond;
                    }
                }
                else
                {
                    var create32 = (UiaCreatePropertyCondition32Delegate)Marshal.GetDelegateForFunctionPointer(
                        slotPtr, typeof(UiaCreatePropertyCondition32Delegate));
                    var val32 = new VariantI4_32 { vt = 3, lVal = UiaButtonControlTypeId };
                    if (create32(pUia, UiaControlTypePropertyId, val32, out pBtnCond) == 0 && pBtnCond != IntPtr.Zero)
                    {
                        return pBtnCond;
                    }
                }
            }
            catch
            {
            }

            var createTrueCond = (UiaCreateTrueConditionDelegate)Marshal.GetDelegateForFunctionPointer(
                Marshal.ReadIntPtr(uiaVtbl, 21 * IntPtr.Size),
                typeof(UiaCreateTrueConditionDelegate));
            IntPtr pTrue;
            return createTrueCond(pUia, out pTrue) == 0 ? pTrue : IntPtr.Zero;
        }

        private static void ReleaseCom(IntPtr pUnk)
        {
            if (pUnk == IntPtr.Zero) return;
            try
            {
                IntPtr vtbl = Marshal.ReadIntPtr(pUnk);
                var release = (ComReleaseDelegate)Marshal.GetDelegateForFunctionPointer(
                    Marshal.ReadIntPtr(vtbl, 2 * IntPtr.Size),
                    typeof(ComReleaseDelegate));
                release(pUnk);
            }
            catch
            {
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate uint ComReleaseDelegate(IntPtr pThis);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int UiaElementFromHandleDelegate(IntPtr pThis, IntPtr hwnd, out IntPtr element);

        [StructLayout(LayoutKind.Explicit, Size = 16)]
        private struct VariantI4_32
        {
            [FieldOffset(0)] public ushort vt;
            [FieldOffset(8)] public int lVal;
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct VariantI4_64
        {
            [FieldOffset(0)] public ushort vt;
            [FieldOffset(8)] public int lVal;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int UiaCreateTrueConditionDelegate(IntPtr pThis, out IntPtr newCondition);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int UiaCreatePropertyCondition32Delegate(IntPtr pThis, int propertyId, VariantI4_32 value, out IntPtr newCondition);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int UiaCreatePropertyCondition64Delegate(IntPtr pThis, int propertyId, VariantI4_64 value, out IntPtr newCondition);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int UiaFindAllDelegate(IntPtr pThis, int scope, IntPtr condition, out IntPtr found);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int UiaArrayLengthDelegate(IntPtr pThis, out int length);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int UiaArrayGetElementDelegate(IntPtr pThis, int index, out IntPtr element);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int UiaGetIntDelegate(IntPtr pThis, out int value);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int UiaGetBstrDelegate(IntPtr pThis, out IntPtr bstr);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int UiaGetRectDelegate(IntPtr pThis, out TrayNativeMethods.RECT rect);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int UiaGetClickablePointDelegate(IntPtr pThis, out TrayNativeMethods.POINT pt, out int gotClickable);

        private static class Win32
        {
            [DllImport("ole32.dll")]
            public static extern int CoInitializeEx(IntPtr pvReserved, int dwCoInit);

            [DllImport("ole32.dll")]
            public static extern void CoUninitialize();

            [DllImport("ole32.dll")]
            public static extern int CoCreateInstance(
                ref Guid rclsid,
                IntPtr pUnkOuter,
                uint dwClsContext,
                ref Guid riid,
                out IntPtr ppv);

            [DllImport("shell32.dll")]
            public static extern int SHGetKnownFolderPath(
                ref Guid rfid,
                uint dwFlags,
                IntPtr hToken,
                out IntPtr ppszPath);
        }
    }
}
