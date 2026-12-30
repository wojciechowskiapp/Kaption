using System.Threading;
using GI_Subtitles.Services.Translation;
using OpenCvSharp;

namespace GI_Subtitles.Services.Detection
{
    public enum ReadOutcome
    {
        NoText,
        Ignored,
        /// <summary>A pack hit on a map or menu still confirms the game's language.</summary>
        PackHit,
        Matched,
        Unmatched,
    }

    public readonly record struct SessionEvidenceSnapshot(
        int DialogueReads, int MatchedReads, int BlackFrames, int PackHits, int UnmatchedRun,
        double InFrontSeconds, double BlackSeconds, bool SawPicture, double PictureSeconds = 0, int TextReads = 0);

    /// <summary>
    /// Use atomic counters so the Start card can sample the
    /// capture path without allocations or logging.
    /// </summary>
    public sealed class SessionEvidence
    {
        /// <summary>
        /// Exclude sleep and time spent in other windows from foreground duration.
        /// </summary>
        public const long MaxFrameGapMs = 2000;

        private const long NoFrame = long.MinValue;

        private int _dialogueReads, _matchedReads, _blackFrames, _packHits, _unmatchedRun, _sawPicture, _textReads;
        private long _lastFrameMs = NoFrame, _inFrontMs, _blackRunMs, _pictureRunMs;
        private string _lastUnmatched;

        /// <summary>Evidence from another region or run does not apply.</summary>
        public void Reset()
        {
            Interlocked.Exchange(ref _dialogueReads, 0);
            Interlocked.Exchange(ref _matchedReads, 0);
            Interlocked.Exchange(ref _blackFrames, 0);
            Interlocked.Exchange(ref _packHits, 0);
            Interlocked.Exchange(ref _unmatchedRun, 0);
            Interlocked.Exchange(ref _sawPicture, 0);
            Interlocked.Exchange(ref _textReads, 0);
            Interlocked.Exchange(ref _lastFrameMs, NoFrame);
            Interlocked.Exchange(ref _inFrontMs, 0);
            Interlocked.Exchange(ref _blackRunMs, 0);
            Interlocked.Exchange(ref _pictureRunMs, 0);
            Volatile.Write(ref _lastUnmatched, null);
        }

        /// <summary>Use Environment.TickCount64 milliseconds for foreground frames.</summary>
        public void OnGameFrame(bool black, long nowMs)
        {
            long previous = Interlocked.Exchange(ref _lastFrameMs, nowMs);
            long elapsed = previous == NoFrame ? 0 : nowMs - previous;
            if (elapsed < 0 || elapsed > MaxFrameGapMs)
            {
                elapsed = 0;
                Interlocked.Exchange(ref _blackRunMs, 0);
                Interlocked.Exchange(ref _pictureRunMs, 0);
            }
            if (elapsed > 0) Interlocked.Add(ref _inFrontMs, elapsed);
            if (black)
            {
                Interlocked.Increment(ref _blackFrames);
                if (elapsed > 0) Interlocked.Add(ref _blackRunMs, elapsed);
                Interlocked.Exchange(ref _pictureRunMs, 0);
            }
            else
            {
                Volatile.Write(ref _sawPicture, 1);
                if (elapsed > 0) Interlocked.Add(ref _pictureRunMs, elapsed);
                Interlocked.Exchange(ref _blackRunMs, 0);
            }
        }

        /// <summary>Retain the text reference to count a repeated miss only once.</summary>
        public void OnRead(ReadOutcome outcome, string text)
        {
            // Even a HUD number rules out a black frame.
            if (outcome != ReadOutcome.NoText) Interlocked.Increment(ref _textReads);
            switch (outcome)
            {
                case ReadOutcome.Matched:
                    Interlocked.Increment(ref _dialogueReads);
                    Interlocked.Increment(ref _matchedReads);
                    Interlocked.Exchange(ref _unmatchedRun, 0);
                    Volatile.Write(ref _lastUnmatched, null);
                    break;
                case ReadOutcome.PackHit:
                    Interlocked.Increment(ref _packHits);
                    Interlocked.Exchange(ref _unmatchedRun, 0);
                    Volatile.Write(ref _lastUnmatched, null);
                    break;
                case ReadOutcome.Unmatched:
                    if (string.Equals(text, Volatile.Read(ref _lastUnmatched), System.StringComparison.Ordinal)) break;
                    Volatile.Write(ref _lastUnmatched, text);
                    Interlocked.Increment(ref _dialogueReads);
                    Interlocked.Increment(ref _unmatchedRun);
                    break;
            }
        }

        public int MatchedReads => Volatile.Read(ref _matchedReads);

        public SessionEvidenceSnapshot Snapshot() => new(
            Volatile.Read(ref _dialogueReads), Volatile.Read(ref _matchedReads), Volatile.Read(ref _blackFrames),
            Volatile.Read(ref _packHits), Volatile.Read(ref _unmatchedRun),
            Interlocked.Read(ref _inFrontMs) / 1000.0, Interlocked.Read(ref _blackRunMs) / 1000.0,
            Volatile.Read(ref _sawPicture) != 0, Interlocked.Read(ref _pictureRunMs) / 1000.0, Volatile.Read(ref _textReads));

        /// <summary>
        /// Only speech with a speaker can indicate a missing translation.
        /// Ignore labels and already-counted cached misses.
        /// </summary>
        public static ReadOutcome Classify(string text, string speaker, in SubtitleResolution resolution, bool gameUi)
        {
            if (string.IsNullOrEmpty(text) || text.Length < 2) return ReadOutcome.NoText;
            if (resolution.HasContent) return ReadOutcome.Matched;
            if (resolution.Source == ResolutionSource.NotDialogue) return ReadOutcome.PackHit;
            if (gameUi || resolution.Source is not (ResolutionSource.Matcher or ResolutionSource.MatcherHeaderSeparated))
                return ReadOutcome.Ignored;
            return !string.IsNullOrWhiteSpace(speaker) && SubtitleResolver.ReadsAsSpeech(text)
                ? ReadOutcome.Unmatched : ReadOutcome.Ignored;
        }

        /// <summary>
        /// A narrator or cropped name can explain missing speakers.
        /// Count these for reports only.
        /// </summary>
        public static bool IsUnnamedMiss(string text, string speaker, in SubtitleResolution resolution, bool gameUi) =>
            string.IsNullOrWhiteSpace(speaker) && Classify(text, "?", resolution, gameUi) == ReadOutcome.Unmatched;
    }

    /// <summary>Exclusive full screen or blocked capture can return a black frame.</summary>
    public static class FrameBlackness
    {
        public const int SampleRows = 8, SampleColumns = 32;
        /// <summary>Blocked captures are zero. Allow a small margin for dithering.</summary>
        public const byte BlackLevel = 8;

        public static unsafe bool IsBlack(Mat frame)
        {
            if (frame == null || frame.Empty()) return true;
            int channels = frame.Channels();
            if (frame.Depth() != MatType.CV_8U) return false;
            int rows = frame.Rows, cols = frame.Cols;
            int colour = channels < 3 ? channels : 3;   // BGRA: alpha is not picture
            long step = frame.Step();
            byte* data = frame.DataPointer;
            int rowStride = rows / SampleRows > 0 ? rows / SampleRows : 1;
            int colStride = cols / SampleColumns > 0 ? cols / SampleColumns : 1;
            for (int y = rowStride / 2; y < rows; y += rowStride)
            {
                byte* row = data + y * step;
                for (int x = colStride / 2; x < cols; x += colStride)
                {
                    byte* pixel = row + (long)x * channels;
                    for (int c = 0; c < colour; c++)
                        if (pixel[c] > BlackLevel) return false;
                }
            }
            return true;
        }
    }
}
