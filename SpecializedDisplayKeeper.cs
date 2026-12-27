using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Windows.Devices.Display;
using Windows.Devices.Display.Core;
using Windows.Foundation.Metadata;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

namespace MicroWinUI
{
    internal sealed class SpecializedDisplayKeeper : IDisposable
    {
        private const int DebounceMs = 500;
        private const int PollIntervalMs = 5000;
        private const int MaxStateRetries = 3;

        private static readonly Lazy<bool> _isApiSupported = new Lazy<bool>(CheckApiSupported);

        private readonly object _threadLock = new object();
        private readonly AutoResetEvent _wakeEvent = new AutoResetEvent(false);
        private readonly Dictionary<string, TargetSession> _sessions = new Dictionary<string, TargetSession>(StringComparer.OrdinalIgnoreCase);

        // 以下字段仅在专用 MTA 线程上读写
        private DisplayManager _manager;

        private Thread _workerThread;
        private int _desiredRunning;
        private int _disposed;
        private int _isTearingDown;
        private int _needsReconcile;
        private int _needsReleaseAll;

        public static bool IsApiSupported
        {
            get { return _isApiSupported.Value; }
        }

        public bool IsRunning
        {
            get { return Volatile.Read(ref _desiredRunning) != 0 && Volatile.Read(ref _disposed) == 0; }
        }

        private static bool CheckApiSupported()
        {
            try
            {
                return ApiInformation.IsTypePresent("Windows.Devices.Display.Core.DisplayManager")
                    && ApiInformation.IsMethodPresent("Windows.Devices.Display.Core.DisplayManager", "Create")
                    && ApiInformation.IsMethodPresent("Windows.Devices.Display.Core.DisplayManager", "TryAcquireTargetsAndCreateEmptyState")
                    && ApiInformation.IsTypePresent("Windows.Devices.Display.Core.DisplayDevice")
                    && ApiInformation.IsMethodPresent("Windows.Devices.Display.Core.DisplayDevice", "CreatePrimary")
                    && ApiInformation.IsMethodPresent("Windows.Devices.Display.Core.DisplayDevice", "CreateSimpleScanout")
                    && ApiInformation.IsTypePresent("Windows.Devices.Display.Core.DisplayTaskPool")
                    && ApiInformation.IsMethodPresent("Windows.Devices.Display.Core.DisplayTaskPool", "ExecuteTask")
                    && ApiInformation.IsEnumNamedValuePresent("Windows.Devices.Display.DisplayMonitorUsageKind", "SpecialPurpose");
            }
            catch (Exception ex)
            {
                Debug.WriteLine("SpecializedDisplayKeeper.CheckApiSupported failed: " + ex);
                return false;
            }
        }

        public void Start()
        {
            if (!IsApiSupported || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            EnsureThreadStarted();
            Volatile.Write(ref _desiredRunning, 1);
            Interlocked.Exchange(ref _needsReconcile, 1);
            SafeSetWakeEvent();
        }

        public void Stop()
        {
            Volatile.Write(ref _desiredRunning, 0);
            SafeSetWakeEvent();
        }

        private void EnsureThreadStarted()
        {
            lock (_threadLock)
            {
                if (_workerThread != null || Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                var thread = new Thread(ThreadMain)
                {
                    IsBackground = true,
                    Name = "SpecializedDisplayKeeper.MTA"
                };
                thread.SetApartmentState(ApartmentState.MTA);
                _workerThread = thread;
                thread.Start();
            }
        }

        private void SafeSetWakeEvent()
        {
            try
            {
                _wakeEvent.Set();
            }
            catch (ObjectDisposedException) { }
        }

        private void ThreadMain()
        {
            try
            {
                while (Volatile.Read(ref _disposed) == 0)
                {
                    if (Volatile.Read(ref _desiredRunning) == 0)
                    {
                        if (_manager != null)
                        {
                            TeardownManagerCore();
                        }

                        if (Volatile.Read(ref _disposed) != 0)
                        {
                            break;
                        }

                        _wakeEvent.WaitOne();
                        continue;
                    }

                    if (_manager == null)
                    {
                        if (!StartManagerCore())
                        {
                            _wakeEvent.WaitOne(PollIntervalMs);
                            continue;
                        }

                        Interlocked.Exchange(ref _needsReleaseAll, 0);
                        Interlocked.Exchange(ref _needsReconcile, 0);
                        ReconcileCore();
                    }

                    if (Volatile.Read(ref _desiredRunning) == 0 || Volatile.Read(ref _disposed) != 0)
                    {
                        continue;
                    }

                    if (Interlocked.Exchange(ref _needsReleaseAll, 0) != 0)
                    {
                        ReleaseAllSessionsCore();
                    }

                    if (Interlocked.Exchange(ref _needsReconcile, 0) != 0)
                    {
                        if (!WaitDebounce())
                        {
                            continue;
                        }

                        // 合并防抖窗口内的连续事件
                        Interlocked.Exchange(ref _needsReconcile, 0);
                        if (Interlocked.Exchange(ref _needsReleaseAll, 0) != 0)
                        {
                            ReleaseAllSessionsCore();
                        }

                        ReconcileCore();
                    }

                    if (Volatile.Read(ref _desiredRunning) == 0 || Volatile.Read(ref _disposed) != 0)
                    {
                        continue;
                    }

                    bool signaled = _wakeEvent.WaitOne(PollIntervalMs);
                    if (!signaled && Volatile.Read(ref _desiredRunning) != 0 && Volatile.Read(ref _disposed) == 0 && _manager != null)
                    {
                        ReconcileCore();
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("SpecializedDisplayKeeper.ThreadMain error: " + ex);
            }
            finally
            {
                TeardownManagerCore();
                try { _wakeEvent.Dispose(); } catch { }
            }
        }

        private bool WaitDebounce()
        {
            const int sliceMs = 50;
            int remaining = DebounceMs;
            while (remaining > 0)
            {
                if (Volatile.Read(ref _desiredRunning) == 0 || Volatile.Read(ref _disposed) != 0)
                {
                    return false;
                }

                int step = Math.Min(sliceMs, remaining);
                Thread.Sleep(step);
                remaining -= step;
            }

            return Volatile.Read(ref _desiredRunning) != 0 && Volatile.Read(ref _disposed) == 0;
        }

        private bool StartManagerCore()
        {
            try
            {
                var manager = DisplayManager.Create(DisplayManagerOptions.None);
                manager.Changed += OnManagerChanged;
                manager.Enabled += OnManagerEnabled;
                manager.Disabled += OnManagerDisabled;
                manager.PathsFailedOrInvalidated += OnPathsFailedOrInvalidated;
                manager.Start();
                _manager = manager;
                Debug.WriteLine("SpecializedDisplayKeeper: Started on MTA thread.");
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("SpecializedDisplayKeeper.StartManagerCore failed: " + ex);
                return false;
            }
        }

        private void TeardownManagerCore()
        {
            var manager = _manager;
            _manager = null;

            if (manager == null)
            {
                _sessions.Clear();
                return;
            }

            Volatile.Write(ref _isTearingDown, 1);
            try
            {
                // 1. 必须在取消事件订阅前调用 Stop()：
                //    DisplayManager.Stop() 会同步触发 Disabled 事件，如果此时没有订阅者把 args.Handled 设为 true，
                //    DispBroker.dll 会直接触发 __fastfail(FAST_FAIL_FATAL_APP_EXIT, 0xc0000409 / 0x7) 强杀进程。
                try { manager.Stop(); } catch { }

                // 2. Stop() 返回后再取消所有事件订阅
                try { manager.Changed -= OnManagerChanged; } catch { }
                try { manager.Enabled -= OnManagerEnabled; } catch { }
                try { manager.Disabled -= OnManagerDisabled; } catch { }
                try { manager.PathsFailedOrInvalidated -= OnPathsFailedOrInvalidated; } catch { }

                // 3. 按严格逆序释放全部会话及底层 COM 对象，最后再 ReleaseTarget
                ReleaseAllSessionsCore(manager);

                // 4. 关闭并释放 DisplayManager
                try { manager.Dispose(); } catch { }
                SafeReleaseCom(manager);

                Debug.WriteLine("SpecializedDisplayKeeper: Stopped cleanly on MTA thread.");
            }
            finally
            {
                Volatile.Write(ref _isTearingDown, 0);
            }
        }

        private void OnManagerChanged(DisplayManager sender, DisplayManagerChangedEventArgs args)
        {
            args.Handled = true;
            if (Volatile.Read(ref _isTearingDown) != 0 || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            Interlocked.Exchange(ref _needsReconcile, 1);
            SafeSetWakeEvent();
        }

        private void OnManagerEnabled(DisplayManager sender, DisplayManagerEnabledEventArgs args)
        {
            args.Handled = true;
            if (Volatile.Read(ref _isTearingDown) != 0 || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            Interlocked.Exchange(ref _needsReconcile, 1);
            SafeSetWakeEvent();
        }

        private void OnManagerDisabled(DisplayManager sender, DisplayManagerDisabledEventArgs args)
        {
            args.Handled = true;
            if (Volatile.Read(ref _isTearingDown) != 0 || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            Interlocked.Exchange(ref _needsReleaseAll, 1);
            SafeSetWakeEvent();
        }

        private void OnPathsFailedOrInvalidated(DisplayManager sender, DisplayManagerPathsFailedOrInvalidatedEventArgs args)
        {
            args.Handled = true;
            if (Volatile.Read(ref _isTearingDown) != 0 || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            Interlocked.Exchange(ref _needsReleaseAll, 1);
            Interlocked.Exchange(ref _needsReconcile, 1);
            SafeSetWakeEvent();
        }

        private void ReleaseAllSessionsCore(DisplayManager overrideManager = null)
        {
            var manager = overrideManager ?? _manager;
            if (_sessions.Count == 0)
            {
                return;
            }

            var toRelease = new List<TargetSession>(_sessions.Values);
            _sessions.Clear();

            foreach (var session in toRelease)
            {
                ReleaseSessionCore(manager, session);
            }
        }

        private static void ReleaseSessionCore(DisplayManager manager, TargetSession session)
        {
            if (session == null)
            {
                return;
            }

            // 严格逆序释放：Scanout -> Surface -> TaskPool -> Source -> Device -> State -> ReleaseTarget -> Target
            var scanout = session.Scanout;
            session.Scanout = null;
            SafeReleaseCom(scanout);

            var surface = session.Surface;
            session.Surface = null;
            SafeReleaseCom(surface);

            var taskPool = session.TaskPool;
            session.TaskPool = null;
            SafeReleaseCom(taskPool);

            var source = session.Source;
            session.Source = null;
            SafeReleaseCom(source);

            var device = session.Device;
            session.Device = null;
            SafeReleaseCom(device);

            var state = session.State;
            session.State = null;
            SafeReleaseCom(state);

            var target = session.Target;
            session.Target = null;
            if (target != null)
            {
                if (manager != null)
                {
                    SafeReleaseTarget(manager, target);
                }
                SafeReleaseCom(target);
            }
        }

        private void ReconcileCore()
        {
            var manager = _manager;
            if (manager == null || Volatile.Read(ref _desiredRunning) == 0 || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            // 1. 清理失效会话
            var staleKeys = new List<string>();
            foreach (var kv in _sessions)
            {
                var session = kv.Value;
                bool shouldRelease = false;
                try
                {
                    if (session.Target == null || session.Target.IsStale || !session.Target.IsConnected)
                    {
                        shouldRelease = true;
                    }
                }
                catch
                {
                    shouldRelease = true;
                }

                if (shouldRelease)
                {
                    ReleaseSessionCore(manager, session);
                    staleKeys.Add(kv.Key);
                }
            }

            foreach (var key in staleKeys)
            {
                _sessions.Remove(key);
            }

            // 2. 枚举并接管新增的 SpecialPurpose 目标
            IReadOnlyList<DisplayTarget> targets;
            try
            {
                targets = manager.GetCurrentTargets();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("SpecializedDisplayKeeper.GetCurrentTargets failed: " + ex);
                return;
            }

            foreach (var target in targets)
            {
                if (Volatile.Read(ref _desiredRunning) == 0 || Volatile.Read(ref _disposed) != 0)
                {
                    SafeReleaseCom(target);
                    return;
                }

                bool connected;
                bool stale;
                DisplayMonitorUsageKind usageKind;
                string key;

                try
                {
                    connected = target.IsConnected;
                    stale = target.IsStale;
                    usageKind = target.UsageKind;
                    key = BuildTargetKey(target);
                }
                catch
                {
                    SafeReleaseCom(target);
                    continue;
                }

                if (!connected || stale || usageKind != DisplayMonitorUsageKind.SpecialPurpose || _sessions.ContainsKey(key))
                {
                    SafeReleaseCom(target);
                    continue;
                }

                var session = TryAcquireAndPresent(manager, target);
                if (session != null)
                {
                    if (Volatile.Read(ref _desiredRunning) != 0 && Volatile.Read(ref _disposed) == 0)
                    {
                        _sessions[key] = session;
                    }
                    else
                    {
                        ReleaseSessionCore(manager, session);
                    }
                }
                else
                {
                    SafeReleaseCom(target);
                }
            }
        }

        private static TargetSession TryAcquireAndPresent(DisplayManager manager, DisplayTarget target)
        {
            for (int attempt = 1; attempt <= MaxStateRetries; attempt++)
            {
                bool acquired = false;
                DisplayState state = null;
                DisplayPath path = null;
                DisplayDevice device = null;
                DisplaySource source = null;
                DisplayTaskPool taskPool = null;
                DisplaySurface surface = null;
                DisplayScanout scanout = null;
                DisplayTask task = null;

                try
                {
                    var acquireResult = manager.TryAcquireTargetsAndCreateEmptyState(new[] { target });
                    if (acquireResult.ErrorCode != DisplayManagerResult.Success || acquireResult.State == null)
                    {
                        Debug.WriteLine($"SpecializedDisplayKeeper: Acquire failed, ErrorCode={acquireResult.ErrorCode}, Ext={acquireResult.ExtendedErrorCode}");
                        SafeReleaseCom(acquireResult.State);
                        SafeReleaseCom(acquireResult);
                        return null;
                    }

                    acquired = true;
                    state = acquireResult.State;
                    SafeReleaseCom(acquireResult);

                    path = state.ConnectTarget(target);
                    var modes = path.FindModes(DisplayModeQueryOptions.None);
                    if (modes == null || modes.Count == 0)
                    {
                        Debug.WriteLine("SpecializedDisplayKeeper: FindModes returned no modes.");
                        SafeReleaseCom(path);
                        SafeReleaseCom(state);
                        SafeReleaseTarget(manager, target);
                        return null;
                    }

                    byte[] edid = null;
                    try
                    {
                        var monitor = target.TryGetMonitor();
                        if (monitor != null)
                        {
                            edid = monitor.GetDescriptor(DisplayMonitorDescriptorKind.Edid);
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"SpecializedDisplayKeeper: Failed to read EDID: {ex.Message}");
                    }

                    var edidProfile = EdidTimingParser.Parse(edid);
                    Debug.WriteLine($"SpecializedDisplayKeeper: EDID parsed, HasADB={edidProfile.HasAudioDataBlock}, Timings={edidProfile.Timings.Count}, RequiredAudio={edidProfile.RequiredAudioPacketsPerSec / 1000.0:F0}k pkt/s, SafeAudio={edidProfile.SafeAudioPacketsPerSec / 1000.0:F0}k pkt/s");

                    var chosenMode = SelectModeFromEdid(modes, edidProfile, out EdidTiming matchedTiming);
                    path.ApplyPropertiesFromMode(chosenMode);

                    var funcResult = state.TryFunctionalize(DisplayStateFunctionalizeOptions.None);
                    var funcStatus = funcResult.Status;
                    SafeReleaseCom(funcResult);
                    if (funcStatus == DisplayStateOperationStatus.SystemStateChanged)
                    {
                        SafeReleaseCom(path);
                        SafeReleaseCom(state);
                        SafeReleaseTarget(manager, target);
                        acquired = false;
                        Thread.Sleep(200);
                        continue;
                    }

                    var applyResult = state.TryApply(DisplayStateApplyOptions.FailIfStateChanged);
                    var applyStatus = applyResult.Status;
                    var applyExt = applyResult.ExtendedErrorCode;
                    SafeReleaseCom(applyResult);
                    if (applyStatus == DisplayStateOperationStatus.SystemStateChanged)
                    {
                        SafeReleaseCom(path);
                        SafeReleaseCom(state);
                        SafeReleaseTarget(manager, target);
                        acquired = false;
                        Thread.Sleep(200);
                        continue;
                    }
                    if (applyStatus != DisplayStateOperationStatus.Success)
                    {
                        Debug.WriteLine($"SpecializedDisplayKeeper: TryApply failed, Status={applyStatus}, Ext={applyExt}");
                        SafeReleaseCom(path);
                        SafeReleaseCom(state);
                        SafeReleaseTarget(manager, target);
                        return null;
                    }

                    var resolution = path.SourceResolution ?? chosenMode.SourceResolution;
                    var pixelFormat = path.SourcePixelFormat != DirectXPixelFormat.Unknown
                        ? path.SourcePixelFormat
                        : chosenMode.SourcePixelFormat;
                    if (pixelFormat == DirectXPixelFormat.Unknown)
                    {
                        pixelFormat = DirectXPixelFormat.B8G8R8A8UIntNormalized;
                    }

                    SafeReleaseCom(path);
                    path = null;

                    device = manager.CreateDisplayDevice(target.Adapter);
                    source = device.CreateScanoutSource(target);
                    taskPool = device.CreateTaskPool();

                    var primaryDesc = new DisplayPrimaryDescription(
                        (uint)Math.Max(1, resolution.Width),
                        (uint)Math.Max(1, resolution.Height),
                        pixelFormat,
                        DirectXColorSpace.RgbFullG22NoneP709,
                        false,
                        new Direct3DMultisampleDescription { Count = 1, Quality = 0 });

                    // WDDM 将新分配的 Primary Surface 零初始化为纯黑
                    surface = device.CreatePrimary(target, primaryDesc);
                    scanout = device.CreateSimpleScanout(source, surface, 0, 1);

                    task = taskPool.CreateTask();
                    task.SetScanout(scanout);
                    taskPool.ExecuteTask(task);
                    SafeReleaseCom(task);
                    task = null;

                    double chosenHz = GetRefreshRateHz(chosenMode);
                    if (matchedTiming != null)
                    {
                        Debug.WriteLine($"SpecializedDisplayKeeper: Acquired & presented black frame {resolution.Width}x{resolution.Height}@{chosenHz:F2}Hz, Format={pixelFormat}, EDID={matchedTiming.Source}, PixelClock={matchedTiming.PixelClockHz / 1000000.0:F2}MHz, HBlank={matchedTiming.HBlank}, AudioCap={matchedTiming.AudioPacketsPerSec / 1000.0:F1}k pkt/s");
                    }
                    else
                    {
                        Debug.WriteLine($"SpecializedDisplayKeeper: Acquired & presented black frame {resolution.Width}x{resolution.Height}@{chosenHz:F2}Hz, Format={pixelFormat}, EDID=Fallback(no timing match)");
                    }

                    return new TargetSession(target, state, device, source, taskPool, surface, scanout);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"SpecializedDisplayKeeper: TryAcquireAndPresent attempt {attempt} failed: {ex}");
                    SafeReleaseCom(task);
                    SafeReleaseCom(scanout);
                    SafeReleaseCom(surface);
                    SafeReleaseCom(taskPool);
                    SafeReleaseCom(source);
                    SafeReleaseCom(device);
                    SafeReleaseCom(path);
                    SafeReleaseCom(state);
                    if (acquired)
                    {
                        SafeReleaseTarget(manager, target);
                    }
                    return null;
                }
            }

            return null;
        }

        private static double GetRefreshRateHz(DisplayModeInfo mode)
        {
            var r = mode.PresentationRate.VerticalSyncRate;
            return r.Denominator > 0 ? (double)r.Numerator / r.Denominator : 0.0;
        }

        private static DisplayModeInfo SelectModeFromEdid(
            IReadOnlyList<DisplayModeInfo> modes,
            EdidAudioVideoProfile profile,
            out EdidTiming matchedTiming)
        {
            // 纯基于 EDID 物理参数选择（不写死分辨率/帧率档位）：
            // 1. 优先满足 EDID 音频需求 1.5 倍安全余量的模式（Tier 0）：
            //    取像素时钟（MHz 档位，容差 1 MHz 以合并 74.18 / 74.25 MHz）最低者以降低线材衰减与功耗；
            //    同一像素时钟档位内，优先选择音频发包能力（HBlank * HFreq）最高的模式。
            // 2. 若无模式达到 1.5 倍安全余量，则取满足 1.0 倍需求的模式（Tier 1），按音频发包能力降序。
            // 3. 若 EDID 缺失或未匹配到任何时序（Tier 2），回退到像素吞吐量最高的模式以避免音频带宽不足。
            var evaluated = modes
                .Select(m =>
                {
                    double hz = GetRefreshRateHz(m);
                    int w = m.TargetResolution.Width > 0 ? m.TargetResolution.Width : m.SourceResolution.Width;
                    int h = m.TargetResolution.Height > 0 ? m.TargetResolution.Height : m.SourceResolution.Height;
                    var timing = EdidTimingParser.FindBestMatchingTiming(profile, w, h, hz, m.IsInterlaced);

                    int tier;
                    if (timing != null && timing.AudioPacketsPerSec >= profile.SafeAudioPacketsPerSec)
                    {
                        tier = 0;
                    }
                    else if (timing != null && timing.AudioPacketsPerSec >= profile.RequiredAudioPacketsPerSec)
                    {
                        tier = 1;
                    }
                    else
                    {
                        tier = 2;
                    }

                    long pixelClockBucketMHz = timing != null
                        ? (long)Math.Round(timing.PixelClockHz / 1000000.0)
                        : long.MaxValue;

                    return new
                    {
                        Mode = m,
                        Timing = timing,
                        Hz = hz,
                        Width = w,
                        Height = h,
                        Tier = tier,
                        PixelClockBucketMHz = pixelClockBucketMHz
                    };
                })
                .ToList();

            var best = evaluated
                .OrderBy(e => e.Mode.IsInterlaced ? 1 : 0)
                .ThenBy(e => e.Mode.IsStereo ? 1 : 0)
                .ThenBy(e => e.Mode.SourcePixelFormat == DirectXPixelFormat.B8G8R8A8UIntNormalized ? 0 : 1)
                .ThenBy(e => e.Tier)
                .ThenBy(e => e.Tier == 0 ? e.PixelClockBucketMHz : 0L)
                .ThenByDescending(e => e.Timing != null ? e.Timing.AudioPacketsPerSec : 0.0)
                .ThenBy(e => e.Tier == 1 && e.Timing != null ? e.Timing.PixelClockHz : 0L)
                .ThenByDescending(e => e.Tier == 2 ? (double)e.Width * e.Height * Math.Max(1.0, e.Hz) : 0.0)
                .ThenBy(e => (long)e.Width * e.Height)
                .ThenByDescending(e => e.Hz)
                .First();

            matchedTiming = best.Timing;
            return best.Mode;
        }

        private static string BuildTargetKey(DisplayTarget target)
        {
            var id = target.Adapter.Id;
            return $"{id.HighPart:X8}:{id.LowPart:X8}:{target.AdapterRelativeId:X8}";
        }

        private static void SafeReleaseTarget(DisplayManager manager, DisplayTarget target)
        {
            try
            {
                manager.ReleaseTarget(target);
            }
            catch { }
        }

        private static void SafeReleaseCom(object obj)
        {
            if (obj == null)
            {
                return;
            }

            try
            {
                if (Marshal.IsComObject(obj))
                {
                    Marshal.FinalReleaseComObject(obj);
                }
            }
            catch { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Volatile.Write(ref _desiredRunning, 0);
            SafeSetWakeEvent();

            Thread thread;
            lock (_threadLock)
            {
                thread = _workerThread;
            }

            if (thread != null && thread != Thread.CurrentThread)
            {
                try { thread.Join(1500); } catch { }
            }
        }

        private sealed class TargetSession
        {
            public TargetSession(
                DisplayTarget target,
                DisplayState state,
                DisplayDevice device,
                DisplaySource source,
                DisplayTaskPool taskPool,
                DisplaySurface surface,
                DisplayScanout scanout)
            {
                Target = target;
                State = state;
                Device = device;
                Source = source;
                TaskPool = taskPool;
                Surface = surface;
                Scanout = scanout;
            }

            // 保持全部 WinRT 对象的强引用，防止 GC 回收导致 Scanout 中断
            public DisplayTarget Target { get; set; }
            public DisplayState State { get; set; }
            public DisplayDevice Device { get; set; }
            public DisplaySource Source { get; set; }
            public DisplayTaskPool TaskPool { get; set; }
            public DisplaySurface Surface { get; set; }
            public DisplayScanout Scanout { get; set; }
        }
    }
}
