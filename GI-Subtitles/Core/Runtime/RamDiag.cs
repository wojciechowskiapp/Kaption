using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using GI_Subtitles.Common;   // Logger — was resolved via the removed Views.Logger

namespace GI_Subtitles.Core.Runtime
{
    /// <summary>
    /// RAM log lines, and the full collection at start.
    ///
    /// Nothing here trims the working set. That only moved memory from "in use" to "standby" in Task Manager, and
    /// the first line after a pause had to wait while Windows brought the matcher's pages back.
    /// </summary>
    internal static class RamDiag
    {
        /// <summary>
        /// Emits one INFO log line with working-set, commit size, and GC
        /// generation counts. Use at before/after boundaries of heavy
        /// allocation phases to pinpoint where RSS grows.
        /// </summary>
        public static void LogCheckpoint(string name)
        {
            if (string.IsNullOrEmpty(name)) name = "(unnamed)";
            try
            {
                using (var proc = Process.GetCurrentProcess())
                {
                    long wsMb = proc.WorkingSet64 / (1024L * 1024L);
                    long privMb = proc.PrivateMemorySize64 / (1024L * 1024L);
                    long pagedMb = proc.PagedMemorySize64 / (1024L * 1024L);
                    int gen0 = GC.CollectionCount(0);
                    int gen1 = GC.CollectionCount(1);
                    int gen2 = GC.CollectionCount(2);
                    long heapMb = GC.GetTotalMemory(forceFullCollection: false) / (1024L * 1024L);
                    Common.Logger.Log.Info(
                        $"[RAM] {name}: WS={wsMb} MB · Private={privMb} MB · Paged={pagedMb} MB · GCheap={heapMb} MB · Gen0={gen0} Gen1={gen1} Gen2={gen2}");
                }
            }
            catch (Exception ex)
            {
                // Never let diagnostic code break the app.
                try { if (Common.Logger.IsDebugEnabled) Common.Logger.Log.Debug($"[RAM] {name}: checkpoint failed: {ex.Message}"); } catch { /* swallow */ }
            }
        }

        /// <summary>
        /// Full release hint: forces a Gen2 GC + LOH compact.
        /// Use at transitional moments (OCR stop, game switch, settings close)
        /// where the user is not actively translating — blocking Gen2 here is
        /// acceptable. Never call during an OCR tick.
        /// </summary>
        public static void AggressiveReclaim(string reason)
        {
            try
            {
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                LogCheckpoint($"after AggressiveReclaim ({reason})");
            }
            catch (Exception ex)
            {
                try { if (Common.Logger.IsDebugEnabled) Common.Logger.Log.Debug($"[RAM] AggressiveReclaim({reason}) failed: {ex.Message}"); } catch { /* swallow */ }
            }
        }

        /// <summary>
        /// Watches memory while <paramref name="step"/> runs and logs its highest point when disposed: a checkpoint after
        /// the step comes too late, and that point is what makes a small PC swap.
        /// </summary>
        public static PeakScope TrackPeak(string step) => new(step);

        internal sealed class PeakScope : IDisposable
        {
            private const int SampleIntervalMs = 25;

            private readonly string _step;
            private readonly ManualResetEventSlim _over = new();
            private readonly Thread _sampler;
            private readonly long _privateAtStart;
            // Windows' own highest values since the process started. It sees what the samples step over (a collection stops the sampler too).
            private readonly long _osPeakPrivateAtStart, _osPeakWorkingSetAtStart;
            private long _private, _workingSet, _heap;

            internal PeakScope(string step)
            {
                _step = step;
                var first = Sample();
                _privateAtStart = _private;
                _osPeakPrivateAtStart = (long)first.PeakPagefileUsage;
                _osPeakWorkingSetAtStart = (long)first.PeakWorkingSetSize;
                try
                {
                    // Its own thread: the index build fills the pool, and a pool timer would wait behind it.
                    var sampler = new Thread(() => { while (!_over.Wait(SampleIntervalMs)) Sample(); })
                    {
                        IsBackground = true,
                        Name = "Kaption-RamDiag-Peak",
                    };
                    sampler.Start();
                    _sampler = sampler;
                }
                catch (Exception) { /* no thread on a PC out of memory: the two ends and Windows' peak still count */ }
            }

            public void Dispose()
            {
                if (_over.IsSet) return;
                _over.Set();
                _sampler?.Join();
                var last = Sample();
                if ((long)last.PeakPagefileUsage > _osPeakPrivateAtStart) _private = Math.Max(_private, (long)last.PeakPagefileUsage);
                if ((long)last.PeakWorkingSetSize > _osPeakWorkingSetAtStart) _workingSet = Math.Max(_workingSet, (long)last.PeakWorkingSetSize);
                const long Mb = 1024 * 1024;
                Common.Logger.Log.Info(
                    $"[RAM] peak during {_step}: Private={_private / Mb} MB (from {_privateAtStart / Mb} MB) · " +
                    $"WS={_workingSet / Mb} MB · GCheap={_heap / Mb} MB");
            }

            // Not System.Diagnostics.Process: each refresh there lists every process of the PC, forty times a second.
            private MemoryCounters Sample()
            {
                K32GetProcessMemoryInfo(GetCurrentProcess(), out var now, Marshal.SizeOf<MemoryCounters>());
                _private = Math.Max(_private, (long)now.PagefileUsage);
                _workingSet = Math.Max(_workingSet, (long)now.WorkingSetSize);
                _heap = Math.Max(_heap, GC.GetTotalMemory(forceFullCollection: false));
                return now;
            }

            /// <summary>PROCESS_MEMORY_COUNTERS.</summary>
            [StructLayout(LayoutKind.Sequential)]
            private struct MemoryCounters
            {
                public uint Size, PageFaultCount;
                public nuint PeakWorkingSetSize, WorkingSetSize;
                public nuint QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage;
                public nuint PagefileUsage, PeakPagefileUsage;
            }

            [DllImport("kernel32.dll")]
            private static extern IntPtr GetCurrentProcess();

            [DllImport("kernel32.dll")]
            private static extern bool K32GetProcessMemoryInfo(IntPtr process, out MemoryCounters counters, int size);
        }

        // ── Background memory watchdog ────────────────────────────────────
        //
        // Runs ONE long-lived background thread that:
        //   (1) Sits on GC.WaitForFullGCApproach / Complete and logs .NET's
        //       natural full GCs (Gen2 threshold, OS low-mem pressure) — NOT
        //       our own AggressiveReclaim calls. It only logs: this runs
        //       during play.
        //   (2) Separately, on a cheap timer, emits a [RAM] checkpoint every
        //       N seconds so long-running sessions have a trend log.
        //
        // Zero cost when GC is idle — `WaitForFullGCApproach` blocks without
        // polling. The periodic timer is a simple Timer that fires on a
        // ThreadPool thread; its overhead is a single log line per interval.

        private static int _monitorStarted;           // 0 = not started, 1 = started
        private static System.Threading.Timer _periodicLogTimer;
        private const int PeriodicLogIntervalMs = 120_000;   // 2 min
        private const int MaxNotificationThreshold = 99;     // .NET accepts 1..99
        private const int MinNotificationThreshold = 25;     // trigger when heap is 25% toward Gen2 budget

        /// <summary>
        /// Starts the background memory watchdog. Safe to call once; repeat
        /// calls are no-ops. Idempotent across app domain lifetimes.
        /// </summary>
        public static void StartBackgroundMonitor()
        {
            if (System.Threading.Interlocked.Exchange(ref _monitorStarted, 1) != 0)
            {
                return; // already running
            }

            try
            {
                // Register for full GC notifications. The two numbers are
                // thresholds for "approach" and "complete" — low values mean
                // we get notified earlier. CLR docs say 1..99.
                GC.RegisterForFullGCNotification(MinNotificationThreshold, MinNotificationThreshold);

                var waiter = new System.Threading.Thread(FullGcWaiterLoop)
                {
                    IsBackground = true,
                    Name = "Kaption-RamDiag-GCWaiter",
                    Priority = System.Threading.ThreadPriority.BelowNormal,
                };
                waiter.Start();

                _periodicLogTimer = new System.Threading.Timer(
                    _ => LogCheckpoint("periodic"),
                    state: null,
                    dueTime: PeriodicLogIntervalMs,
                    period: PeriodicLogIntervalMs);

                Common.Logger.Log.Info($"[RAM] Background monitor started (full-GC watcher + {PeriodicLogIntervalMs / 1000}s periodic log).");
            }
            catch (Exception ex)
            {
                try { Common.Logger.Log.Warn($"[RAM] StartBackgroundMonitor failed: {ex.Message}"); } catch { /* swallow */ }
                System.Threading.Interlocked.Exchange(ref _monitorStarted, 0);
            }
        }

        /// <summary>
        /// Stops the background watchdog. Call on app shutdown so the
        /// waiter thread doesn't block the CLR teardown.
        /// </summary>
        public static void StopBackgroundMonitor()
        {
            try
            {
                GC.CancelFullGCNotification();
                var t = _periodicLogTimer;
                _periodicLogTimer = null;
                t?.Dispose();
            }
            catch (Exception ex)
            {
                try { if (Common.Logger.IsDebugEnabled) Common.Logger.Log.Debug($"[RAM] StopBackgroundMonitor: {ex.Message}"); } catch { /* swallow */ }
            }
        }

        private static void FullGcWaiterLoop()
        {
            while (System.Threading.Volatile.Read(ref _monitorStarted) == 1)
            {
                GCNotificationStatus approach;
                try
                {
                    // Block until the CLR says a full GC is approaching, or
                    // notifications are cancelled. No polling — returns
                    // immediately on event.
                    approach = GC.WaitForFullGCApproach();
                }
                catch (InvalidOperationException)
                {
                    // Notifications were cancelled while we were waiting.
                    break;
                }
                catch (Exception ex)
                {
                    try { if (Common.Logger.IsDebugEnabled) Common.Logger.Log.Debug($"[RAM] WaitForFullGCApproach: {ex.Message}"); } catch { /* swallow */ }
                    break;
                }

                if (approach == GCNotificationStatus.Canceled || approach == GCNotificationStatus.NotApplicable)
                {
                    break;
                }

                if (approach == GCNotificationStatus.Succeeded)
                {
                    // Full GC is imminent. We don't try to front-run it —
                    // just log for visibility and let it happen.
                    try { Common.Logger.Log.Info("[RAM] auto: full GC approaching"); } catch { /* swallow */ }

                    try
                    {
                        GCNotificationStatus complete = GC.WaitForFullGCComplete();
                        if (complete == GCNotificationStatus.Succeeded)
                        {
                            LogCheckpoint("auto after full GC");
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        // Notifications cancelled between approach and complete.
                        break;
                    }
                    catch (Exception ex)
                    {
                        try { if (Common.Logger.IsDebugEnabled) Common.Logger.Log.Debug($"[RAM] WaitForFullGCComplete: {ex.Message}"); } catch { /* swallow */ }
                    }
                }
            }
        }
    }
}
