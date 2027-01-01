using System;

namespace GI_Subtitles.Services.Capture
{
    /// <summary>
    /// Skip masking only for the reader and setup that passed the check.
    /// A restart or settings change invalidates it.
    /// </summary>
    public sealed class OverlayReadProof
    {
        /// <summary>Nothing is read under the panel until the answer, so an unclear check is repeated soon and not for long.</summary>
        public const int RetryMs = 1_000, Tries = 3, OwnLineLimit = 2, SlowRestMs = 60_000;

        private object _reader;
        private long _epoch;
        /// <summary>Moves whenever a proof is taken away: a check that began before that is void.</summary>
        private long _generation;
        private bool _tripped;
        private int _ownLines;
        private long _slowAt = long.MinValue / 2, _slowBefore = long.MinValue / 2;

        public OverlayReadState State { get; private set; } = OverlayReadState.Unknown;
        public bool Wanted { get; private set; }
        /// <summary>long.MaxValue means no check is scheduled.</summary>
        public long DueAtMs { get; private set; } = long.MaxValue;
        public int ChecksWithoutProof { get; private set; }
        public bool FirstSinceStart { get; private set; }
        public bool Undecided => !_tripped && State == OverlayReadState.Unknown && ChecksWithoutProof < Tries;

        public bool SettingsSay(bool wanted, long nowMs)
        {
            if (wanted == Wanted) return false;
            Wanted = wanted;
            _slowBefore = _slowAt = long.MinValue / 2;
            AskAgain(nowMs);
            return true;
        }

        public void Forget(long nowMs)
        {
            _reader = null;
            _generation++;
            if (_tripped) return;
            State = OverlayReadState.Unknown;
            ChecksWithoutProof = 0;
            DueAtMs = Wanted ? nowMs : long.MaxValue;
        }

        public void TranslationStarted(long nowMs)
        {
            if (!Wanted) return;
            _slowBefore = _slowAt = long.MinValue / 2;
            AskAgain(nowMs);
            FirstSinceStart = true;
        }

        /// <summary>A new start and a panel put somewhere else get a fresh answer, whatever the last one was.</summary>
        public void AskAgain(long nowMs)
        {
            _tripped = false;
            _ownLines = 0;
            Forget(nowMs);
        }

        /// <summary>A game that loads a scene can hold up one picture for a moment. True when a new reader may be tried, twice a minute at most.</summary>
        public bool TryAfterSlowReader(long nowMs)
        {
            if (!Wanted || nowMs - _slowBefore <= SlowRestMs) return false;
            (_slowBefore, _slowAt) = (_slowAt, nowMs);
            AskAgain(nowMs);
            return true;
        }

        public bool Due(long nowMs) => Wanted && nowMs >= DueAtMs;

        public long Begin()
        {
            DueAtMs = long.MaxValue;
            return _generation;
        }

        public bool End(long ticket, OverlayReadState state, object reader, long epoch, long nowMs)
        {
            if (ticket != _generation || !Wanted) return false;
            FirstSinceStart = false;
            State = state;
            switch (state)
            {
                case OverlayReadState.OutOfFrame:
                    ChecksWithoutProof = 0;
                    _reader = reader;
                    _epoch = epoch;
                    break;
                case OverlayReadState.InFrame:
                    // Repeated checks would stall capture.
                    // Wait for a restart, a reader change or the panel put down again.
                    break;
                default:
                    if (++ChecksWithoutProof < Tries) DueAtMs = nowMs + RetryMs;
                    break;
            }
            return true;
        }

        public bool Holds(object reader, long epoch) =>
            State == OverlayReadState.OutOfFrame && reader != null && ReferenceEquals(reader, _reader) && epoch == _epoch;

        /// <summary>
        /// The reader returned the app's own subtitle. The first time can be a coincidence, so the overlay is checked again at once.
        /// The second time in a run overrides the check until the next start or until the panel is put down again. True when that happened.
        /// </summary>
        public bool OwnLineRead(long nowMs)
        {
            if (++_ownLines >= OwnLineLimit) Refuse();
            else Forget(nowMs);
            return _tripped;
        }

        internal void Refuse(bool unavailable = false)
        {
            _tripped = true;
            State = unavailable ? OverlayReadState.Unknown : OverlayReadState.InFrame;
            _reader = null;
            _generation++;
            DueAtMs = long.MaxValue;
        }
    }
}
