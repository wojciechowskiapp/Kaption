using System;
using System.Drawing;
using System.Linq;
using System.Windows;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Models;
using GI_Subtitles.Services.Capture;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Rendering;
using GI_Subtitles.Services.Translation;
using OpenCvSharp;
using Rect = System.Windows.Rect;

namespace GI_Subtitles.Views
{
    // The panel in the game's own line: it takes that line's place until the player moves it, and keeps still from line to line.
    public partial class MainWindow
    {
        // While the scene behind the panel changes, its colours follow it eight times a second.
        private const int MovingSceneEveryMs = 90, SceneEveryMs = 200, HiddenSceneEveryMs = 1000;

        private DialogueSpot _spot = NewSpot();
        private DetectedTextResult _lineRead; // the read _spot took in last, and the line it was read as
        private string _lineReadAs;
        private string _shownEnglish;
        private bool _readInFirstArea = true;
        private bool _onGameLine;
        private (bool OnDialogue, int Vertical, int Horizontal, int AreaWidth, int AreaHeight) _onGameLinePad;
        private (string English, string Text, OverlayStyle Style, double Row, double Own, double Widest) _wrappedFor; // the line whose words are placed already
        private (double Size, double Width, int Rows) _wrap;
        private Vector? _fitPlace; // the window's corner from the read area's corner, in DIPs
        private readonly byte[] _scene = new byte[SceneBackdrop.Bytes];
        private long _sceneReadAt;
        private bool _sceneMoves;

        /// <summary>The player keeps the translation on the dialogue, and nothing says that this PC cannot. Otherwise it stays in the player's own place.</summary>
        private bool TakesGameLine => _overlayStyle.OnDialogue && WhyNotOnText == OnTextRefusal.None;

        private static DialogueSpot NewSpot()
        {
            string game = Config.Get("Game", "Genshin");
            return new()
            {
                Placeholders = GameRegistry.PrintedNames(game).Select(p => p.Token).ToArray(),
                NameBeside = GameRegionProfile.Get(game).UsesInlineSpeakerClassifier,
            };
        }

        private void ForgetGameLine()
        {
            _lineRead = null;
            _shownEnglish = null;
            _spot = NewSpot();
            _wrappedFor = default;
            _fitPlace = null;
        }

        /// <summary>Takes in the newest read of the line on screen. True when that changes the place or the size of the panel.</summary>
        private bool TakeGameLine()
        {
            if (_lastDetectedText is not { } read || !_readInFirstArea || string.IsNullOrEmpty(_shownEnglish)) return false;
            if (ReferenceEquals(read, _lineRead) && _shownEnglish == _lineReadAs) return false;
            (_lineRead, _lineReadAs) = (read, _shownEnglish);
            return _spot.Take(read, _shownEnglish, Convert.ToInt32(notify.Region[2]));
        }

        private void FollowGameLine()
        {
            if ((SubtitleBackground.CoversGameText || TakesGameLine) && TakeGameLine()) UpdateWindowHeightAndTopNow();
        }

        /// <summary>The panel took the game's line over earlier and has not been moved since. A translation too short to reach that line stays on it too.</summary>
        private bool StillOnGameLine(SubtitleLayoutParams p)
        {
            var pad = (_overlayStyle.OnDialogue, p.PadVertical, p.PadHorizontal, p.CaptureRegion[2], p.CaptureRegion[3]);
            if (pad != _onGameLinePad) (_onGameLine, _onGameLinePad) = (false, pad);
            return _onGameLine || TakesGameLine;
        }

        /// <summary>Lays the panel over the game's line. Null when the player put it beside that line, or when none was read yet.</summary>
        private (double Left, double Top, double Height, bool Clipped)? FitToGameLine(Rect panelPixels, SubtitleLayoutParams p)
        {
            TakeGameLine();
            // A word pair stands in for no line: the player reads the English one.
            if (_learnMode == LearnMode.Words || !_spot.Known || !_readInFirstArea || _placeholderActive || string.IsNullOrEmpty(p.Text)) return null;

            double scale = p.Scale;
            double X(double inArea) => (p.CaptureRegion[0] + inArea) / scale;
            double Y(double inArea) => (p.CaptureRegion[1] + inArea) / scale;
            double row = _spot.RowHeight / scale, first = Y(_spot.FirstRow), centre = X(_spot.Centre);
            var line = GameLine(p.CaptureRegion, scale);
            var panel = new Rect(panelPixels.X / scale, panelPixels.Y / scale, panelPixels.Width / scale, panelPixels.Height / scale);
            _onGameLine |= DialogueFit.LiesOn(panel, line, row);
            if (!_onGameLine && !TakesGameLine) return null;

            var inner = _overlayStyle.Padding;
            double sides = inner.Left + inner.Right;
            p.Header = SubtitleBackground.WordText.Text;
            // The game types on and its line grows, but the words of the translation stay where they are.
            double room = p.CaptureRegion[2] / scale * DialogueFit.WidestShare;
            if (_spot.NameBeside) room = X(0) + room - line.Left - sides;
            double widest = Math.Min(Width - sides, room);
            var asked = (_shownEnglish, p.Text, _overlayStyle, row, p.FontSize, widest);
            if (asked != _wrappedFor)
            {
                var (size, width) = DialogueFit.Choose(line.Width, _spot.Rows, row, p.FontSize, widest, (s, w) => MeasurePanelAt(s, w, p));
                _wrap = (size, width, _spot.Rows);
                _wrappedFor = _spot.English == _shownEnglish ? asked : default; // until this line is read, the place is the last one's
            }
            (p.FontSize, p.MaxWidth, int rows) = _wrap;
            p.MaxHeight = 0;
            p.RoomForPanel = p.ScreenBounds.Bottom - line.Top;
            p.PreferredMaxLines = Math.Max(p.PreferredMaxLines, rows + 1);
            var layout = _layoutEngine.CalculateLayout(p);
            SubtitleBackground.SetTextSize(layout.EffectiveFontSize);
            SubtitleText.MaxTextWidth = HeaderText.MaxTextWidth = layout.EffectiveMaxTextWidth;
            double letters = SubtitleBackground.LineHeight(p.PixelsPerDip);

            // The first row stands on the game's first row. Upwards the panel ends before the speaker's name.
            double ceiling = Y(_spot.Ceiling), top = Math.Max(ceiling + 1, Math.Min(first - Math.Max(row, letters) / 2 - 3, Y(_spot.Top)));
            SubtitleBackground.StandInTheGamesLine(Math.Max(0, first - letters / 2 - top), top - ceiling, _spot.NameBeside);
            SubtitleBackground.MinWidth = line.Width + sides;
            // At the end of the screen the panel gets lower. It must not move up over the name.
            SubtitleBackground.MinHeight = Math.Min(line.Bottom + 4, p.ScreenBounds.Bottom - OverlayStyle.WindowMargin) - top;
            double margins = 2 * OverlayStyle.WindowMargin;
            var measured = SubtitleBackground.MeasureNow(Width);
            double height = Math.Max(Math.Min(measured.Height + margins, layout.Height), SubtitleBackground.MinHeight + margins);
            // A name before the line stays visible: the panel starts where the line starts, however long the translation is.
            if (_spot.NameBeside) centre = line.Left + measured.Width / 2;
            SubtitleBackground.GrowsUpward = false;
            return (centre - Width / 2, top - OverlayStyle.WindowMargin, height, layout.TextClipped);
        }

        private Rect GameLine(int[] area, double scale)
        {
            double row = _spot.RowHeight / scale, top = (area[1] + _spot.FirstRow) / scale - row / 2;
            var (left, right) = _spot.NameBeside ? (_spot.Left, _spot.Right) : (_spot.Centre - _spot.Half, _spot.Centre + _spot.Half);
            return new Rect((area[0] + left) / scale, top, (right - left) / scale, (area[1] + _spot.Bottom) / scale - top);
        }

        /// <summary>The panel was dropped on the game's line, or in the read area while no line is known yet.</summary>
        private bool DroppedOnTheDialogue()
        {
            if (_showInRecordings || !HasConfiguredRegion()) return false;
            var area = notify.Region.Take(4).Select(v => Convert.ToInt32(v)).ToArray();
            double scale = PanelScale;
            var size = SubtitleBackground.MeasureNow(Width);
            var panel = new Rect(Left + (Width - size.Width) / 2, Top + (Height - size.Height) / 2, size.Width, size.Height);
            return _spot.Known && _readInFirstArea
                ? DialogueFit.LiesOn(panel, GameLine(area, scale), _spot.RowHeight / scale)
                : panel.IntersectsWith(new Rect(area[0] / scale, area[1] / scale, area[2] / scale, area[3] / scale));
        }

        // Only a frame without the panel in it shows what is behind the panel. A hidden panel keeps up slowly, so the next line does not
        // come up in the colours of an old scene.
        private void FollowScene(Mat frame, string[] region)
        {
            long now = Environment.TickCount64;
            if (!SubtitleBackground.CoversGameText || !PanelProvenOutOfReads || PresentationSource.FromVisual(this) == null
                || now - _sceneReadAt < (!_subtitleVisible || !ShowText ? HiddenSceneEveryMs : _sceneMoves ? MovingSceneEveryMs : SceneEveryMs)) return;
            var area = PanelScreenArea(this, SubtitleBackground);
            area.Offset(-Convert.ToInt32(region[0]), -Convert.ToInt32(region[1]));
            if (!area.IntersectsWith(new System.Drawing.Rectangle(0, 0, frame.Cols, frame.Rows))) return; // the other read area
            _sceneReadAt = now;
            double scale = PanelScale;
            SceneBackdrop.Read(frame, SubtitleBackground.SceneArea(area, scale), _spot.Known ? _spot.RowHeight / 6 : 5 * scale, SubtitleBackground.BrightestScene, _scene);
            _sceneMoves = SubtitleBackground.ShowScene(_scene);
        }
    }
}
