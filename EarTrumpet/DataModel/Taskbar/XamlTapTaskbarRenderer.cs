using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EarTrumpet.DataModel.Taskbar
{
    public sealed class XamlTapTaskbarRenderer : ITaskbarRenderer
    {
        private static int s_pipeSequence;

        private readonly string _pipeName;
        private Process _hostProcess;
        private NamedPipeClientStream _pipe;
        private StreamReader _reader;
        private StreamWriter _writer;
        private bool _restoredAll;
        private volatile bool _broken;
        private bool _disposed;

        public TaskbarEngineKind EngineKind => TaskbarEngineKind.XamlTap;
        public string StatusText => "运行中 · Windows 11 XAML 引擎";

        public bool IsConnected
        {
            get
            {
                if (_disposed || _broken || _pipe == null || _hostProcess == null)
                {
                    return false;
                }

                try
                {
                    return _pipe.IsConnected && !_hostProcess.HasExited;
                }
                catch
                {
                    return false;
                }
            }
        }

        public XamlTapTaskbarRenderer()
        {
            int seq = Interlocked.Increment(ref s_pipeSequence);
            _pipeName = $"ToneLux.TaskbarTap.{Process.GetCurrentProcess().Id}.{seq}";
        }

        public static bool IsHostAvailable()
        {
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TaskbarTap");
            string hostExe = Path.Combine(dir, "ToneLux.TaskbarHost.x64.exe");
            string tapDll = Path.Combine(dir, "ToneLux.TaskbarTap.x64.dll");
            return File.Exists(hostExe) && File.Exists(tapDll);
        }

        public bool Initialize()
        {
            if (_disposed || !IsHostAvailable())
            {
                return false;
            }

            try
            {
                string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TaskbarTap");
                string hostExe = Path.Combine(dir, "ToneLux.TaskbarHost.x64.exe");
                int pid = Process.GetCurrentProcess().Id;

                var startInfo = new ProcessStartInfo
                {
                    FileName = hostExe,
                    Arguments = $"--parent-pid {pid} --pipe {_pipeName}",
                    WorkingDirectory = dir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                _hostProcess = Process.Start(startInfo);
                if (_hostProcess == null)
                {
                    return false;
                }

                _pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                _pipe.Connect(3000);
                var utf8NoBom = new UTF8Encoding(false);
                _reader = new StreamReader(_pipe, utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
                _writer = new StreamWriter(_pipe, utf8NoBom, bufferSize: 1024, leaveOpen: true) { AutoFlush = true };

                SendJson(new { cmd = "ping" });

                var readTask = _reader.ReadLineAsync();
                if (!readTask.Wait(5000))
                {
                    Trace.WriteLine("XamlTapTaskbarRenderer Initialize failed: handshake timeout");
                    Dispose();
                    return false;
                }

                string reply = readTask.Result;
                if (string.IsNullOrWhiteSpace(reply) ||
                    reply.IndexOf("\"ok\":true", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    Trace.WriteLine($"XamlTapTaskbarRenderer Initialize rejected: {reply}");
                    Dispose();
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"XamlTapTaskbarRenderer Initialize failed: {ex.Message}");
                Dispose();
                return false;
            }
        }

        public void Apply(IntPtr taskbarHwnd, TaskbarRuleConfig rule, int blurRadius, bool isPrimaryTaskbar)
        {
            if (_disposed || _writer == null || taskbarHwnd == IntPtr.Zero || rule == null)
            {
                return;
            }

            _restoredAll = false;
            SendJson(new
            {
                cmd = "apply",
                hwnd = taskbarHwnd.ToInt64(),
                mode = (int)rule.Mode,
                argb = rule.AccentColorHex ?? "#00000000",
                border = rule.ShowTaskbarBorder,
                blurRadius = blurRadius
            });
        }

        public void Restore(IntPtr taskbarHwnd, bool isPrimaryTaskbar)
        {
            if (_disposed || _writer == null || taskbarHwnd == IntPtr.Zero)
            {
                return;
            }

            SendJson(new
            {
                cmd = "restore",
                hwnd = taskbarHwnd.ToInt64()
            });
        }

        public void RestoreAll(IEnumerable<TaskbarWindowInfo> taskbars)
        {
            if (_disposed || _writer == null)
            {
                return;
            }

            _restoredAll = true;
            SendJson(new { cmd = "restore_all" });
        }

        private void SendJson(object payload)
        {
            try
            {
                if (_writer != null && _pipe != null && _pipe.IsConnected && (_hostProcess == null || !_hostProcess.HasExited))
                {
                    _writer.WriteLine(JsonConvert.SerializeObject(payload));
                }
                else
                {
                    _broken = true;
                }
            }
            catch (Exception ex)
            {
                _broken = true;
                Trace.WriteLine($"XamlTapTaskbarRenderer SendJson failed: {ex.Message}");
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _broken = true;

            try
            {
                if (!_restoredAll && _writer != null && _pipe != null && _pipe.IsConnected)
                {
                    _restoredAll = true;
                    _writer.WriteLine("{\"cmd\":\"restore_all\"}");
                }
            }
            catch
            {
                // Ignore pipe errors during shutdown.
            }

            try { _writer?.Dispose(); } catch { }
            try { _reader?.Dispose(); } catch { }
            try { _pipe?.Dispose(); } catch { }

            var hostProcess = _hostProcess;
            _hostProcess = null;
            if (hostProcess != null)
            {
                // 放到后台线程回收子进程，避免阻塞 UI 线程。
                Task.Run(() =>
                {
                    try
                    {
                        if (!hostProcess.HasExited && !hostProcess.WaitForExit(300))
                        {
                            hostProcess.Kill();
                        }
                    }
                    catch
                    {
                        // Ignore process cleanup failures.
                    }
                    finally
                    {
                        hostProcess.Dispose();
                    }
                });
            }
        }
    }
}
