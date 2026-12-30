using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace GI_Subtitles.Core.Runtime
{
    // Trimming the working set or forcing a blocking collection delays the next subtitle.
    internal static class RamDiag
    {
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
                try { if (Common.Logger.IsDebugEnabled) Common.Logger.Log.Debug($"[RAM] {name}: checkpoint failed: {ex.Message}"); } catch { }
            }
        }

        // Loading leaves about 200 MB collectible while the app may sit idle.
        // A background collection paused the app for 10 ms versus 300 ms for a forced one.
        public static void SweepAfterLoading() => GC.Collect(2, GCCollectionMode.Default, blocking: false);

        // Sampling during the step catches peaks that can trigger paging before the next checkpoint.
        public static PeakScope TrackPeak(string step) => new(step);

        internal sealed class PeakScope : IDisposable
        {
            private const int SampleIntervalMs = 25;

            private readonly string _step;
            private readonly ManualResetEventSlim _over = new();
            private readonly Thread _sampler;
            private readonly long _privateAtStart;
            // Windows records peaks even when a collection pauses the sampler.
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
            internal static MemoryCounters Now()
            {
                K32GetProcessMemoryInfo(GetCurrentProcess(), out var now, Marshal.SizeOf<MemoryCounters>());
                return now;
            }

            private MemoryCounters Sample()
            {
                var now = Now();
                _private = Math.Max(_private, (long)now.PagefileUsage);
                _workingSet = Math.Max(_workingSet, (long)now.WorkingSetSize);
                _heap = Math.Max(_heap, GC.GetTotalMemory(forceFullCollection: false));
                return now;
            }

            /// <summary>PROCESS_MEMORY_COUNTERS.</summary>
            [StructLayout(LayoutKind.Sequential)]
            internal struct MemoryCounters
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

        private const int CheckIntervalMs = 120_000, ChecksPerHour = 30;
        private static Timer _periodicLogTimer;
        private static long _loggedPrivate;
        private static int _checksSinceLog;

        public static void StartPeriodicLog() =>
            _periodicLogTimer ??= new Timer(_ => LogWhenChanged(), null, CheckIntervalMs, CheckIntervalMs);

        private static void LogWhenChanged()
        {
            long now = (long)PeakScope.Now().PagefileUsage;
            if (Math.Abs(now - _loggedPrivate) < _loggedPrivate / 10 && ++_checksSinceLog < ChecksPerHour) return;
            (_loggedPrivate, _checksSinceLog) = (now, 0);
            LogCheckpoint("periodic");
        }
    }
}
