using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MicroWinUI.Tray
{
    /// <summary>
    /// 单例启动管理器（基于当前用户命名的 Mutex + 本地 NamedPipe 参数转发）：
    /// - 兼容普通权限与管理员权限（UAC）混合运行；
    /// - 异常崩溃遗留的 AbandonedMutex 可安全接管；
    /// - 支持「以管理员身份重启」主动 ReleaseLock() 后由新进程等待接棒；
    /// - 二次启动将命令行参数转发给主实例。
    /// </summary>
    public sealed class SingleInstanceManager : IDisposable
    {
        public const string DefaultMutexName = @"Local\WinPtrSc_SingleInstance_Mutex_v1";
        public const string DefaultPipeName = "WinPtrSc_SingleInstance_Pipe_v1";

        public event EventHandler<string[]> SecondaryInstanceActivated;

        private readonly string _mutexName;
        private readonly string _pipeName;
        private readonly object _lock = new object();

        private Mutex _mutex;
        private bool _hasOwnership;
        private CancellationTokenSource _listenCts;
        private Task _listenTask;
        private bool _disposed;

        public bool HasOwnership => _hasOwnership;

        public SingleInstanceManager(
            string mutexName = DefaultMutexName,
            string pipeName = DefaultPipeName)
        {
            _mutexName = string.IsNullOrWhiteSpace(mutexName) ? DefaultMutexName : mutexName;
            _pipeName = string.IsNullOrWhiteSpace(pipeName) ? DefaultPipeName : pipeName;
        }

        public bool TryAcquire(int waitTimeoutMs = 0)
        {
            lock (_lock)
            {
                if (_disposed) return false;
                if (_hasOwnership) return true;

                Mutex mutex = CreateMutexWithCurrentUserAccess(_mutexName);
                if (mutex == null)
                {
                    return false;
                }

                bool acquired = false;
                try
                {
                    acquired = mutex.WaitOne(Math.Max(0, waitTimeoutMs), false);
                }
                catch (AbandonedMutexException)
                {
                    // 前一个实例崩溃遗留锁，当前进程直接安全接管
                    acquired = true;
                }
                catch (UnauthorizedAccessException)
                {
                    acquired = false;
                }
                catch
                {
                    acquired = false;
                }

                if (acquired)
                {
                    _mutex = mutex;
                    _hasOwnership = true;
                    return true;
                }

                try { mutex.Dispose(); } catch { }
                return false;
            }
        }

        private static Mutex CreateMutexWithCurrentUserAccess(string mutexName)
        {
            try
            {
                var sid = WindowsIdentity.GetCurrent()?.User;
                if (sid != null)
                {
                    var security = new MutexSecurity();
                    security.AddAccessRule(new MutexAccessRule(
                        sid,
                        MutexRights.FullControl,
                        AccessControlType.Allow));
                    return new Mutex(initiallyOwned: false, name: mutexName, createdNew: out _, mutexSecurity: security);
                }
            }
            catch (UnauthorizedAccessException)
            {
                // 已有高权限实例持有同名锁
                return null;
            }
            catch { }

            try
            {
                return new Mutex(initiallyOwned: false, name: mutexName);
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
            catch
            {
                return null;
            }
        }

        public void StartListening()
        {
            lock (_lock)
            {
                if (_disposed || !_hasOwnership || _listenCts != null)
                    return;

                _listenCts = new CancellationTokenSource();
                var token = _listenCts.Token;
                _listenTask = Task.Run(() => ListenLoopAsync(token), token);
            }
        }

        private async Task ListenLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                NamedPipeServerStream server = null;
                try
                {
                    server = CreatePipeServer(_pipeName);
                    await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                    if (token.IsCancellationRequested) break;

                    string[] args = ReadArgsFromStream(server);
                    try { server.Dispose(); } catch { }
                    server = null;

                    _ = Task.Run(() =>
                    {
                        try
                        {
                            SecondaryInstanceActivated?.Invoke(this, args);
                        }
                        catch { }
                    });
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    try { await Task.Delay(120, token).ConfigureAwait(false); } catch { break; }
                }
                finally
                {
                    try { server?.Dispose(); } catch { }
                }
            }
        }

        private static NamedPipeServerStream CreatePipeServer(string pipeName)
        {
            try
            {
                var sid = WindowsIdentity.GetCurrent()?.User;
                if (sid != null)
                {
                    var security = new PipeSecurity();
                    security.AddAccessRule(new PipeAccessRule(
                        sid,
                        PipeAccessRights.FullControl,
                        AccessControlType.Allow));
                    return new NamedPipeServerStream(
                        pipeName,
                        PipeDirection.In,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous,
                        4096,
                        4096,
                        security);
                }
            }
            catch { }

            return new NamedPipeServerStream(
                pipeName,
                PipeDirection.In,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
        }

        private static string[] ReadArgsFromStream(Stream stream)
        {
            var list = new List<string>();
            using (var reader = new StreamReader(stream, new UTF8Encoding(false), false, 1024, leaveOpen: true))
            {
                string header = reader.ReadLine();
                if (header == null)
                    return Array.Empty<string>();

                if (int.TryParse(header, out int count) && count >= 0 && count <= 128)
                {
                    for (int i = 0; i < count; i++)
                    {
                        string line = reader.ReadLine();
                        if (line == null) break;
                        if (line.Length > 0) list.Add(line);
                    }
                    return list.ToArray();
                }

                // 兼容无计数头的纯文本行
                if (header.Length > 0) list.Add(header);
                string extra;
                while ((extra = reader.ReadLine()) != null)
                {
                    if (extra.Length > 0) list.Add(extra);
                }
            }
            return list.ToArray();
        }

        public static bool TryNotifyPrimaryInstance(
            string[] args,
            string pipeName = DefaultPipeName,
            int timeoutMs = 800)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                int remaining = Math.Max(100, timeoutMs - (int)sw.ElapsedMilliseconds);
                try
                {
                    using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out))
                    {
                        client.Connect(remaining);
                        var valid = new List<string>();
                        if (args != null)
                        {
                            for (int i = 0; i < args.Length; i++)
                            {
                                string a = args[i];
                                if (!string.IsNullOrEmpty(a))
                                {
                                    valid.Add(a.Replace("\r", string.Empty).Replace("\n", string.Empty));
                                }
                            }
                        }

                        using (var writer = new StreamWriter(client, new UTF8Encoding(false), 1024, leaveOpen: true))
                        {
                            writer.WriteLine(valid.Count.ToString());
                            for (int i = 0; i < valid.Count; i++)
                            {
                                writer.WriteLine(valid[i]);
                            }
                            writer.Flush();
                        }
                        return true;
                    }
                }
                catch (IOException) when (sw.ElapsedMilliseconds + 60 < timeoutMs)
                {
                    Thread.Sleep(25);
                }
                catch
                {
                    return false;
                }
            }
        }

        public void ReleaseLock()
        {
            CancellationTokenSource cts;
            Mutex mutex;
            bool hadOwnership;

            lock (_lock)
            {
                cts = _listenCts;
                _listenCts = null;
                _listenTask = null;

                mutex = _mutex;
                hadOwnership = _hasOwnership;
                _mutex = null;
                _hasOwnership = false;
            }

            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                try { cts.Dispose(); } catch { }
            }

            if (mutex != null)
            {
                if (hadOwnership)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
                try { mutex.Dispose(); } catch { }
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
            }
            ReleaseLock();
        }
    }
}
