using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace GI_Subtitles.Services.Startup
{
    /// <summary>What a start learned about the other copies of Kaption.</summary>
    internal enum StartClaim
    {
        /// <summary>This copy is the one that runs.</summary>
        Running,
        /// <summary>Another copy runs and answered (or this was a quiet start): this one ends.</summary>
        HandedOver,
        /// <summary>Another copy holds the place and cannot be reached or replaced (started as administrator).</summary>
        Unreachable,
    }

    /// <summary>
    /// One running Kaption per Windows session. A second start asks the first to show its window and ends; only a first
    /// copy that does not answer is replaced. The names carry no <c>Global\</c>, so another user's Kaption is never seen.
    /// Claim runs before the first log line (app.log is locked by the copy that has it open): the caller logs
    /// <see cref="Notes"/>.
    /// </summary>
    internal sealed class SingleInstance : IDisposable
    {
        public const string AppName = "Kaption";

        /// <summary>
        /// How long the window thread of the running copy has to answer; one that needs longer is frozen, and its player
        /// would have to end it in Task Manager. Measured longest block with a full dictionary being built: 0.6 s, and
        /// 4.5 s with the process held to one core.
        /// </summary>
        internal static readonly TimeSpan AnswerWait = TimeSpan.FromSeconds(10);
        /// <summary>
        /// How long a start may keep the window thread to itself: 5 to 12 s measured, plus 5 s of the update check without
        /// a network, and a slow disk takes several times that.
        /// </summary>
        private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(60);
        /// <summary>How long a restart waits for the copy that started it to finish closing.</summary>
        private static readonly TimeSpan RestartWait = TimeSpan.FromSeconds(15);
        /// <summary>How long a closed copy may take to be gone (Windows frees its graphics memory first): until then it holds app.log and the hotkeys.</summary>
        private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(10);

        private readonly string _name;
        private readonly Action<Action> _showWindow;
        private readonly Func<IReadOnlyList<Process>> _otherCopies;
        private Mutex _place;
        private EventWaitHandle _show, _answer;
        private volatile bool _closing, _started;
        private readonly Stopwatch _sinceClaim = new();

        /// <param name="showWindow">
        /// Called on a background thread each time another start asks for the window. It gets the answer to give, which
        /// must be called on the window thread: that it ran there is what the answer says.
        /// </param>
        public SingleInstance(string name, Action<Action> showWindow, Func<IReadOnlyList<Process>> otherCopies)
        {
            _name = name;
            _showWindow = showWindow;
            _otherCopies = otherCopies;
        }

        /// <summary>What happened, for the log.</summary>
        public List<string> Notes { get; } = new();

        /// <summary>Takes the place or finds out who has it. The thread that calls it must live as long as the app.</summary>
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
                    switch (WaitAny(_answer, _place, AnswerWait))
                    {
                        case 0: return StartClaim.HandedOver;
                        case 1: return Run();   // it was closing
                    }
                    _show.Reset();   // unanswered: this copy would take it for a new start
                    Notes.Add("Another Kaption holds the place and does not answer: replacing it.");
                    foreach (Process other in _otherCopies()) Replace(other);
                    return TryTake(_place, ExitWait) ? Run() : StartClaim.Unreachable;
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

        private void Replace(Process other)
        {
            using (other)
            {
                try
                {
                    int id = other.Id;
                    other.Kill();
                    Notes.Add($"Closed the copy that did not answer (PID={id}, gone={other.WaitForExit(ExitWait)}).");
                }
                catch (Exception ex) { Notes.Add($"Could not close another copy: {ex.Message}"); }
            }
        }

        /// <summary>
        /// The other processes named like this one in this Windows session; another user's Kaption is not ours to close.
        /// With <paramref name="programFile"/> only those running that very file.
        /// </summary>
        internal static IReadOnlyList<Process> OtherCopies(string processName, string programFile = null)
        {
            using var self = Process.GetCurrentProcess();
            return Process.GetProcessesByName(processName)
                .Where(p => p.Id != self.Id && p.SessionId == self.SessionId && (programFile == null || Runs(p, programFile)))
                .ToList();
        }

        private static bool Runs(Process process, string programFile)
        {
            try { return string.Equals(process.MainModule?.FileName, programFile, StringComparison.OrdinalIgnoreCase); }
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

        /// <summary>The app is closing: later starts are not answered any more. The place itself is let go by the process's end.</summary>
        public void Dispose() => _closing = true;

        private const int AnyProcess = -1;

        /// <summary>The start the player clicked may bring a window to the front; it passes that on to the running copy.</summary>
        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int processId);
    }
}
