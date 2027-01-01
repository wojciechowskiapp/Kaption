using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Answers;
using GI_Subtitles.Services.Capture;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Translation;
using OpenCvSharp;
using PaddleOCRSharp;

namespace GI_Subtitles.Views
{
    // The answers a player can choose from, translated where the game prints them. They are found by what they say, so a game needs no
    // measured place: a text that is no known answer stays as it is.
    public partial class MainWindow
    {
        internal const string AnswersKey = "Overlay.Answers";
        private const int LookEveryMs = 90, HoldEveryMs = 60, RestEveryMs = 200, LineOnScreenMs = 1500, SurelyReadMs = 3000;
        private const double NewWriting = .06;

        private AnswersWindow _answersWindow;
        private List<AnswerLine> _answers = [];
        private Rectangle _answersArea;
        private AnswerMatcher _answerMatcher;
        private (OptimizedMatcher Pack, IGameDialogueContext Context) _answerMatcherFor;
        private IReadOnlyList<AnswerCandidate> _expectedAnswers = [];
        private string _answersLine;
        private bool _answersLinePartial, _answersGraphLost, _answerReading, _answersOutdated;
        private long _answersLineAt, _answersLookedAt, _answersReadAt;
        private int _answerTries, _answersLost, _answersUnseen, _answersRun, _answerPlace;
        private double _answerReadMs;
        private readonly Mat _answerLook = new(), _answerRowsLook = new();
        private Mat _answersFrame;
        private (IGameDialogueContext Context, long Node) _answersNode;
        private readonly AnswerCue _answerCue = new();
        private Rectangle _answersLastSeen, _answersGame, _answersWider, _answersRows;

        private static GameAnswers AnswersOf(string game) => GameRegistry.Current.Find(game)?.Desktop?.Answers;

        // On every UI tick, with the line that is on the screen now.
        private void NoteLineForAnswers(in SubtitleResolution line)
        {
            if (!line.HasContent) return;
            _answersLineAt = Environment.TickCount64;
            var context = data?.ContextEngine;
            // One greeting opens many conversations, and each has its own answers.
            var at = (context, (context as IDialogueGraphAccessor)?.ActiveDialogId ?? 0);
            if (line.Key == _answersLine && line.IsPartial == _answersLinePartial && at == _answersNode) return;
            if (line.Key != _answersLine) HideAnswers();
            else if (at != _answersNode && (_answers.Count > 0 || _answerReading)) (_answersRun, _answersReadAt, _answersOutdated) = (_answersRun + 1, 0, true); // read again at once
            (_answersLine, _answersLinePartial, _answersNode, _answerTries) = (line.Key, line.IsPartial, at, 0);
            string[] roles = AnswersOf(Config.Get("Game", Game))?.OptionRoles;
            // An older line's answers would judge this menu, so the graph has to stand on this very line.
            bool placed = !line.IsPartial && context is IDialogueGraphAccessor graph && context.IsLoaded &&
                graph.TryGetNode(graph.ActiveDialogId, out DialogNode node) && node.EnText != null &&
                OptimizedMatcher.NormalizeInput(PackKeyText.Clean(node.EnText), true) == OptimizedMatcher.NormalizeInput(line.Key, true);
            _answersGraphLost = !placed;
            _expectedAnswers = placed && roles != null ? context.GetAnswerCandidates(roles, data.contentDict) : [];
        }

        private void LookForAnswers()
        {
            long now = Environment.TickCount64;
            bool shown = _answers.Count > 0;
            if (now - _answersLookedAt < (shown ? HoldEveryMs : AnswersDue ? LookEveryMs : RestEveryMs) * AnswersPace) return;
            if (!shown && (_answerReading || now - _answersLineAt > LineOnScreenMs || now - _answersReadAt < AnswerPause())) return;
            _answersLookedAt = now;
            if (!AnswersCanShow(out Rectangle game))
            {
                HideAnswers();
                return;
            }
            if (shown && (!HoldAnswers(game) || _answerReading || now - _answersReadAt < AnswerPause())) return;
            var area = _answersWider.IsEmpty ? _answersArea : _answersWider;
            if (!shown)
            {
                var places = AnswerPlaces(game);
                if (places.Count == 0) return; // the taskbar or a window on another screen is in front
                area = places[_answerPlace % places.Count];
            }
            if (!TryCopy(area, _answerLook)) return;
            // Nothing new was written there since the last read. Now and then it is read all the same: a menu can be missed.
            var place = new Rect(area.X, area.Y, area.Width, area.Height);
            if (_answerCue.Look(_answerLook, place) < NewWriting && now - _answersReadAt < SurelyReadMs) return;
            _answerCue.Read(place);
            ReadAnswers(_answerLook.Clone(), area, game);
        }

        // Sixteen times a second while a menu stands, so only its own rows are copied. False once the game took it away.
        private bool HoldAnswers(Rectangle game)
        {
            bool moved = game != _answersGame;
            if (moved || !TryCopy(_answersRows with { X = _answersRows.X + _answersArea.X, Y = _answersRows.Y + _answersArea.Y }, _answerRowsLook))
            {
                // Without a picture nobody can tell whether the menu still stands.
                if (moved || ++_answersUnseen * HoldEveryMs * AnswersPace >= 1000) HideAnswers();
                return false;
            }
            _answersUnseen = 0;
            using (var rows = new Mat(_answersFrame, new Rect(_answersRows.X, _answersRows.Y, _answersRows.Width, _answersRows.Height))) _answerRowsLook.CopyTo(rows);
            if (_answers.Exists(answer => !answer.StandsIn(_answersFrame)))
            {
                if (++_answersLost >= 2) HideAnswers();
                return false;
            }
            _answersLost = 0;
            foreach (var answer in _answers) answer.Refresh(_answersFrame);
            _answersWindow.Repaint();
            return true;
        }

        // A plain copy of the screen takes about 7 ms, on this thread.
        private int AnswersPace => _captureBackend is GdiScreenCapture ? 3 : 1;

        private unsafe bool TryCopy(Rectangle area, Mat into)
        {
            into.Create(area.Height, area.Width, MatType.CV_8UC4);
            return _captureBackend.TryCopyFromLastFrame([area], new Span<byte>((void*)into.Data, area.Width * area.Height * 4)) == FrameCopy.Copied;
        }

        private bool AnswersDue => _expectedAnswers.Count > _answers.Count || _answers.Count == 0 && (_answersLinePartial || _answersGraphLost);

        // Quick while a menu is due, slow when the game's data expects none. A slow reader gets more rest.
        private double AnswerPause()
        {
            bool complete = _answers.Count > 0 && _answers.Count >= _expectedAnswers.Count;
            bool due = AnswersDue || !_answersWider.IsEmpty;
            double pause = _answerTries > 24 ? 2500 : due ? 120 : complete && _answerTries > 3 ? 2000 : 600;
            return Math.Max(pause, _answerReadMs * 6);
        }

        private bool AnswersCanShow(out Rectangle game)
        {
            game = Rectangle.Empty;
            if (!ShowText || _learnMode != LearnMode.Full || !TakesGameLine || !PanelProvenOutOfReads || !Config.Get(AnswersKey, true) ||
                _captureBackend is not (DxgiScreenCapture or GdiScreenCapture) || DialogueReader != _captureBackend || data?.Matcher is not { LocalExactOnly: false } ||
                _answersWindow?.StaysOutOfReads(_captureBackend is GdiScreenCapture) == false) return false;
            if (_playbackWindow == null) return GameWindowDetector.TryGetClientArea(GetForegroundWindow(), out game) && game.Width >= 640;
            // A film of the game: only its dialogue area is known, and the game's picture stands round it as in the game.
            GameWindowDetector.TryGetClientArea(_playbackWindow.Handle, out var window);
            game = AnswerGeometry.FilmPicture(MarkedArea(), AreaProfile(), window);
            return game is { Width: > 0, Height: > 0 };
        }

        private Rectangle MarkedArea()
        {
            var area = notify.Region.Take(4).Select(v => Convert.ToInt32(v)).ToArray();
            return new Rectangle(area[0], area[1], area[2], area[3]);
        }

        // The measured place first, then the right side, where most games put their answers, then the rest of the picture.
        private List<Rectangle> AnswerPlaces(Rectangle game)
        {
            double lineHeight = AnswerLineHeight(game);
            var places = new List<Rectangle>();
            if (_playbackWindow == null && AnswerGeometry.TryPlace(AnswersOf(Config.Get("Game", Game)), game, out Rectangle measured, out _)) places.Add(measured);
            // A game keeps its menu in one place: next time it is found at the first look.
            else if (_answersGame == game && !_answersLastSeen.IsEmpty) places.Add(_answersLastSeen);
            foreach (double left in (double[])[.5, 0, .25])
                places.Add(new Rectangle((int)(game.X + game.Width * left), (int)(game.Y + game.Height * .2), game.Width / 2, (int)(game.Height * .62)));
            var screen = PanelScreen()?.Screen.Bounds ?? game;
            return [.. places.Select(place => Rectangle.Intersect(place, screen)).Where(place => place is { Width: > 100, Height: > 60 }).SelectMany(place => Pieces(place, lineHeight, 0))];
        }

        // A small dialogue area cannot take half the screen in one read.
        private IEnumerable<Rectangle> Pieces(Rectangle place, double lineHeight, int cuts)
        {
            if (cuts == 3 || Fits(place, lineHeight)) return [place];
            int half = place.Height * 5 / 8;
            return Pieces(place with { Height = half }, lineHeight, cuts + 1).Concat(Pieces(place with { Y = place.Bottom - half, Height = half }, lineHeight, cuts + 1));
        }

        private void ReadAnswers(Mat look, Rectangle area, Rectangle game)
        {
            var engine = data?.engine;
            var pack = data?.Matcher;
            var context = data?.ContextEngine;
            string id = Config.Get("Game", Game);
            var spec = AnswersOf(id);
            if (_answerMatcher == null || _answerMatcherFor != (pack, context))
                (_answerMatcher, _answerMatcherFor) = (new AnswerMatcher(context, spec?.OptionRoles, data?.contentDict, pack), (pack, context));
            var region = notify.Region;
            var canvas = new System.Drawing.Size(Convert.ToInt32(region[2]), Convert.ToInt32(region[3]));
            double lineHeight = AnswerLineHeight(game);
            // Another picture size would put the reader on its slow path for the whole session.
            if (engine == null || !AnswerTiles.TryFit(area.Size, canvas, lineHeight, out AnswerTiles tiles) ||
                engine.NeedsDetectorFor(new OpenCvSharp.Size(canvas.Width, canvas.Height)))
            {
                look.Dispose();
                _answersReadAt = Environment.TickCount64;
                _answerPlace++;
                return;
            }
            var dialogue = AnswerGeometry.DialogueIn(MarkedArea(), AreaProfile(), game.Height);
            dialogue.Offset(-area.X, -area.Y);
            bool measured = _playbackWindow == null && AnswerGeometry.TryPlace(spec, game, out Rectangle known, out _) && known.IntersectsWith(area) && known.Width == area.Width;
            var (matcher, expected, run, dispatcher) = (_answerMatcher, _expectedAnswers, _answersRun, Dispatcher);
            (_answerReading, _answersReadAt) = (true, Environment.TickCount64);
            Task.Run(() =>
            {
                List<AnswerLine> found = null;
                double ms = 0;
                try
                {
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(OcrInferenceTimeoutSeconds));
                    using var picture = tiles.Draw(look);
                    var clock = Stopwatch.StartNew();
                    // Never in front of the dialogue: a busy reader means the next look tries again.
                    if (engine.TryDetectTextFromMat(picture, out OCRResult read, limit.Token))
                    {
                        found = AnswerLine.Find(look, tiles, read, matcher, expected, lineHeight, dialogue, measured);
                        ms = clock.Elapsed.TotalMilliseconds;
                    }
                }
                catch (Exception ex)
                {
                    ms = 2000; // rest for a while; the dialogue's own reads look after the reader
                    Logger.Log.Warn($"Answers could not be read: {ex.GetType().Name}");
                }
                dispatcher.BeginInvoke(() =>
                {
                    if (!AnswersRead(found, look, area, game, run, ms)) look.Dispose();
                });
            });
        }

        // True when the answers are on the screen now and keep this picture.
        private bool AnswersRead(List<AnswerLine> found, Mat look, Rectangle area, Rectangle game, int run, double ms)
        {
            _answerReading = false;
            if (ms > 0) _answerReadMs = ms;
            if (found == null)
            {
                if (ms == 0) _answersReadAt = 0;
                return false;
            }
            _answerTries++;
            if (area == _answersWider) _answersWider = Rectangle.Empty;
            // A menu that was hidden while this read ran has gone.
            bool keep = found.Count > 0 && run == _answersRun && OCRTimer.IsEnabled && AnswersCanShow(out Rectangle now) && now == game &&
                (_answers.Count == 0 || area.Contains(MenuOnScreen()) && (found.Count >= _answers.Count || _answersOutdated) &&
                    !(found.Count == _answers.Count && found.TrueForAll(f => _answers.Exists(f.IsSameAs))));
            // What another conversation left behind goes even when this one cannot be read.
            if (run == _answersRun && _answersOutdated && found.Count == 0) HideAnswers();
            if (run == _answersRun) _answersOutdated = false;
            if (!keep)
            {
                // A menu that is due but not here may stand elsewhere on the screen.
                if (found.Count == 0 && _answers.Count == 0) _answerPlace++;
                found.ForEach(answer => answer.Dispose());
                return false;
            }
            foreach (var answer in found) answer.Refresh(look);
            _answers.ForEach(answer => answer.Dispose());
            _answersFrame?.Dispose();
            (_answers, _answersArea, _answersFrame, _answersLost, _answersUnseen) = (found, area, look, 0, 0);
            // The clean picture reaches a little beyond the letters.
            var rows = Rectangle.Inflate(_answers.SelectMany(answer => answer.Spot.Body.Append(answer.Bounds)).Aggregate(Rectangle.Union), 34, 34);
            _answersRows = Rectangle.Intersect(rows, new Rectangle(System.Drawing.Point.Empty, area.Size));
            RememberPlace(area, game);
            _answersWindow ??= new AnswersWindow(_captureBackend is GdiScreenCapture);
            var layers = LayersFor(data.Matcher);
            string player = Config.Get<string>("PlayerName", "");
            var tokens = GameRegistry.PlayerNameTokens(Config.Get("Game", Game));
            string Shown(AnswerMatch match) => NamesOnScreen().Shown(
                SubtitleComposer.WithPlayerName(SubtitleComposer.Prediction(layers, match.EnText, match.Translation), player, tokens), match.EnText, match.EnText);
            _answersWindow.ShowOver(area, [.. _answers.Select(answer => (answer, Shown(answer.Match)))], _overlayStyle);
            if (!_answersWindow.StaysOutOfReads(_captureBackend is GdiScreenCapture)) HideAnswers();
            return true;
        }

        private Rectangle MenuOnScreen()
        {
            var menu = _answers.Select(answer => answer.Bounds).Aggregate(Rectangle.Union);
            menu.Offset(_answersArea.Location);
            return menu;
        }

        // Room for a longer menu and for longer answers than these.
        private void RememberPlace(Rectangle area, Rectangle game)
        {
            var menu = MenuOnScreen();
            int row = (int)(_answers.Max(answer => answer.RowHeight) * 2);
            var around = Rectangle.FromLTRB(menu.Left - row, menu.Top - row * 4, Math.Max(menu.Right, menu.Left + (int)(game.Width * .3)) + row, menu.Bottom + row * 4);
            (_answersGame, _answersLastSeen, _answerPlace) = (game, Rectangle.Intersect(around, game), 0);
            // A menu that reaches the edge may go on behind it, however many answers there are.
            bool down = area.Bottom - menu.Bottom < row, up = menu.Top - area.Top < row;
            var wider = Rectangle.Union(area, _answersLastSeen);
            if (!Fits(wider, AnswerLineHeight(game)))
            {
                // Too much for one read: the same window moves along the menu as long as it holds all that was found.
                int top = down ? menu.Top - row : menu.Bottom + row - area.Height;
                wider = Rectangle.Intersect(area with { Y = top }, game);
                if ((down ? top <= area.Y : top >= area.Y) || !wider.Contains(menu) || !Fits(wider, AnswerLineHeight(game))) wider = area;
            }
            _answersWider = (down || up) && wider != area ? wider : Rectangle.Empty;
        }

        private double AnswerLineHeight(Rectangle game) => AnswersOf(Config.Get("Game", Game))?.Ink is { } ink ? ink.LineHeight * (game.Height / 1080.0)
            : _spot.Known ? _spot.RowHeight * .75 : game.Height * .026;

        private bool Fits(Rectangle place, double lineHeight) => AnswerTiles.TryFit(place.Size,
            new(Convert.ToInt32(notify.Region[2]), Convert.ToInt32(notify.Region[3])), lineHeight, out _);

        private void HideAnswers()
        {
            _answersRun++; // a read that is still running saw the old menu
            if (_answers.Count == 0) return;
            _answersWindow?.Hide();
            _answers.ForEach(answer => answer.Dispose());
            _answers = [];
            _answersFrame?.Dispose();
            _answersFrame = null;
            _answersOutdated = false;
            _answersWider = Rectangle.Empty;
        }
    }
}
