using System;
using System.Collections.Generic;

namespace GI_Subtitles.Services.Translation
{
    /// <summary>
    /// Allow one repair per game per process for damage or a key mismatch.
    /// Surface repeated failures without looping.
    /// </summary>
    public sealed class GamedataRecoveryGate
    {
        private readonly HashSet<string> _attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly object _lock = new object();

        public bool TryBegin(string game, DialoguePrepareFailure failure)
        {
            if (failure is not (DialoguePrepareFailure.StaleMachineBoundFile or DialoguePrepareFailure.DamagedFile) || string.IsNullOrWhiteSpace(game))
                return false;

            lock (_lock)
            {
                return _attempted.Add(game.Trim());
            }
        }
    }
}
