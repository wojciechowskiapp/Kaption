using System;
using System.Threading.Tasks;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Translation
{
    /// <summary>What a reload has to rebuild.</summary>
    internal enum TranslationReloadScope
    {
        /// <summary>The pack changed: a new dictionary and matcher. The dialogue graph is the same, so its context stays and only forgets the Polish lines it cached.</summary>
        Pack = 0,
        /// <summary>The TextMap or the gamedata bundle changed too: a new dialogue context as well.</summary>
        PackAndDialogue = 1,
    }

    /// <summary>
    /// Runs one reload at a time. A request that arrives while one runs is remembered and runs once after it, so
    /// several downloads that finish together make one rebuild, not one each. The work itself is the delegate: it
    /// reports whether it applied a new stack, and never throws past its own failure handling.
    /// </summary>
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

        /// <summary>Completes when the reload this request belongs to (and any that queued behind it) is done.</summary>
        public Task RequestAsync(TranslationReloadScope scope, string reason)
        {
            TaskCompletionSource started;
            lock (_lock)
            {
                if (_running != null)
                {
                    if (scope == TranslationReloadScope.PackAndDialogue) _dialogueOwed = true;
                    // The wider scope wins: a pack-only request must not shrink a pending dialogue rebuild.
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
                // A dialogue rebuild that was asked for and not applied (superseded, failed, left to a restart) is still
                // owed: the next run, whatever it was asked for, builds it. Else a later pack-only reload would reset the
                // old context's caches and settle the restart request while the old graph stays.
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
