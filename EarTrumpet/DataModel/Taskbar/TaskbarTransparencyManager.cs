using EarTrumpet.Interop;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace EarTrumpet.DataModel.Taskbar
{
    public sealed class TaskbarTransparencyManager : IDisposable
    {
        private sealed class AppliedSnapshot
        {
            public TaskbarAppearanceMode Mode;
            public string AccentColorHex;
            public bool ShowTaskbarBorder;
            public bool ShowAeroPeekButton;
            public int BlurRadius;

            public bool Matches(TaskbarRuleConfig rule, int blurRadius)
            {
                return Mode == rule.Mode &&
                       string.Equals(AccentColorHex, rule.AccentColorHex, StringComparison.OrdinalIgnoreCase) &&
                       ShowTaskbarBorder == rule.ShowTaskbarBorder &&
                       ShowAeroPeekButton == rule.ShowAeroPeekButton &&
                       BlurRadius == blurRadius;
            }
        }

        private sealed class SwcaTarget
        {
            public IntPtr Hwnd;
            public TaskbarComposition.AccentState State;
            public int Flags;
            public uint Abgr;
        }

        private readonly AppSettings _settings;
        private readonly Dictionary<IntPtr, AppliedSnapshot> _lastApplied = new Dictionary<IntPtr, AppliedSnapshot>();
        private readonly ManualResetEventSlim _swcaWakeEvent = new ManualResetEventSlim(false);

        private volatile SwcaTarget[] _swcaTargets = new SwcaTarget[0];
        private Thread _swcaGuardThread;
        private volatile bool _swcaGuardRunning;
        private long _burstUntilTick;

        private TaskbarTransparencySettings _currentConfig;
        private List<TaskbarWindowInfo> _taskbars = new List<TaskbarWindowInfo>();
        private ITaskbarRenderer _renderer;
        private TaskbarStateMonitor _monitor;
        private bool _isActive;
        private int _opVersion;
        private bool _started;
        private bool _disposed;

        public event Action StatusChanged;

        public bool IsEnabled => _currentConfig?.IsEnabled ?? false;
        public TaskbarEngineKind EngineKind => (_isActive && _renderer != null) ? _renderer.EngineKind : TaskbarEngineKind.None;
        public string EngineStatusText { get; private set; } = "未启动";

        public TaskbarTransparencyManager(AppSettings settings)
        {
            _settings = settings;
            _currentConfig = _settings.TaskbarTransparency;
        }

        public void Start()
        {
            if (_disposed || _started) return;
            _started = true;

            _settings.TaskbarTransparencySettingsChanged += OnSettingsChanged;

            if (_currentConfig.IsEnabled)
            {
                EnableEngine();
            }
            else
            {
                EngineStatusText = "已关闭";
                StatusChanged?.Invoke();
            }
        }

        public void ForceRefresh()
        {
            if (_disposed) return;

            _currentConfig = _settings.TaskbarTransparency;
            if (!_currentConfig.IsEnabled)
            {
                PauseEngine(restoreTaskbars: true);
                return;
            }

            if (_renderer == null || _monitor == null || (_renderer is XamlTapTaskbarRenderer xaml && !xaml.IsConnected))
            {
                if (_renderer is XamlTapTaskbarRenderer brokenXaml && !brokenXaml.IsConnected)
                {
                    brokenXaml.Dispose();
                    _renderer = null;
                }
                EnableEngine();
                return;
            }

            _taskbars = TaskbarWindowEnumerator.EnumerateTaskbars();
            _lastApplied.Clear();
            EvaluateAndApply(forceApply: true);
        }

        public void RestoreDefaults()
        {
            if (_disposed) return;
            _settings.TaskbarTransparency = TaskbarTransparencySettings.CreateDefault();
        }

        private void OnSettingsChanged()
        {
            if (_disposed) return;

            _currentConfig = _settings.TaskbarTransparency;
            if (_currentConfig.IsEnabled)
            {
                if (!_isActive || _renderer == null || _monitor == null)
                {
                    EnableEngine();
                }
                else
                {
                    _lastApplied.Clear();
                    EvaluateAndApply(forceApply: true);
                }
            }
            else
            {
                PauseEngine(restoreTaskbars: true);
            }
        }

        private void EnableEngine()
        {
            int myVersion = ++_opVersion;
            StopSwcaGuard();

            _taskbars = TaskbarWindowEnumerator.EnumerateTaskbars();

            // 路径 A：XAML 引擎处于热待机且管道健康，直接复用实现秒级切换。
            if (_renderer is XamlTapTaskbarRenderer warmXaml && warmXaml.IsConnected)
            {
                ActivateWithRenderer(warmXaml);
                return;
            }

            // 路径 B：清理失效旧渲染器后启动新渲染器。
            if (_renderer != null)
            {
                _renderer.Dispose();
                _renderer = null;
            }

            IntPtr primaryHwnd = _taskbars.Count > 0 ? _taskbars[0].Hwnd : IntPtr.Zero;
            bool isModernXaml = TaskbarWindowEnumerator.HasModernXamlTaskbar(primaryHwnd);
            if (!isModernXaml)
            {
                var swca = new SwcaTaskbarRenderer(isFallback: false);
                swca.Initialize();
                ActivateWithRenderer(swca);
                return;
            }

            if (!XamlTapTaskbarRenderer.IsHostAvailable())
            {
                var fallback = new SwcaTaskbarRenderer(isFallback: true);
                fallback.Initialize();
                ActivateWithRenderer(fallback);
                return;
            }

            // 首次冷启动放在后台线程握手，避免阻塞 UI 开关动画。
            _isActive = false;
            EngineStatusText = "正在启动 XAML 引擎...";
            StatusChanged?.Invoke();

            Dispatcher uiDispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
            Task.Run(() =>
            {
                var candidate = new XamlTapTaskbarRenderer();
                bool ok = candidate.Initialize();
                uiDispatcher.BeginInvoke((Action)(() =>
                {
                    if (_disposed || myVersion != _opVersion || !_currentConfig.IsEnabled)
                    {
                        candidate.Dispose();
                        return;
                    }

                    if (ok)
                    {
                        ActivateWithRenderer(candidate);
                    }
                    else
                    {
                        candidate.Dispose();
                        var fallback = new SwcaTaskbarRenderer(isFallback: true);
                        fallback.Initialize();
                        ActivateWithRenderer(fallback);
                    }
                }));
            });
        }

        private void ActivateWithRenderer(ITaskbarRenderer renderer)
        {
            _renderer = renderer;
            _isActive = true;

            if (_monitor == null)
            {
                _monitor = new TaskbarStateMonitor();
                _monitor.ShellTransitionDetected += OnShellTransitionDetected;
                _monitor.StateInvalidated += () => EvaluateAndApply(forceApply: false);
                _monitor.TaskbarRecreated += OnTaskbarRecreated;
                _monitor.DisplayChanged += OnDisplayChanged;
                _monitor.Start();
            }

            EngineStatusText = _renderer.StatusText;
            _lastApplied.Clear();
            EvaluateAndApply(forceApply: true);

            if (IsSwcaEngine())
            {
                StartSwcaGuard();
                TriggerSwcaBurst(350);
            }

            StatusChanged?.Invoke();
        }

        private void PauseEngine(bool restoreTaskbars)
        {
            ++_opVersion;
            _isActive = false;
            StopSwcaGuard();

            if (_monitor != null)
            {
                _monitor.ShellTransitionDetected -= OnShellTransitionDetected;
                _monitor.Dispose();
                _monitor = null;
            }

            if (_renderer != null)
            {
                if (restoreTaskbars)
                {
                    _taskbars = TaskbarWindowEnumerator.EnumerateTaskbars();
                    _renderer.RestoreAll(_taskbars);
                }

                // XAML 引擎连接健康时保留热待机，避免关闭再开启时重复注入 explorer.exe。
                if (!(_renderer is XamlTapTaskbarRenderer xaml && xaml.IsConnected))
                {
                    _renderer.Dispose();
                    _renderer = null;
                }
            }

            _lastApplied.Clear();
            _swcaTargets = new SwcaTarget[0];
            EngineStatusText = "已关闭";
            StatusChanged?.Invoke();
        }

        private void ShutdownEngine(bool restoreTaskbars)
        {
            PauseEngine(restoreTaskbars);

            if (_renderer != null)
            {
                _renderer.Dispose();
                _renderer = null;
            }
        }

        private void OnTaskbarRecreated()
        {
            if (_disposed || !_currentConfig.IsEnabled) return;
            ShutdownEngine(restoreTaskbars: false);
            EnableEngine();
        }

        private void OnDisplayChanged()
        {
            if (_disposed || !_currentConfig.IsEnabled) return;
            _taskbars = TaskbarWindowEnumerator.EnumerateTaskbars();
            _lastApplied.Clear();
            EvaluateAndApply(forceApply: true);
        }

        private void EvaluateAndApply(bool forceApply)
        {
            if (_disposed || !_isActive || _renderer == null || _monitor == null || !_currentConfig.IsEnabled)
            {
                return;
            }

            if (_taskbars.Count == 0)
            {
                _taskbars = TaskbarWindowEnumerator.EnumerateTaskbars();
                if (_taskbars.Count == 0) return;
            }

            var evals = _monitor.Evaluate(_currentConfig, _taskbars);
            bool anySwcaChanged = false;
            foreach (var tb in _taskbars)
            {
                if (!evals.TryGetValue(tb.Hwnd, out var eval) || eval.Rule == null)
                {
                    continue;
                }

                if (!forceApply &&
                    _lastApplied.TryGetValue(tb.Hwnd, out var prev) &&
                    prev.Matches(eval.Rule, _currentConfig.BlurRadius))
                {
                    continue;
                }

                _renderer.Apply(tb.Hwnd, eval.Rule, _currentConfig.BlurRadius, tb.IsPrimary);
                if (_renderer is XamlTapTaskbarRenderer xamlAfter && !xamlAfter.IsConnected)
                {
                    // 运行途中管道意外断开时立即触发重建自愈。
                    EnableEngine();
                    return;
                }
                _lastApplied[tb.Hwnd] = new AppliedSnapshot
                {
                    Mode = eval.Rule.Mode,
                    AccentColorHex = eval.Rule.AccentColorHex,
                    ShowTaskbarBorder = eval.Rule.ShowTaskbarBorder,
                    ShowAeroPeekButton = eval.Rule.ShowAeroPeekButton,
                    BlurRadius = _currentConfig.BlurRadius
                };

                if (eval.Rule.Mode != TaskbarAppearanceMode.Normal)
                {
                    anySwcaChanged = true;
                }
            }

            if (IsSwcaEngine())
            {
                RebuildSwcaTargets();
                if (anySwcaChanged)
                {
                    TriggerSwcaBurst(300);
                }
            }
        }

        private bool IsSwcaEngine()
        {
            return _renderer != null &&
                   (_renderer.EngineKind == TaskbarEngineKind.Swca ||
                    _renderer.EngineKind == TaskbarEngineKind.SwcaFallback);
        }

        private void OnShellTransitionDetected()
        {
            if (_disposed || !_currentConfig.IsEnabled || !IsSwcaEngine())
            {
                return;
            }

            TriggerSwcaBurst(550);
        }

        private void RebuildSwcaTargets()
        {
            var list = new List<SwcaTarget>(_taskbars.Count);
            foreach (var tb in _taskbars)
            {
                if (_lastApplied.TryGetValue(tb.Hwnd, out var snap) && snap.Mode != TaskbarAppearanceMode.Normal)
                {
                    var rule = new TaskbarRuleConfig
                    {
                        Enabled = true,
                        Mode = snap.Mode,
                        AccentColorHex = snap.AccentColorHex,
                        ShowTaskbarBorder = snap.ShowTaskbarBorder,
                        ShowAeroPeekButton = snap.ShowAeroPeekButton
                    };
                    if (SwcaTaskbarRenderer.TryBuildPolicy(rule, out var state, out int flags, out uint abgr))
                    {
                        list.Add(new SwcaTarget
                        {
                            Hwnd = tb.Hwnd,
                            State = state,
                            Flags = flags,
                            Abgr = abgr
                        });
                    }
                }
            }
            _swcaTargets = list.ToArray();
        }

        private void StartSwcaGuard()
        {
            StopSwcaGuard();
            _swcaGuardRunning = true;
            _swcaWakeEvent.Reset();
            _swcaGuardThread = new Thread(SwcaGuardLoop)
            {
                IsBackground = true,
                Name = "ToneLux.SwcaGuard",
                Priority = ThreadPriority.AboveNormal
            };
            _swcaGuardThread.Start();
        }

        private void StopSwcaGuard()
        {
            _swcaGuardRunning = false;
            _swcaTargets = new SwcaTarget[0];
            _swcaWakeEvent.Set();

            var thread = _swcaGuardThread;
            _swcaGuardThread = null;
            if (thread != null && thread.IsAlive)
            {
                try
                {
                    thread.Join(500);
                }
                catch
                {
                }
            }
        }

        private void TriggerSwcaBurst(int durationMs)
        {
            var targets = _swcaTargets;
            if (targets.Length == 0)
            {
                return;
            }

            ApplySwcaTargets(targets);

            long targetTick = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * (durationMs / 1000.0));
            long current;
            do
            {
                current = Interlocked.Read(ref _burstUntilTick);
                if (targetTick <= current)
                {
                    break;
                }
            } while (Interlocked.CompareExchange(ref _burstUntilTick, targetTick, current) != current);

            _swcaWakeEvent.Set();
        }

        private void SwcaGuardLoop()
        {
            while (_swcaGuardRunning)
            {
                long now = Stopwatch.GetTimestamp();
                long burstUntil = Interlocked.Read(ref _burstUntilTick);

                if (now < burstUntil)
                {
                    ApplySwcaTargets(_swcaTargets);
                    int hr = TaskbarComposition.DwmFlush();
                    if (hr != 0)
                    {
                        Thread.Sleep(5);
                    }
                    continue;
                }

                _swcaWakeEvent.Reset();
                if (Stopwatch.GetTimestamp() < Interlocked.Read(ref _burstUntilTick))
                {
                    continue;
                }

                if (!_swcaWakeEvent.Wait(150) && _swcaGuardRunning)
                {
                    ApplySwcaTargets(_swcaTargets);
                }
            }
        }

        private static void ApplySwcaTargets(SwcaTarget[] targets)
        {
            if (targets == null || targets.Length == 0)
            {
                return;
            }

            for (int i = 0; i < targets.Length; i++)
            {
                var t = targets[i];
                if (t.Hwnd != IntPtr.Zero)
                {
                    TaskbarComposition.SetAccentPolicy(t.Hwnd, t.State, t.Flags, t.Abgr);
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if (_started)
            {
                _settings.TaskbarTransparencySettingsChanged -= OnSettingsChanged;
            }

            bool shouldRestore = _currentConfig?.RestoreOnExit ?? true;
            ShutdownEngine(restoreTaskbars: shouldRestore);
            _swcaWakeEvent.Dispose();
        }
    }
}
