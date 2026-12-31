using GI_Subtitles.Services.Detection;

namespace GI_Subtitles.Services.OCR
{
    /// <summary>
    /// Which of the two dialogue areas is read. Only profiles from older versions have a second one.
    /// While the first is blank the second gets one look every few seconds, so two blank areas do not keep the reader busy.
    /// </summary>
    internal sealed class DialogueAreaTurn
    {
        private const int EmptyReadsToSwitch = 5;
        internal const long LookAgainMs = 5000, LookAtNewTextMs = 1500;
        private const long GlanceMs = 500;

        private int _empty;
        private bool _looked, _probingFirst;
        private long _backAt;
        private long _glancedAt;
        private int _fewestLit = int.MaxValue;
        private bool _newText;
        private bool _unknownText;
        private long? _unknownSince;

        public bool Second { get; private set; }

        /// <summary>True when the other area is read from now on. Asked on every capture, because a still picture is not read again.</summary>
        public bool Switch(long nowMs)
        {
            bool lookAgain = (Second || _looked) && nowMs - _backAt >= (Second || _newText ? LookAtNewTextMs : LookAgainMs);
            // A line still being typed changes sooner than this. A menu's words stay, and are not read again.
            if (_unknownText && !_looked) lookAgain |= nowMs - (_unknownSince ??= nowMs) >= LookAtNewTextMs;
            if (_empty < EmptyReadsToSwitch && !lookAgain) return false;
            (_unknownText, _unknownSince) = (false, null);
            _empty = 0;
            // After a matched line, one empty probe of the first frame is enough to return to the second.
            _probingFirst = Second && !_looked;
            Second = !Second;
            _backAt = nowMs;
            _glancedAt = 0;
            _fewestLit = int.MaxValue;
            _newText = false;
            return true;
        }

        /// <summary>
        /// While both areas are blank, a picture of the second one is taken without reading it:
        /// a short line there would be gone before the clock asks.
        /// </summary>
        public bool WantsGlance(long nowMs) => _looked && !Second && nowMs - _glancedAt >= GlanceMs;

        public void Glanced(long nowMs, int litPixels, int pixels)
        {
            _glancedAt = nowMs;
            _newText = BinaryFrameMetrics.NormalizedChangeRatio(litPixels - _fewestLit, litPixels, _fewestLit, pixels) > OcrTriggerGate.DefaultChangeThreshold;
            _fewestLit = System.Math.Min(_fewestLit, litPixels);
        }

        /// <param name="settled">The picture stays blank after the retries, so nothing reads it again until it changes.</param>
        public void ReadNothing(bool settled)
        {
            _empty++;
            if ((!settled && !_probingFirst) || (_looked && !Second)) return;
            _looked = true;
            _empty = EmptyReadsToSwitch;
        }

        public void ReadText(ReadOutcome outcome)
        {
            if (outcome != ReadOutcome.Matched)
            {
                bool settled = Second || _probingFirst;
                (_unknownText, _unknownSince) = (!settled, null);
                ReadNothing(settled);
                return;
            }
            ResetEvidence();
        }

        private void ResetEvidence()
        {
            _probingFirst = false;
            (_unknownText, _unknownSince) = (false, null);
            _empty = 0;
            _looked = false;
        }

        public void Reset()
        {
            ResetEvidence();
            Second = false;
        }
    }
}
