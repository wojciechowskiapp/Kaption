using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace GI_Subtitles.Services.Startup
{
    internal enum StartClaim
    {
        Running,
        HandedOver,
        /// <summary>Another copy holds the place and cannot be reached or replaced (started as administrator).</summary>
        Unreachable,
    }

    // Keep the mutex local to the Windows session. Claim it before logging because the running copy locks app.log.
    // Replace only an unresponsive instance.
    internal sealed class SingleInstance : IDisposable
    {
        public const string AppName = "Kaption";

        // Building a full dictionary blocked the UI for up to 0.6 s, or 4.5 s on one core.
        internal static readonly TimeSpan AnswerWait = TimeSpan.FromSeconds(10);
        // A copy that has not answered for a minute in all, and whose window thread does nothing, may be replaced.
        private static readonly TimeSpan ReplaceAfter = TimeSpan.FromSeconds(60);
        // Startup took 5–12 s plus 5 s offline for updates. Allow extra time on slow disks.
        private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan RestartWait = TimeSpan.FromSeconds(15);
        // Windows releases graphics memory before exit.
        // Until then the process holds app.log and its hotkeys.
        private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(10);

        private readonly string _name;
        private readonly Action<Action> _showWindow;
        private readonly Func<IReadOnlyList<Process>> _otherCopies;
        private Mutex _place;
        private EventWaitHandle _owner;
        private EventWaitHandle _show, _answer;
        private volatile bool _closing, _started;
        private readonly Stopwatch _sinceClaim = new();

        // The request arrives on a worker. Reply on the window thread to prove it is responsive.
        public SingleInstance(string name, Action<Action> showWindow, Func<IReadOnlyList<Process>> otherCopies)
        {
            _name = name;
            _showWindow = showWindow;
            _otherCopies = otherCopies;
        }

        public List<string> Notes { get; } = new();

        // The thread claiming the mutex must live as long as the application.
        public StartClaim Claim(bool quiet, bool restarted)
        {
            try
            {
                _place = new Mutex(false, _name);
                if (TryTake(_place, restarted ? RestartWait : quiet ? AnswerWait : TimeSpan.Zero)) return Run();
                if (quiet) return StartClaim.HandedOver;

                // One question at a time: two clicks at once would share one answer, and the start left without one
                // would replace a copy that works.
                using var turn = new Mutex(false, _name + "-Ask");
                if (!TryTake(turn, AnswerWait + ExitWait)) return StartClaim.HandedOver;
                try
                {
                    OpenSignals();
                    _answer.Reset();
                    AllowSetForegroundWindow(AnyProcess);
                    _show.Set();
                    return Answered(AnswerWait) ?? WaitForOwner();
                }
                finally { turn.ReleaseMutex(); }
            }
            catch (UnauthorizedAccessException)
            {
                // Objects of a copy started as administrator cannot be opened from a normal start.
                return quiet ? StartClaim.HandedOver : StartClaim.Unreachable;
            }
            catch (Exception ex)
            {
                // The guard is a convenience: a fault in it must never be what stops Kaption from starting.
                Notes.Add($"The check for another copy failed, starting anyway: {ex.GetType().Name}: {ex.Message}");
                return StartClaim.Running;
            }
        }

        private StartClaim Run()
        {
            OpenSignals();
            _owner = new EventWaitHandle(false, EventResetMode.ManualReset, OwnerName(Environment.ProcessId, GetCurrentThreadId()));
            _sinceClaim.Start();
            new Thread(Listen) { IsBackground = true, Name = "Kaption second start" }.Start();
            return StartClaim.Running;
        }

        private void OpenSignals()
        {
            _show ??= new EventWaitHandle(false, EventResetMode.AutoReset, _name + "-Show");
            _answer ??= new EventWaitHandle(false, EventResetMode.AutoReset, _name + "-Shown");
        }

        private void Listen()
        {
            while (true)
            {
                _show.WaitOne();
                if (_closing) return;   // no answer: the start that asked takes the place as soon as this copy is gone
                if (!_started && _sinceClaim.Elapsed < StartLimit) _answer.Set();   // still starting: the window comes when it is ready
                _showWindow(() => { if (!_closing) _answer.Set(); });
            }
        }

        private string OwnerName(int pid, int tid) => $"{_name}-Owner-{pid}-{tid}";

        // Its place comes free when it was closing. Null: neither happened in time.
        private StartClaim? Answered(TimeSpan wait) => WaitAny(_answer, _place, wait) switch
        {
            0 => StartClaim.HandedOver,
            1 => Run(),
            _ => null,
        };

        private StartClaim WaitForOwner()
        {
            IReadOnlyList<Process> copies = [];
            try
            {
                copies = _otherCopies();
                foreach (var copy in copies)
                {
                    if (!Runs(copy, Environment.ProcessPath)) continue;
                    foreach (ProcessThread thread in copy.Threads)
                    {
                        if (!EventWaitHandle.TryOpenExisting(OwnerName(copy.Id, thread.Id), out var marker)) continue;
                        using var owner = marker;
                        var cpu = thread.TotalProcessorTime;
                        if (Answered(ReplaceAfter - AnswerWait) is { } claim) return claim;
                        // A dispatcher still doing work may just be building a large index.
                        if (!owner.WaitOne(0) && thread.TotalProcessorTime == cpu)
                        {
                            _show.Reset();
                            if (Replace(copy))
                            {
                                _answer.Reset();   // an answer it gave at the last moment came from a copy that is gone
                                return TryTake(_place, ExitWait) ? Run() : StartClaim.Unreachable;
                            }
                        }
                        return Answered(ExitWait) ?? StartClaim.Unreachable;
                    }
                }
            }
            catch (Exception ex)
            {
                Notes.Add($"Could not verify the other copy ({ex.GetType().Name}).");
            }
            finally
            {
                foreach (var copy in copies) copy.Dispose();
            }
            return Answered(ExitWait) ?? StartClaim.Unreachable;
        }

        private bool Replace(Process other)
        {
            try
            {
                int id = other.Id;
                other.Kill();
                bool gone = other.WaitForExit(ExitWait);
                Notes.Add($"Closed the copy that did not answer (PID={id}, gone={gone}).");
                return true;   // on its way out even when Windows needs longer: its answer no longer counts
            }
            catch (Exception ex)
            {
                Notes.Add($"Could not close another copy: {ex.Message}");
                return false;
            }
        }

        // Only replace copies in this Windows session and, when specified, running the same executable.
        internal static IReadOnlyList<Process> OtherCopies(string processName, string programFile = null)
        {
            using var self = Process.GetCurrentProcess();
            return Process.GetProcessesByName(processName)
                .Where(p => p.Id != self.Id && p.SessionId == self.SessionId && (programFile == null || Runs(p, programFile)))
                .ToList();
        }

        internal static bool Runs(Process process, string programFile)
        {
            try { return programFile != null && string.Equals(process.MainModule?.FileName, programFile, StringComparison.OrdinalIgnoreCase); }
            catch (Exception) { return false; }
        }

        private static bool TryTake(Mutex mutex, TimeSpan wait)
        {
            try { return mutex.WaitOne(wait); }
            catch (AbandonedMutexException) { return true; }   // its owner ended without letting go: ours now
        }

        private static int WaitAny(WaitHandle first, Mutex second, TimeSpan wait)
        {
            try { return WaitHandle.WaitAny([first, second], wait); }
            catch (AbandonedMutexException) { return 1; }
        }

        /// <summary>The main window is up: from now on only the window thread answers.</summary>
        public void Started() => _started = true;

        // Stop answering during shutdown but keep the mutex until exit.
        public void Dispose()
        {
            _closing = true;
            _owner?.Set();
            _owner?.Dispose();
            _owner = null;
        }

        [DllImport("kernel32.dll")]
        private static extern int GetCurrentThreadId();

        private const int AnyProcess = -1;

        /// <summary>The start the player clicked may bring a window to the front; it passes that on to the running copy.</summary>
        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int processId);
    }
}
