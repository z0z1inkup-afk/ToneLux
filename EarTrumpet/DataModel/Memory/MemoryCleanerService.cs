using Newtonsoft.Json;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EarTrumpet.DataModel.Memory
{
    public sealed class MemoryCleanerService : IDisposable
    {
        public const string ElevatedCleanCliArg = "--memory-clean";
        public const string TaskCleanCliArg = "--memory-clean-task";
        public const string InstallTaskCliArg = "--memory-task-install";
        public const string UninstallTaskCliArg = "--memory-task-uninstall";
        public const string SilentTaskName = "ToneLux_MemoryCleaner";
        public const int AutoCleanCooldownSeconds = 30;

        private sealed class TaskCleanRequest
        {
            public string RequestId { get; set; }
            public int Mask { get; set; }
        }

        private sealed class TaskCleanResponse
        {
            public string RequestId { get; set; }
            public MemoryCleanResult Result { get; set; }
        }

        private sealed class TaskManageResponse
        {
            public bool Success { get; set; }
            public string Message { get; set; }
        }

        private readonly AppSettings _settings;
        private readonly SemaphoreSlim _cleanLock = new SemaphoreSlim(1, 1);
        private readonly long _startedUnixTime = GetCurrentUnixTime();
        private Timer _autoTimer;
        private bool _silentTaskInstalledCached;
        private long _lastTaskCheckUnixTime;
        private int _isCheckingTimer;
        private bool _disposed;

        public event Action<MemoryCleanResult, MemoryCleanSource> CleanCompleted;

        public bool IsAdmin => MemoryNative.IsRunningAsAdministrator();
        public bool CanRunSilently => IsAdmin || _silentTaskInstalledCached;

        private static string TaskExchangeDirectory
        {
            get
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return Path.Combine(localAppData, "ToneLux", "MemoryCleaner");
            }
        }

        private static string TaskRequestPath => Path.Combine(TaskExchangeDirectory, "task_req.json");
        private static string TaskResponsePath => Path.Combine(TaskExchangeDirectory, "task_res.json");

        public MemoryCleanerService(AppSettings settings)
        {
            _settings = settings;
            RefreshSilentTaskStatus();
        }

        public static bool TryHandleElevatedCli(string[] args, out int exitCode)
        {
            exitCode = 0;
            if (args == null || args.Length == 0)
            {
                return false;
            }

            string cmd = args[0];
            if (string.Equals(cmd, ElevatedCleanCliArg, StringComparison.OrdinalIgnoreCase) && args.Length >= 3)
            {
                int maskInt;
                int.TryParse(args[1], out maskInt);
                string resPath = args[2];
                var areas = ((MemoryCleanAreas)maskInt) & MemoryCleanAreaMasks.All;
                var result = MemoryNative.ExecuteCleanLocal(areas);
                result.UsedUacPrompt = true;
                WriteJsonSafe(resPath, result);
                exitCode = result.Success ? 0 : 1;
                return true;
            }

            if (string.Equals(cmd, TaskCleanCliArg, StringComparison.OrdinalIgnoreCase))
            {
                exitCode = HandleTaskCleanCli();
                return true;
            }

            if (string.Equals(cmd, InstallTaskCliArg, StringComparison.OrdinalIgnoreCase) && args.Length >= 2)
            {
                var installRes = InstallSilentTaskLocal();
                WriteJsonSafe(args[1], new TaskManageResponse { Success = installRes.Item1, Message = installRes.Item2 });
                exitCode = installRes.Item1 ? 0 : 1;
                return true;
            }

            if (string.Equals(cmd, UninstallTaskCliArg, StringComparison.OrdinalIgnoreCase) && args.Length >= 2)
            {
                var uninstallRes = UninstallSilentTaskLocal();
                WriteJsonSafe(args[1], new TaskManageResponse { Success = uninstallRes.Item1, Message = uninstallRes.Item2 });
                exitCode = uninstallRes.Item1 ? 0 : 1;
                return true;
            }

            return false;
        }

        private static int HandleTaskCleanCli()
        {
            try
            {
                string reqPath = TaskRequestPath;
                if (!File.Exists(reqPath))
                {
                    return 2;
                }

                string json = File.ReadAllText(reqPath);
                var req = JsonConvert.DeserializeObject<TaskCleanRequest>(json);
                if (req == null || string.IsNullOrWhiteSpace(req.RequestId))
                {
                    return 3;
                }

                var areas = ((MemoryCleanAreas)req.Mask) & MemoryCleanAreaMasks.All;
                var result = MemoryNative.ExecuteCleanLocal(areas);
                result.UsedSilentTask = true;

                Directory.CreateDirectory(TaskExchangeDirectory);
                string resJson = JsonConvert.SerializeObject(new TaskCleanResponse
                {
                    RequestId = req.RequestId,
                    Result = result
                });

                string tmpPath = TaskResponsePath + ".tmp";
                File.WriteAllText(tmpPath, resJson, Encoding.UTF8);
                if (File.Exists(TaskResponsePath))
                {
                    File.Delete(TaskResponsePath);
                }
                File.Move(tmpPath, TaskResponsePath);
                return result.Success ? 0 : 1;
            }
            catch (Exception ex)
            {
                Trace.WriteLine("MemoryCleanerService HandleTaskCleanCli error: " + ex);
                return 4;
            }
        }

        private static Tuple<bool, string> InstallSilentTaskLocal()
        {
            if (!MemoryNative.IsRunningAsAdministrator())
            {
                return Tuple.Create(false, "需要管理员权限才能创建免 UAC 静默清理任务。");
            }

            string xmlPath = Path.Combine(Path.GetTempPath(), "ToneLux_MemTask_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".xml");
            try
            {
                string exePath = Process.GetCurrentProcess().MainModule.FileName;
                string userId = GetCurrentUserSidOrName();
                string xml = BuildTaskXml(exePath, userId);
                File.WriteAllText(xmlPath, xml, Encoding.Unicode);

                string stdOut;
                string stdErr;
                int code = RunProcessHidden(
                    "schtasks.exe",
                    string.Format("/Create /TN \"{0}\" /XML \"{1}\" /F", SilentTaskName, xmlPath),
                    out stdOut,
                    out stdErr);

                if (code == 0)
                {
                    return Tuple.Create(true, "已启用免 UAC 静默清理（计划任务已创建）。");
                }

                string err = !string.IsNullOrWhiteSpace(stdErr) ? stdErr.Trim() : stdOut.Trim();
                return Tuple.Create(false, "创建静默清理任务失败: " + (string.IsNullOrEmpty(err) ? ("退出码 " + code) : err));
            }
            catch (Exception ex)
            {
                return Tuple.Create(false, "创建静默清理任务失败: " + ex.Message);
            }
            finally
            {
                try
                {
                    if (File.Exists(xmlPath))
                    {
                        File.Delete(xmlPath);
                    }
                }
                catch
                {
                }
            }
        }

        private static Tuple<bool, string> UninstallSilentTaskLocal()
        {
            if (!MemoryNative.IsRunningAsAdministrator())
            {
                return Tuple.Create(false, "需要管理员权限才能卸载免 UAC 静默清理任务。");
            }

            try
            {
                string stdOut;
                string stdErr;
                int code = RunProcessHidden(
                    "schtasks.exe",
                    string.Format("/Delete /TN \"{0}\" /F", SilentTaskName),
                    out stdOut,
                    out stdErr);

                if (code == 0 || !QueryTaskExistsCore())
                {
                    return Tuple.Create(true, "已关闭免 UAC 静默清理并移除计划任务。");
                }

                string err = !string.IsNullOrWhiteSpace(stdErr) ? stdErr.Trim() : stdOut.Trim();
                return Tuple.Create(false, "移除静默清理任务失败: " + (string.IsNullOrEmpty(err) ? ("退出码 " + code) : err));
            }
            catch (Exception ex)
            {
                return Tuple.Create(false, "移除静默清理任务失败: " + ex.Message);
            }
        }

        private static string BuildTaskXml(string exePath, string userId)
        {
            string escapedExe = SecurityElement.Escape(exePath);
            string escapedUser = SecurityElement.Escape(userId);
            return
                "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                "  <RegistrationInfo>\r\n" +
                "    <Description>ToneLux 内存清理免 UAC 静默执行任务</Description>\r\n" +
                "  </RegistrationInfo>\r\n" +
                "  <Triggers />\r\n" +
                "  <Principals>\r\n" +
                "    <Principal id=\"Author\">\r\n" +
                "      <UserId>" + escapedUser + "</UserId>\r\n" +
                "      <LogonType>InteractiveToken</LogonType>\r\n" +
                "      <RunLevel>HighestAvailable</RunLevel>\r\n" +
                "    </Principal>\r\n" +
                "  </Principals>\r\n" +
                "  <Settings>\r\n" +
                "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
                "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
                "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
                "    <AllowHardTerminate>true</AllowHardTerminate>\r\n" +
                "    <StartWhenAvailable>false</StartWhenAvailable>\r\n" +
                "    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
                "    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
                "    <Enabled>true</Enabled>\r\n" +
                "    <Hidden>true</Hidden>\r\n" +
                "    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n" +
                "    <WakeToRun>false</WakeToRun>\r\n" +
                "    <ExecutionTimeLimit>PT2M</ExecutionTimeLimit>\r\n" +
                "    <Priority>7</Priority>\r\n" +
                "  </Settings>\r\n" +
                "  <Actions Context=\"Author\">\r\n" +
                "    <Exec>\r\n" +
                "      <Command>" + escapedExe + "</Command>\r\n" +
                "      <Arguments>" + TaskCleanCliArg + "</Arguments>\r\n" +
                "    </Exec>\r\n" +
                "  </Actions>\r\n" +
                "</Task>\r\n";
        }

        private static string GetCurrentUserSidOrName()
        {
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    if (identity.User != null)
                    {
                        return identity.User.Value;
                    }
                    return identity.Name;
                }
            }
            catch
            {
                return Environment.UserDomainName + "\\" + Environment.UserName;
            }
        }

        public bool IsSilentTaskInstalled(bool forceRefresh = false)
        {
            long now = GetCurrentUnixTime();
            if (forceRefresh || now - _lastTaskCheckUnixTime >= 15)
            {
                RefreshSilentTaskStatus();
            }
            return _silentTaskInstalledCached;
        }

        private void RefreshSilentTaskStatus()
        {
            _lastTaskCheckUnixTime = GetCurrentUnixTime();
            _silentTaskInstalledCached = QueryTaskExistsCore();
        }

        private static bool QueryTaskExistsCore()
        {
            try
            {
                string stdOut;
                string stdErr;
                int code = RunProcessHidden(
                    "schtasks.exe",
                    string.Format("/Query /TN \"{0}\"", SilentTaskName),
                    out stdOut,
                    out stdErr);
                return code == 0;
            }
            catch
            {
                return false;
            }
        }

        public Task<Tuple<bool, string>> SetSilentTaskEnabledAsync(bool enable)
        {
            return Task.Run(() =>
            {
                Tuple<bool, string> result;
                if (IsAdmin)
                {
                    result = enable ? InstallSilentTaskLocal() : UninstallSilentTaskLocal();
                }
                else
                {
                    result = RunElevatedTaskManage(enable);
                }

                RefreshSilentTaskStatus();
                return result;
            });
        }

        private static Tuple<bool, string> RunElevatedTaskManage(bool enable)
        {
            string resPath = Path.Combine(Path.GetTempPath(), "ToneLux_MemTaskRes_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".json");
            try
            {
                string exePath = Process.GetCurrentProcess().MainModule.FileName;
                string arg = enable ? InstallTaskCliArg : UninstallTaskCliArg;
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = string.Format("{0} \"{1}\"", arg, resPath),
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using (var proc = Process.Start(psi))
                {
                    if (proc == null)
                    {
                        return Tuple.Create(false, "无法启动提权进程。");
                    }
                    proc.WaitForExit();
                }

                if (File.Exists(resPath))
                {
                    string json = File.ReadAllText(resPath);
                    var resp = JsonConvert.DeserializeObject<TaskManageResponse>(json);
                    if (resp != null)
                    {
                        return Tuple.Create(resp.Success, resp.Message);
                    }
                }

                return Tuple.Create(false, "提权操作未返回有效结果。");
            }
            catch (Win32Exception wex) when (wex.NativeErrorCode == 1223)
            {
                return Tuple.Create(false, "已取消管理员授权。");
            }
            catch (Exception ex)
            {
                return Tuple.Create(false, "操作失败: " + ex.Message);
            }
            finally
            {
                try
                {
                    if (File.Exists(resPath))
                    {
                        File.Delete(resPath);
                    }
                }
                catch
                {
                }
            }
        }

        public void Start()
        {
            if (_disposed || _autoTimer != null)
            {
                return;
            }
            _autoTimer = new Timer(OnAutoTimerTick, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        }

        public void Stop()
        {
            var timer = _autoTimer;
            _autoTimer = null;
            if (timer != null)
            {
                timer.Dispose();
            }
        }

        private void OnAutoTimerTick(object state)
        {
            if (_disposed || Interlocked.CompareExchange(ref _isCheckingTimer, 1, 0) != 0)
            {
                return;
            }

            try
            {
                var cfg = _settings.MemoryCleaner;
                if (!cfg.AutoCleanOnThreshold && !cfg.AutoCleanOnInterval)
                {
                    return;
                }

                if (!CanRunSilently)
                {
                    return;
                }

                long now = GetCurrentUnixTime();
                long lastRef = cfg.LastCleanUnixTime > 0 ? cfg.LastCleanUnixTime : _startedUnixTime;
                long elapsedSinceLast = now >= lastRef ? now - lastRef : 0;

                if (cfg.AutoCleanOnThreshold && elapsedSinceLast >= AutoCleanCooldownSeconds)
                {
                    var snapshot = MemoryNative.GetMemorySnapshot();
                    if (snapshot.Physical.Percent >= cfg.ThresholdPercent)
                    {
                        var _ = CleanAsync(MemoryCleanSource.AutoThreshold, allowUacPrompt: false);
                        return;
                    }
                }

                if (cfg.AutoCleanOnInterval && elapsedSinceLast >= cfg.IntervalMinutes * 60L)
                {
                    var _ = CleanAsync(MemoryCleanSource.AutoInterval, allowUacPrompt: false);
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine("MemoryCleanerService OnAutoTimerTick error: " + ex);
            }
            finally
            {
                Interlocked.Exchange(ref _isCheckingTimer, 0);
            }
        }

        public async Task<MemoryCleanResult> CleanAsync(
            MemoryCleanSource source,
            MemoryCleanAreas? overrideMask = null,
            bool allowUacPrompt = true)
        {
            if (_disposed)
            {
                return new MemoryCleanResult { Success = false, ErrorMessage = "服务已停止。" };
            }

            if (!await _cleanLock.WaitAsync(0).ConfigureAwait(false))
            {
                return new MemoryCleanResult { Success = false, ErrorMessage = "正在执行内存清理，请稍候。" };
            }

            try
            {
                var cfg = _settings.MemoryCleaner;
                MemoryCleanAreas areas = overrideMask.HasValue
                    ? overrideMask.Value
                    : (MemoryCleanAreas)cfg.CleanMask;
                areas &= MemoryCleanAreaMasks.All;

                bool isAuto = source == MemoryCleanSource.AutoThreshold || source == MemoryCleanSource.AutoInterval;
                if (isAuto && !cfg.AllowFreezeAreasInAutoClean)
                {
                    areas &= ~MemoryCleanAreaMasks.FreezeRisk;
                }

                if (areas == MemoryCleanAreas.None)
                {
                    return new MemoryCleanResult
                    {
                        Success = false,
                        ErrorMessage = isAuto
                            ? "当前仅勾选了进阶区域，后台自动清理已跳过（可在设置中调整）。"
                            : "请至少选择一个要清理的内存区域。"
                    };
                }

                MemoryCleanResult result;
                if (IsAdmin)
                {
                    result = await Task.Run(() => MemoryNative.ExecuteCleanLocal(areas)).ConfigureAwait(false);
                }
                else if (IsSilentTaskInstalled())
                {
                    result = await RunViaSilentTaskAsync(areas).ConfigureAwait(false);
                    if (!result.Success && allowUacPrompt && !IsSilentTaskInstalled(forceRefresh: true))
                    {
                        result = await RunElevatedCleanAsync(areas).ConfigureAwait(false);
                    }
                }
                else if (allowUacPrompt)
                {
                    result = await RunElevatedCleanAsync(areas).ConfigureAwait(false);
                }
                else
                {
                    result = new MemoryCleanResult
                    {
                        Success = false,
                        ErrorMessage = "后台自动清理需要管理员权限或启用免 UAC 静默清理。"
                    };
                }

                if (result != null && result.Success)
                {
                    var updated = _settings.MemoryCleaner.Clone();
                    updated.LastCleanUnixTime = GetCurrentUnixTime();
                    updated.LastFreedBytes = result.FreedBytes;
                    updated.TotalFreedBytes += result.FreedBytes;
                    updated.TotalCleanCount += 1;
                    _settings.MemoryCleaner = updated;
                }

                var handler = CleanCompleted;
                if (handler != null && result != null)
                {
                    handler.Invoke(result, source);
                }

                return result ?? new MemoryCleanResult { Success = false, ErrorMessage = "未收到清理结果。" };
            }
            finally
            {
                _cleanLock.Release();
            }
        }

        private async Task<MemoryCleanResult> RunViaSilentTaskAsync(MemoryCleanAreas areas)
        {
            string reqId = Guid.NewGuid().ToString("N");
            try
            {
                Directory.CreateDirectory(TaskExchangeDirectory);
                string reqJson = JsonConvert.SerializeObject(new TaskCleanRequest
                {
                    RequestId = reqId,
                    Mask = (int)areas
                });
                File.WriteAllText(TaskRequestPath, reqJson, Encoding.UTF8);

                string stdOut;
                string stdErr;
                int code = RunProcessHidden(
                    "schtasks.exe",
                    string.Format("/Run /TN \"{0}\"", SilentTaskName),
                    out stdOut,
                    out stdErr);

                if (code != 0)
                {
                    RefreshSilentTaskStatus();
                    return new MemoryCleanResult
                    {
                        Success = false,
                        ErrorMessage = "无法触发免 UAC 静默清理任务。"
                    };
                }

                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 12000)
                {
                    await Task.Delay(80).ConfigureAwait(false);
                    if (File.Exists(TaskResponsePath))
                    {
                        try
                        {
                            string resJson = File.ReadAllText(TaskResponsePath);
                            var resp = JsonConvert.DeserializeObject<TaskCleanResponse>(resJson);
                            if (resp != null && string.Equals(resp.RequestId, reqId, StringComparison.Ordinal) && resp.Result != null)
                            {
                                return resp.Result;
                            }
                        }
                        catch
                        {
                        }
                    }
                }

                return new MemoryCleanResult
                {
                    Success = false,
                    ErrorMessage = "等待静默清理任务完成超时。"
                };
            }
            catch (Exception ex)
            {
                return new MemoryCleanResult
                {
                    Success = false,
                    ErrorMessage = "静默清理失败: " + ex.Message
                };
            }
        }

        private static Task<MemoryCleanResult> RunElevatedCleanAsync(MemoryCleanAreas areas)
        {
            return Task.Run(() =>
            {
                string resPath = Path.Combine(Path.GetTempPath(), "ToneLux_MemClean_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".json");
                try
                {
                    string exePath = Process.GetCurrentProcess().MainModule.FileName;
                    var psi = new ProcessStartInfo
                    {
                        FileName = exePath,
                        Arguments = string.Format("{0} {1} \"{2}\"", ElevatedCleanCliArg, (int)areas, resPath),
                        UseShellExecute = true,
                        Verb = "runas",
                        WindowStyle = ProcessWindowStyle.Hidden
                    };

                    using (var proc = Process.Start(psi))
                    {
                        if (proc == null)
                        {
                            return new MemoryCleanResult { Success = false, ErrorMessage = "无法启动提权清理进程。" };
                        }
                        proc.WaitForExit();
                    }

                    if (File.Exists(resPath))
                    {
                        string json = File.ReadAllText(resPath);
                        var res = JsonConvert.DeserializeObject<MemoryCleanResult>(json);
                        if (res != null)
                        {
                            return res;
                        }
                    }

                    return new MemoryCleanResult { Success = false, ErrorMessage = "提权清理未返回有效结果。" };
                }
                catch (Win32Exception wex) when (wex.NativeErrorCode == 1223)
                {
                    return new MemoryCleanResult
                    {
                        Success = false,
                        CancelledByUser = true,
                        ErrorMessage = "已取消管理员授权。"
                    };
                }
                catch (Exception ex)
                {
                    return new MemoryCleanResult { Success = false, ErrorMessage = ex.Message };
                }
                finally
                {
                    try
                    {
                        if (File.Exists(resPath))
                        {
                            File.Delete(resPath);
                        }
                    }
                    catch
                    {
                    }
                }
            });
        }

        private static int RunProcessHidden(string fileName, string arguments, out string stdOut, out string stdErr)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using (var proc = Process.Start(psi))
            {
                if (proc == null)
                {
                    stdOut = string.Empty;
                    stdErr = "无法启动进程 " + fileName;
                    return -1;
                }

                stdOut = proc.StandardOutput.ReadToEnd();
                stdErr = proc.StandardError.ReadToEnd();
                proc.WaitForExit(10000);
                return proc.HasExited ? proc.ExitCode : -2;
            }
        }

        private static void WriteJsonSafe(string path, object payload)
        {
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                File.WriteAllText(path, JsonConvert.SerializeObject(payload), Encoding.UTF8);
            }
            catch
            {
            }
        }

        private static long GetCurrentUnixTime()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            Stop();
            _cleanLock.Dispose();
        }
    }
}
