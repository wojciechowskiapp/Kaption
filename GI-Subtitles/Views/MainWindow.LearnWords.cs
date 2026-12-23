using System;
using System.Windows;
using System.Windows.Media.Animation;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Rendering;
using GI_Subtitles.Services.Translation;

namespace GI_Subtitles.Views
{
    /// <summary>
    /// English words while playing: the pair beside the name ("Napisy i słówko"), the "Słówka" tag that says a line was
    /// read but has no word to teach ("Same słówka"), and the sample that shows where words go before anybody talks.
    /// </summary>
    public partial class MainWindow
    {
        internal const string WordSampleStartsKey = "Learn.SampleStarts";

        /// <summary>The mode the panel was last painted in.</summary>
        private LearnMode _learnMode;
        private bool _quietLearnLine;
        /// <summary>The pair chosen for the line on screen, also when the panel had no room for it.</summary>
        private string _linePair = "";
        /// <summary>"Same słówka": the line on screen and its word, "" when it has none.</summary>
        private (string Key, string Word) _wordLine;
        /// <summary>The ready box is the full sample sentence, not yet counted as seen.</summary>
        private bool _wordSampleUp;
        private readonly LineCounter _lineCounter = new();

        private static string WordsTag() => LocalizedString("Runtime_WordsTag", "Words");

        /// <summary>True when the mode is another one than the panel was last painted in.</summary>
        private bool SetLearnMode(LearnMode mode)
        {
            if (mode == _learnMode) return false;
            _learnMode = mode;
            // A tag and a pair take turns on every line: a panel that grew and shrank each time would flicker.
            SubtitleBackground.SmoothResize = mode != LearnMode.Words;
            return true;
        }

        /// <summary>One read of a finished line that looks half typed again must not blink its word away.</summary>
        private string WordOfTheLine(in ComposedSubtitle line, bool partial, string pair)
        {
            if (!line.Records) return pair;
            if (!partial || line.Key != _wordLine.Key) _wordLine = (line.Key, pair);
            return _wordLine.Word;
        }

        /// <summary>Puts the line's pair on the panel. True when the panel must be laid out again.</summary>
        private bool PaintPair(string pair, bool newLine, bool headerChanged)
        {
            bool newPair = pair != _linePair;
            bool leftOver = newLine && SubtitleBackground.WordPill.Visibility == Visibility.Visible;
            if (!newPair && !leftOver && (pair.Length == 0 || !newLine && !headerChanged)) return false;
            _linePair = pair;
            // The window, and the player's own limit on the text's width when there is one (0 = none).
            int limit = Config.Get("MaxOverlayWidth", SubtitleOverlayDefaults.MaxOverlayWidth);
            double room = Math.Min(limit > 0 ? limit : double.PositiveInfinity,
                ActualWidth > 0 ? ActualWidth - _overlayStyle.Padding.Left - _overlayStyle.Padding.Right : double.PositiveInfinity);
            if (SubtitleBackground.ShowPair(pair, lineIsUp: !newLine && _subtitleVisible, room) && newPair)
            {
                SubtitleBackground.WordPill.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0, 1, SubtitleCard.Fade(SubtitleOverlayDefaults.TextFadeInMs)));
                WordsWereSeen();
            }
            return true;
        }

        /// <summary>
        /// Clears the last line's pair and gives the ready box's text. With words on it is a sample of what
        /// comes: the whole sentence on the first starts, until a word has been seen, then a short "words are on".
        /// </summary>
        private string BeginReadyBox()
        {
            LearnWords words = data?.ActiveLearnWords;
            SetLearnMode(words?.Mode ?? LearnMode.Full);
            SubtitleBackground.HidePair();
            _readyBoxTimer.Stop();
            _wordSampleUp = words != null && Config.Get(WordSampleStartsKey, 0) < SubtitleOverlayDefaults.WordSampleStarts;
            _readyBoxTimer.Interval = TimeSpan.FromSeconds(words == null || _wordSampleUp
                ? SubtitleOverlayDefaults.ReadyBoxSeconds : SubtitleOverlayDefaults.WordsOnSeconds);
            if (words == null) return LocalizedString("Runtime_ReadyPlaceholder", "⇕  Kaption — ready. Drag me to reposition.");
            return _wordSampleUp
                ? LocalizedString("Runtime_WordsSample", "⇕  Words go here, like really → naprawdę. You can move this.")
                : LocalizedString("Runtime_WordsOn", "⇕  Words are on");
        }

        /// <summary>The sample counts from the moment the game is in front: only there does the player see it in its place.</summary>
        private void CountWordSample()
        {
            if (!_wordSampleUp) return;
            _wordSampleUp = false;
            Config.Set(WordSampleStartsKey, Config.Get(WordSampleStartsKey, 0) + 1);
        }

        private static void WordsWereSeen()
        {
            if (Config.Get(WordSampleStartsKey, 0) < SubtitleOverlayDefaults.WordSampleStarts)
                Config.Set(WordSampleStartsKey, SubtitleOverlayDefaults.WordSampleStarts);
        }
    }
}
