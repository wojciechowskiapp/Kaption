using System;
using System.Threading.Tasks;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Translation
{
    internal enum TranslationReloadScope
    {
        /// <summary>
        /// A pack-only change can keep the graph after clearing
        /// translations cached from the previous pack.
        /// </summary>
        Pack = 0,
        /// <summary>
        /// Changing the source map or bundle also invalidates the dialogue context.
        /// </summary>
        PackAndDialogue = 1,
    }

    // Serialize reloads and combine arrivals during a build into one follow-up.
    // The delegate handles its own failures.
    internal sealed class TranslationReloader
    {
        private readonly Func<TranslationReloadScope, string, Task<bool>> _run;
        private readonly object _lock = new();
        private TaskCompletionSource _running;
        private bool _hasPending;
        private bool _dialogueOwed;
        private TranslationReloadScope _pendingScope;
        private string _pendingReason;

        public TranslationReloader(Func<TranslationReloadScope, string, Task<bool>> run) =>
            _run = run ?? throw new ArgumentNullException(nameof(run));

        public bool IsRunning { get { lock (_lock) return _running != null; } }

        /// <summary>Completion includes any reloads queued behind this request.</summary>
        public Task RequestAsync(TranslationReloadScope scope, string reason)
        {
            TaskCompletionSource started;
            lock (_lock)
            {
                if (_running != null)
                {
                    if (scope == TranslationReloadScope.PackAndDialogue) _dialogueOwed = true;
                    // A pack-only request cannot narrow a pending dialogue rebuild.
                    _pendingScope = _hasPending && _pendingScope > scope ? _pendingScope : scope;
                    _pendingReason = reason;
                    _hasPending = true;
                    return _running.Task;
                }
                if (scope == TranslationReloadScope.PackAndDialogue) _dialogueOwed = true;
                started = _running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            _ = LoopAsync(scope, reason, started);
            return started.Task;
        }

        private async Task LoopAsync(TranslationReloadScope scope, string reason, TaskCompletionSource done)
        {
            while (true)
            {
                bool applied = false;
                // Carry an unapplied dialogue rebuild into the next request. Otherwise a pack reload could clear the restart
                // notice while leaving the old graph active.
                lock (_lock) if (_dialogueOwed) scope = TranslationReloadScope.PackAndDialogue;
                try { applied = await _run(scope, reason); }
                catch (Exception ex) { Logger.Log.Warn($"Translation reload ({reason}) failed: {ex.Message}"); }

                lock (_lock)
                {
                    if (applied && scope == TranslationReloadScope.PackAndDialogue) _dialogueOwed = false;
                    if (!_hasPending)
                    {
                        _running = null;
                        break;
                    }
                    scope = _pendingScope;
                    reason = _pendingReason;
                    _hasPending = false;
                }
            }
            done.SetResult();
        }
    }
}
