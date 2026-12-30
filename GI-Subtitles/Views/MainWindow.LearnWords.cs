using System;
using System.Windows;
using System.Windows.Media.Animation;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Rendering;
using GI_Subtitles.Services.Translation;

namespace GI_Subtitles.Views
{
    public partial class MainWindow
    {
        internal const string WordSampleStartsKey = "Learn.SampleStarts";

        private LearnMode _learnMode;
        private bool _quietLearnLine;
        // Keep the selected pair even when the panel has no room for it.
        private string _linePair = "";
        private (string Key, string Word) _wordLine;
        private bool _wordSampleUp;
        private readonly LineCounter _lineCounter = new();

        private static string WordsTag() => LocalizedString("Runtime_WordsTag", "Words");

        private bool SetLearnMode(LearnMode mode)
        {
            if (mode == _learnMode) return false;
            _learnMode = mode;
            // A tag and a pair take turns on every line: a panel that grew
            // and shrank each time would flicker.
            SubtitleBackground.SmoothResize = mode != LearnMode.Words;
            return true;
        }

        // A partial reread must not hide a word already shown for the complete line.
        private string WordOfTheLine(in ComposedSubtitle line, bool partial, string pair)
        {
            if (!line.Records) return pair;
            if (!partial || line.Key != _wordLine.Key) _wordLine = (line.Key, pair);
            return _wordLine.Word;
        }

        private bool PaintPair(string pair, bool newLine, bool headerChanged)
        {
            bool newPair = pair != _linePair;
            bool leftOver = newLine && SubtitleBackground.WordPill.Visibility == Visibility.Visible;
            if (!newPair && !leftOver && (pair.Length == 0 || !newLine && !headerChanged)) return false;
            _linePair = pair;
            // A width limit of zero means unrestricted.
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

        // Show a sample until the first word has been seen, then use a shorter reminder.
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

        // Start counting sample time only once the player can see it over the game.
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
