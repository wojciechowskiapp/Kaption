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
        // The soft backdrop outside an identified line can follow slowly.
        private const int MovingSceneEveryMs = 90, SceneEveryMs = 200, HiddenSceneEveryMs = 1000;
        private const int FastTickMs = 60, PatchLivesMs = 3 * FastTickMs; // one skipped capture and a late one

        private DialogueSpot _spot = NewSpot();
        private string _letterKey;
        private DialogueSize _letters;
        private DetectedTextResult _lineRead; // the read _spot took in last, and the line it was read as
        private string _lineReadAs;
        private string _shownEnglish;
        private bool _readInFirstArea = true;
        private bool _onGameLine;
        private (bool OnDialogue, int Vertical, int Horizontal, int AreaWidth, int AreaHeight) _onGameLinePad;
        private (string English, string Text, OverlayStyle Style, double Row, double Own, double Widest) _wrappedFor; // the line whose words are placed already
        private (double Size, double Width) _wrap;
        private Rect? _fitPlace; // the card in the stationary window, in DIPs
        private readonly byte[] _scene = new byte[SceneBackdrop.Bytes];
        private long _sceneReadAt;
        private bool _sceneMoves;
        private ScenePatch _patch;
        private long _patchAt;
        private System.Windows.Threading.DispatcherTimer _expirePatch;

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
            _expirePatch?.Stop();
            _patch = null;
            SubtitleBackground.SetBody(null, 1);
            _lineRead = null;
            _shownEnglish = null;
            _letters?.Finish(_spot.FinishedRowHeight);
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
            string previous = _spot.English;
            double finished = _spot.FinishedRowHeight;
            bool moved = _spot.Take(read, _shownEnglish, Convert.ToInt32(notify.Region[2]));
            if (_spot.English != previous) SizeForNextLine(finished);
            if (_fitPlace != null && _spot.Known) SubtitleBackground.SetBody(_spot, PanelScale);
            return moved;
        }

        private void SizeForNextLine(double previous)
        {
            string game = AreaProfile().GameId;
            var client = _areaMode == DialogueAreaMode.Exact ? null : _areaClient;
            var frame = client ?? (PanelScreen()?.Screen ?? Core.Monitors.Screen.PrimaryScreen).Bounds;
            string key = $"Overlay.DialogueRow.{game}.{frame.Width}x{frame.Height}.{notify.Region[2]}x{notify.Region[3]}";
            if (key != _letterKey)
            {
                _letterKey = key;
                double share = GameRegistry.Current.Find(game)?.Desktop?.Dialogue?.RowHeight ?? 0;
                double initial = DialogueAreaPlacement.Band(frame).Height * (share > 0 ? share : .035);
                // Only the screen is known. The picture on it can be smaller, such as a video in a browser.
                if (client == null && _spot.Known && _spot.RowHeight < initial * .85) initial = _spot.RowHeight;
                double saved = Config.Get(key, initial);
                _letters = new(saved >= initial / 2 && saved <= initial * 2 ? saved : initial);
                return;
            }
            _letters.Finish(previous);
            if (_letters.StartLine(_spot.FinishedRowHeight)) Config.SetDeferred(key, _letters.RowHeight);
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

        private const double StageSide = 100;

        // A layered window moves before WPF paints its new content. Keep its origin and size independent of the line.
        private Rect DialogueStage(SubtitleLayoutParams p)
        {
            double top = p.CaptureRegion[1] / p.Scale - SubtitleCard.ShadeY;
            double height = Math.Min(p.ScreenBounds.Bottom - top, p.CaptureRegion[3] / p.Scale + p.ScreenBounds.Height * .15);
            return new Rect(p.CaptureRegion[0] / p.Scale - StageSide, top, Width, Math.Max(1, height));
        }

        private Rect? FitToGameLine(Rect panelPixels, SubtitleLayoutParams p)
        {
            TakeGameLine();
            if (_learnMode == LearnMode.Words || !_spot.Known || !_readInFirstArea || _placeholderActive || string.IsNullOrEmpty(p.Text)) return null;

            double scale = p.Scale;
            double row = _spot.RowHeight / scale, first = (p.CaptureRegion[1] + _spot.FirstRow) / scale;
            var line = GameLine(p.CaptureRegion, scale);
            if (!panelPixels.IsEmpty)
            {
                var panel = new Rect(panelPixels.X / scale, panelPixels.Y / scale, panelPixels.Width / scale, panelPixels.Height / scale);
                _onGameLine |= DialogueFit.LiesOn(panel, line, row);
            }
            if (!_onGameLine && !TakesGameLine) return null;

            var stage = DialogueStage(p);
            var inner = _overlayStyle.Padding;
            double sides = inner.Left + inner.Right;
            p.Header = SubtitleBackground.WordText.Text;
            double room = p.CaptureRegion[2] / scale * DialogueFit.WidestShare;
            if (_spot.NameBeside) room -= _spot.Left / scale + sides;
            double widest = Math.Max(1, Math.Min(Width - sides, room));
            double letterRow = _letters.RowHeight / scale;
            var asked = (_shownEnglish, p.Text, _overlayStyle, letterRow, p.FontSize, widest);
            if (asked != _wrappedFor)
            {
                _wrap = DialogueFit.Choose(line.Width, _spot.Rows, letterRow, p.FontSize, widest, (s, w) => MeasurePanelAt(s, w, p));
                _wrappedFor = asked;
            }
            SubtitleBackground.SetTextSize(_wrap.Size);
            SubtitleText.MaxTextWidth = HeaderText.MaxTextWidth = _wrap.Width;
            double letters = SubtitleBackground.LineHeight(p.PixelsPerDip);
            double ceiling = (p.CaptureRegion[1] + _spot.Ceiling) / scale;
            double top = Math.Max(ceiling, (p.CaptureRegion[1] + _spot.Top) / scale);
            double textTop = first - Math.Min(letters / 2, row * .4);
            SubtitleBackground.StandInTheGamesLine(textTop - top, top - ceiling, _spot.NameBeside);
            SubtitleBackground.GrowsUpward = false;
            SubtitleBackground.MinWidth = Math.Min(Width, line.Width + sides);
            SubtitleBackground.MinHeight = Math.Max(0, Math.Min(line.Bottom + 4, p.ScreenBounds.Bottom) - top);
            var size = SubtitleBackground.MeasureNow(Width);
            double left = _spot.NameBeside ? line.Left : line.Left + (line.Width - size.Width) / 2;
            if (top + size.Height > stage.Bottom) Services.Diagnostics.RunStats.Default.LineClipped(p.Text);
            _spot.RememberExtent((left + size.Width) * scale - p.CaptureRegion[0], (top + size.Height) * scale - p.CaptureRegion[1]);
            _fitPlace = new Rect(left - stage.Left, top - stage.Top, size.Width, size.Height);
            SubtitleBackground.HorizontalAlignment = HorizontalAlignment.Left;
            SubtitleBackground.VerticalAlignment = VerticalAlignment.Top;
            SubtitleBackground.RenderTransform = new System.Windows.Media.TranslateTransform(left - stage.Left, top - stage.Top);
            SubtitleBackground.SceneFrame = new Rect(p.CaptureRegion[0] / scale - left, p.CaptureRegion[1] / scale - top,
                p.CaptureRegion[2] / scale, p.CaptureRegion[3] / scale);
            SubtitleBackground.SetBody(_spot, scale);
            return stage;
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
            if (!HasConfiguredRegion()) return false;
            var area = notify.Region.Take(4).Select(v => Convert.ToInt32(v)).ToArray();
            double scale = PanelScale;
            var size = SubtitleBackground.MeasureNow(Width);
            var panel = _fitPlace ?? new Rect((Width - size.Width) / 2, (Height - size.Height) / 2, size.Width, size.Height);
            panel.Offset(Left, Top);
            return _spot.Known && _readInFirstArea
                ? DialogueFit.LiesOn(panel, GameLine(area, scale), _spot.RowHeight / scale)
                : panel.IntersectsWith(new Rect(area[0] / scale, area[1] / scale, area[2] / scale, area[3] / scale));
        }

        private void FollowLetters(Mat frame, long capturedAt)
        {
            // With fast reads the next capture still fits the lifetime of this patch. Never skip a new row or a late tick.
            if (SubtitleBackground.ShowingPatch && !_spot.Typing && OCRTimer.Interval.TotalMilliseconds <= FastTickMs &&
                capturedAt - _patchAt <= FastTickMs + 5) return;
            _patch ??= new ScenePatch();
            bool changed = _patch.Read(frame, _spot);
            if (_sceneReadAt == 0 || _patch.Picture == null && changed)
            {
                SceneBackdrop.Read(frame, new(0, 0, frame.Width, frame.Height), _spot.RowHeight / 6, .1, _scene);
                SubtitleBackground.ShowScene(_scene);
                _sceneReadAt = capturedAt;
            }
            _expirePatch?.Stop();
            long remaining = PatchLivesMs - (Environment.TickCount64 - capturedAt);
            if (_patch.Picture == null || remaining <= 0)
            {
                SubtitleBackground.ShowPatch(null);
                return;
            }
            _patchAt = capturedAt;
            SubtitleBackground.ShowPatch(_patch);
            // A capture can be late or belong to the second area. Do not retain an old camera position.
            if (_expirePatch == null)
            {
                _expirePatch = new(System.Windows.Threading.DispatcherPriority.Render);
                _expirePatch.Tick += (_, _) =>
                {
                    _expirePatch.Stop();
                    SubtitleBackground.ShowPatch(null);
                };
            }
            _expirePatch.Interval = TimeSpan.FromMilliseconds(remaining);
            _expirePatch.Start();
        }

        // Only a frame without the panel in it shows what is behind the panel. A hidden panel keeps up slowly, so the next line does not
        // come up in the colours of an old scene.
        private void FollowScene(Mat frame, string[] region, long capturedAt)
        {
            long now = Environment.TickCount64;
            if (!SubtitleBackground.CoversGameText || PresentationSource.FromVisual(this) == null) return;
            if (!PanelProvenOutOfReads)
            {
                SubtitleBackground.ShowPatch(null);
                return;
            }
            bool visible = _subtitleVisible && ShowText;
            if (_fitPlace != null && visible && OCRTimer.Interval.TotalMilliseconds <= 120)
            {
                if (region == notify.Region) FollowLetters(frame, capturedAt);
                return;
            }
            if (now - _sceneReadAt < (!visible ? HiddenSceneEveryMs : _sceneMoves ? MovingSceneEveryMs : SceneEveryMs)) return;
            var sample = new System.Drawing.Rectangle(0, 0, frame.Cols, frame.Rows);
            double scale = PanelScale;
            if (_fitPlace != null)
            {
                if (region != notify.Region) return;
            }
            else
            {
                var area = PanelScreenArea(this, SubtitleBackground);
                area.Offset(-Convert.ToInt32(region[0]), -Convert.ToInt32(region[1]));
                if (!area.IntersectsWith(sample)) return;
                sample = SubtitleBackground.SceneArea(area, scale);
            }
            _sceneReadAt = now;
            SceneBackdrop.Read(frame, sample, _spot.Known ? _spot.RowHeight / 6 : 5 * scale, SubtitleBackground.BrightestScene, _scene);
            _sceneMoves = SubtitleBackground.ShowScene(_scene);
        }
    }
}
