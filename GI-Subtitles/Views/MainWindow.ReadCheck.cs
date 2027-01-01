using System;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Threading;
using GI_Subtitles.Core.Monitors;
using GI_Subtitles.Services.Capture;
using GI_Subtitles.Services.Diagnostics;
using GI_Subtitles.Services.Notices;
using GI_Subtitles.Services.Validation;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // Desktop Duplication refreshes only redrawn pixels.
    // Keep masking until a read proves exclusion for this reader.
    public partial class MainWindow
    {
        // On a changing screen, exclusion took up to 36 ms and the single-copy check took 0.1–0.2 s.
        // Keep the limit short because the check blocks capture.
        private static readonly OverlayReadLimits ReadCheckLimits = new() { StepMs = 400, TotalMs = 1200 };
        // The other readers belong to PCs without Desktop Duplication, and those are the slow ones.
        private static readonly OverlayReadLimits FilteredCheckLimits = new() { StepMs = 1000, TotalMs = 3000 };

        private readonly OverlayReadProof _readProof = new();
        private readonly SelfReadTripwire _selfRead = new();
        private OverlayReadHost _readCheckHost;
        // The helper runs from its start to the end of the session. It reads only while the panel lies on the text or after it has passed.
        private MagnifierScreenCapture _magnifierHelper, _magnifier;
        private CancellationTokenSource _helperStart;
        private IScreenCapture DialogueReader => (IScreenCapture)_magnifier ?? _captureBackend;
        private bool _usualReaderFailed, _manualDrop;
        private (Rectangle Main, Rectangle Other) _checkedAreas;
        private bool _outOfDuplication;
        private bool _windowsHidingLiftedForCheck;

        private void InitOverlayReadCheck()
        {
            DiagnosticBundle.RegisterStateProvider("Subtitles over the game's text", DescribeOverlayReadCheck);
            Closed += (_, _) =>
            {
                _readCheckHost?.Dispose();
                ReleaseMagnifier();
                _placementNotice?.Stop();
                NoticeGate.Default.Withdraw(NoticeKind.SubtitlePlace);
            };
        }

        private string DescribeOverlayReadCheck() =>
            !_readProof.Wanted ? "off" : $"read check: {_readProof.State}, checks without proof: {_readProof.ChecksWithoutProof}";

        // A Desktop Duplication restart invalidates proof even
        // when the backend object stays the same.
        private static long ReaderEpoch(IScreenCapture reader) => reader is DxgiScreenCapture duplication ? duplication.Restarts : 0;

        // Check proof after every capture.
        // It applies only while translation monitors this reader configuration.
        private bool PanelProvenOutOfReads =>
            OCRTimer.IsEnabled && _readProof.Holds(DialogueReader, ReaderEpoch(DialogueReader));

        /// <summary>
        /// The panel has touched the game's text since it was last put somewhere. Kept until it is moved,
        /// so a line too short to reach the text does not cost a new check.
        /// </summary>
        private bool _panelOnText;

        private bool OverlapIntended => CaptureVisibility.OverlapIntended(
            reading: OCRTimer.IsEnabled, undecided: _readProof.Undecided, proven: PanelProvenOutOfReads);

        /// <summary>The picker warns of a frame under the panel only where the panel cannot stay on the text.</summary>
        internal bool PanelMayLieOn(System.Windows.Rect pixels) =>
            WhyNotOnText == OnTextRefusal.None && Array.Exists(Screen.AllScreens, screen =>
                new System.Windows.Rect(screen.Bounds.X, screen.Bounds.Y, screen.Bounds.Width, screen.Bounds.Height).Contains(pixels));

        internal OnTextRefusal WhyNotOnText => CaptureVisibility.WhyNotOnText(_showInRecordings, _readProof.State, _readProof.Undecided,
            otherScreen: _dxgiScreenLeft != null || _captureBackend is DxgiScreenCapture dxgi &&
                !Covers(dxgi.OutputBounds, notify?.Region),
            otherReader: _captureBackend is not DxgiScreenCapture);

        internal string WhyNotOnTextLine() => WhyNotOnText switch
        {
            OnTextRefusal.Recordings => LocalizedString("Overlap_Why_Recordings", "Kaption couldn't read the dialogue under the subtitles. Try turning off \"Show subtitles in recordings and streams\" under Subtitles › Look."),
            OnTextRefusal.OtherScreen => LocalizedString("Overlap_Why_OtherScreen", "Kaption couldn't read the dialogue under the subtitles on this screen. Try moving the game to your main screen."),
            OnTextRefusal.OtherReader => LocalizedString("Overlap_Why_OtherReader", "Kaption couldn't read the dialogue under the subtitles. Try moving the subtitles above or below the dialogue."),
            OnTextRefusal.SeesItself => LocalizedString("Overlap_Why_SeesItself", "Kaption can't read the dialogue here without also reading its own subtitles."),
            OnTextRefusal.Unsure => LocalizedString("Overlap_Why_Unsure", "Kaption couldn't check whether it reads its own translation here. Drop the subtitles in this place again to repeat the check."),
            _ => null,
        };

        private void NotePanelPlace(bool onText)
        {
            _panelOnText |= onText || _overlayStyle.OnDialogue;
            if (_readProof.Wanted != _panelOnText) ApplyDuplicationExclusion();
        }

        // The player moved the panel or the area: the next layout says anew whether it lies on the text, and there it is checked at once.
        private void PanelPutDown(bool manual = false)
        {
            _manualDrop = manual;
            _panelOnText = false;
            ResetPanelReader();
        }

        // What the panel may do on the text has changed: the shade and the red warning follow.
        private void SettlePanel()
        {
            if (_panelOnText) UpdateWindowHeightAndTopNow();
            data?.SyncPlaceNote();
        }

        // Request exclusion only over game text with recordings off.
        // Leave untouched windows alone.
        private void ApplyDuplicationExclusion()
        {
            bool wanted = CaptureVisibility.LeavesOutOfDuplication(_panelOnText, _showInRecordings);
            long now = Environment.TickCount64;
            bool changed = _readProof.SettingsSay(_panelOnText, now);
            if (wanted == _outOfDuplication || _mainWindowHandle == IntPtr.Zero) return;
            bool accepted = CaptureExclusion.TrySetOutOfDesktopDuplication(_mainWindowHandle, wanted);
            if (accepted) _outOfDuplication = wanted;
            Logger.Log.Info($"Subtitles over the game's text: the overlay is {(wanted ? "left out of" : "back in")} Desktop Duplication " +
                            $"(Windows {(accepted ? "accepted" : "refused")}).");
            // Reapplying a previously refused setting invalidates any intervening proof.
            if (!changed) _readProof.Forget(now);
        }

        // Check on the first foreground tick.
        // Settings can obscure the game and the check pumps input.
        private void OnTranslationStarting()
        {
            ResetPanelReader();
            _manualDrop = false;
            _panelOnText = _overlayStyle.OnDialogue || PanelTouchesReadArea();
            ApplyDuplicationExclusion();
            _readProof.TranslationStarted(Environment.TickCount64);
        }

        // Skip the tick after checking because focus or translation may have changed.
        // Never throw past the caller's busy flag.
        private bool RunOverlayReadCheckIfDue()
        {
            if (!_readProof.Wanted) return false;
            try
            {
                if (_magnifierHelper is { SessionChanged: true }) ResetPanelReader();
                TryRestoreDxgiCapture();
                long now = Environment.TickCount64;
                var areas = (Main: ReadArea(notify?.Region), Other: ReadArea(notify?.Region2));
                if (areas != _checkedAreas)
                {
                    if (!_checkedAreas.Main.IsEmpty) ResetPanelReader();
                    _checkedAreas = areas;
                }
                bool filtered = !(PlainCopyReadsUnder && !_usualReaderFailed)
                    && CaptureVisibility.NeedsMagnifier(_panelOnText, _showInRecordings,
                    (_captureBackend as DxgiScreenCapture)?.OutputBounds, areas.Main, _usualReaderFailed);
                if (!filtered && _magnifierHelper != null) ResetPanelReader();
                if (_readProof.State == OverlayReadState.OutOfFrame && !_readProof.Holds(DialogueReader, ReaderEpoch(DialogueReader)))
                    _readProof.Forget(now);
                bool due = !_dragging && _readProof.Due(now);
                if (filtered && due && _magnifierHelper == null)
                    StartMagnifierHelper(Math.Max(FrameRegions.BytesFor(areas.Main), FrameRegions.BytesFor(areas.Other)), areas.Main,
                        areas.Other.Size == areas.Main.Size ? Rectangle.Empty : areas.Other);
                var step = CaptureVisibility.NextReaderStep(filtered, _magnifierHelper != null, PanelProvenOutOfReads,
                    PanelTouchesReadArea(), due, _readProof.Undecided);
                if (step == PanelReaderStep.Read && filtered && !PanelProvenOutOfReads) _magnifier = null;
                if (step != PanelReaderStep.Check) return step == PanelReaderStep.Wait;
                if (filtered) _magnifier = _magnifierHelper;
                RunOverlayReadCheck();
            }
            catch (Exception ex)
            {
                PanelReaderFailed(ex.Message);
            }
            return true;
        }

        private static Rectangle ReadArea(string[] area) =>
            Services.Detection.CaptureRegionValidator.TryParse(area, out int x, out int y, out int w, out int h)
                ? new Rectangle(x, y, w, h) : Rectangle.Empty;

        // One start at a time. A reset stops it, and the next tick starts another.
        private async void StartMagnifierHelper(int capacity, Rectangle area, Rectangle other)
        {
            if (_helperStart != null) return;
            using var start = _helperStart = new CancellationTokenSource();
            nint panel = _mainWindowHandle;
            try
            {
                var helper = await Task.Run(() => new MagnifierScreenCapture(panel, capacity, null, start.Token, area, other));
                if (start != _helperStart) await Task.Run(helper.Dispose);
                else if (helper.IsAvailable)
                {
                    _magnifierHelper = helper;
                    Logger.Log.Info($"The filtered reader is ready, its first picture took {helper.FirstPictureMs} ms.");
                }
                else if (!helper.SessionChanged) PanelReaderFailed(helper.Failure, helper: true); // a lock meanwhile: the next tick tries again
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"The filtered reader could not be started: {ex.Message}");
                if (start == _helperStart && !start.IsCancellationRequested) PanelReaderFailed(ex.Message, helper: true);
            }
            finally { if (start == _helperStart) _helperStart = null; }
        }

        private void ReleaseMagnifier()
        {
            _helperStart?.Cancel();
            _helperStart = null;
            _magnifierHelper?.Dispose();
            _magnifierHelper = _magnifier = null;
        }

        private void ResetPanelReader()
        {
            if (_placementNotice?.IsEnabled == true)
            {
                _placementNotice.Stop();
                NoticeGate.Default.Withdraw(NoticeKind.SubtitlePlace);
            }
            ReleaseMagnifier();
            _usualReaderFailed = false;
            if (_readProof.Wanted) _readProof.AskAgain(Environment.TickCount64);
        }

        private bool PlainCopyReadsUnder =>
            CaptureVisibility.PlainCopyLeavesOut(_captureBackend is GdiScreenCapture, _showInRecordings, _windowsHideAnswer);

        private void OnOverlayReaderReplaced()
        {
            if (!_showInRecordings) ResetPanelReader();
        }

        private void PanelReaderFailed(string reason, bool helper = false)
        {
            if (!helper && (DialogueReader is DxgiScreenCapture || (_magnifier == null && PlainCopyReadsUnder)) && !_showInRecordings && !_usualReaderFailed)
            {
                _usualReaderFailed = true;
                _readProof.AskAgain(Environment.TickCount64);
                Logger.Log.Info($"Overlay read check: {reason}. Trying the filtered reader.");
                return;
            }
            if (_magnifierHelper is { TooSlow: true } && _readProof.TryAfterSlowReader(Environment.TickCount64))
            {
                Logger.Log.Info($"The filtered reader was too slow ({reason}). Starting another.");
                ReleaseMagnifier();
                return;
            }
            Logger.Log.Warn($"Subtitles cannot stay over the dialogue: {reason}.");
            ReleaseMagnifier();
            _readProof.Refuse(unavailable: _readProof.State != OverlayReadState.InFrame);
            SettlePanel();
            if (!_manualDrop && !_inRuntimeOverlapDragMode) QueuePlacementNotice();
        }

        // The saved place itself can touch the dialogue, e.g. after changing resolution.
        // Move only this layout. A larger line and the next game still get the player's pad. False when no place on the screen is clear.
        private bool MoveClearOfDialogue(System.Windows.Rect panel)
        {
            var screen = PanelScreen()?.Screen.Bounds ?? Screen.PrimaryScreen.Bounds;
            var first = OverlayRegionValidator.ParseRegion(notify.Region);
            var second = OverlayRegionValidator.ParseRegion(notify.Region2);
            double best = double.PositiveInfinity;
            foreach (var area in new[] { first, second })
            {
                if (area.IsEmpty) continue;
                TryTop(area.Top - panel.Height - 6);
                TryTop(area.Bottom + 6);
            }
            if (!double.IsFinite(best)) return false;
            Top = best / PanelScale - _shadeRoom;
            return true;

            void TryTop(double y)
            {
                if (y < screen.Top || y + panel.Height > screen.Bottom || Math.Abs(y - panel.Top) >= Math.Abs(best - panel.Top)) return;
                var moved = new System.Windows.Rect(panel.X, y, panel.Width, panel.Height);
                if (!OverlayRegionValidator.Check(moved, first, second, false).HasOverlap) best = y;
            }
        }

        private DispatcherTimer _placementNotice;
        private bool _placeExplained;

        private void QueuePlacementNotice()
        {
            if (_placeExplained || Common.E2EMode.IsActive || _placementNotice?.IsEnabled == true) return;
            _placementNotice ??= new DispatcherTimer(TimeSpan.FromSeconds(10), DispatcherPriority.Background, SayWhereSubtitlesWent, Dispatcher);
            _placementNotice.Start();
        }

        private void SayWhereSubtitlesWent(object sender, EventArgs e)
        {
            const NoticeKind kind = NoticeKind.SubtitlePlace;
            var gate = NoticeGate.Default;
            var now = DateTimeOffset.UtcNow;
            var why = WhyNotOnText;
            var answer = gate.Ask(kind, why != OnTextRefusal.None && !_manualDrop && !_inRuntimeOverlapDragMode, _placeExplained, now,
                () => NoticeScreen.Read(OCRTimer.IsEnabled));
            if (NoticeGate.IsWait(answer)) return;
            _placementNotice.Stop();
            if (answer != NoticeGateResult.Show) return;
            string body = why == OnTextRefusal.Recordings
                ? LocalizedString("look_Place_Recordings", "Click to turn off subtitles in recordings and streams and try placing them on the dialogue again.")
                : LocalizedString("Overlap_Moved_Body", "Kaption couldn't read the dialogue under the subtitles. You can move them in Look.");
            if (notify?.ShowBalloonTip(LocalizedString("Overlap_Moved_Title", "Subtitles moved beside the dialogue"), body,
                onClick: () =>
                {
                    if (why == OnTextRefusal.Recordings && WhyNotOnText == why) data?.TurnOffSubtitlesInRecordings();
                    else data?.ShowSubtitlePlace();
                }) != true) return;
            _placeExplained = true;
            gate.Shown(kind, now);
        }

        private void RunOverlayReadCheck()
        {
            OverlayReadState before = _readProof.State;
            bool first = _readProof.FirstSinceStart;
            long ticket = _readProof.Begin();
            IScreenCapture reader = DialogueReader;
            long epoch = ReaderEpoch(reader);
            OverlayReadResult result = null;
            try
            {
                if (ReadCheckHost() is { } host)
                {
                    if (reader is MagnifierScreenCapture filtered)
                    {
                        filtered.ProbeSize = _checkedAreas.Main.Size;
                        result = OverlayReadCheck.Run(host, FilteredCheckLimits);
                        Size second = _checkedAreas.Other.Size;
                        if (result.State == OverlayReadState.OutOfFrame && !second.IsEmpty && second != filtered.ProbeSize)
                        {
                            filtered.ProbeSize = second;
                            result = OverlayReadCheck.Run(host, FilteredCheckLimits);
                        }
                        filtered.ProbeSize = Size.Empty;
                    }
                    else result = OverlayReadCheck.Run(host, reader is DxgiScreenCapture ? ReadCheckLimits : FilteredCheckLimits);
                }
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Overlay read check failed: {ex.Message}");
            }
            try
            {
                LeaveOverlayAsTheSettingsSay();
            }
            catch (Exception ex)
            {
                result = null;
                Logger.Log.Warn($"Overlay read check: the overlay could not be left as the settings say: {ex.Message}");
            }

            OverlayReadState state = result?.State ?? OverlayReadState.Unknown;
            string detail = result == null ? "the check could not be run to its end" : result.Reason;
            // The reader the check looked through must still be the one in use,
            // in the setup it had.
            if (state == OverlayReadState.OutOfFrame && (!ReferenceEquals(reader, DialogueReader) || epoch != ReaderEpoch(DialogueReader)))
            {
                state = OverlayReadState.Unknown;
                detail = "the reader was replaced or set up again during the check";
            }
            if (!_readProof.End(ticket, state, reader, epoch, Environment.TickCount64)) return;
            if (reader is MagnifierScreenCapture { Failure: { } failure }) PanelReaderFailed(failure);
            else if (!_readProof.Undecided && state != OverlayReadState.OutOfFrame) PanelReaderFailed(detail);
            else
            {
                if (state == OverlayReadState.OutOfFrame) _manualDrop = false;
                SettlePanel();
            }

            if (state == OverlayReadState.OutOfFrame && (first || state != before))
            {
                Logger.Log.Info($"Overlay read check: {reader.GetType().Name} missed the panel in {result.ElapsedMs} ms.");
            }
        }

        private OverlayReadHost ReadCheckHost()
        {
            if (_readCheckHost != null) return _readCheckHost;
            if (Content is not Panel root || _mainWindowHandle == IntPtr.Zero) return null;
            return _readCheckHost = new OverlayReadHost(this, root, () => DialogueReader, SetOverlayHiddenForCheck, KeepOverlayOnTop);
        }

        private void KeepOverlayOnTop() => SetWindowPos(_mainWindowHandle, -1, 0, 0, 0, 0, TopmostNoActivate);

        // Hide the strip only from the reader under test. A plain copy must still show it.
        private bool SetOverlayHiddenForCheck(bool hidden)
        {
            if (_magnifier != null) _magnifier.Filtered = hidden;
            if (hidden)
            {
                if (_magnifier != null || _showInRecordings) return true;
                if (_windowsHidingLiftedForCheck && DialogueReader is GdiScreenCapture)
                {
                    _windowsHidingLiftedForCheck = false;
                    ApplyWindowsHiding();
                    if (_windowsHideAnswer != WindowsHideAnswer.Hidden) return false;
                }
                if (CaptureExclusion.TrySetOutOfDesktopDuplication(_mainWindowHandle, true)) _outOfDuplication = true;
                return true;
            }
            if (_outOfDuplication)
            {
                if (!CaptureExclusion.TrySetOutOfDesktopDuplication(_mainWindowHandle, false)) return false;
                _outOfDuplication = false;
            }
            if (_windowsHideAnswer is WindowsHideAnswer.Hidden or WindowsHideAnswer.StillHidden)
            {
                if (!TryShowInCapture(_mainWindowHandle)) return false;
                _windowsHideAnswer = WindowsHideAnswer.NotAsked;
                _windowsHidingLiftedForCheck = true;
            }
            return true;
        }

        /// <summary>However the check ended, the window is left as the settings say.</summary>
        private void LeaveOverlayAsTheSettingsSay()
        {
            if (_mainWindowHandle == IntPtr.Zero) return;
            if (_windowsHidingLiftedForCheck)
            {
                _windowsHidingLiftedForCheck = false;
                ApplyWindowsHiding();
            }
            bool exclude = CaptureVisibility.LeavesOutOfDuplication(_panelOnText, _showInRecordings);
            if (_outOfDuplication != exclude && CaptureExclusion.TrySetOutOfDesktopDuplication(_mainWindowHandle, exclude))
                _outOfDuplication = exclude;
        }

        // The app's own line is never taken for dialogue. The picture and what was read from it are forgotten too:
        // an unchanged picture is not read again, and the panel would stay on one line.
        private void DropOwnLine()
        {
            if (!_readProof.Wanted || !_selfRead.IsOwnLine(ocrText, lastContent)) return;
            _readAwaitingOutcome = false;
            bool wasProven = _readProof.State == OverlayReadState.OutOfFrame;
            ResetOcrPipelineState(clearImageCaches: true);
            if (!wasProven) return;
            if (!_readProof.OwnLineRead(Environment.TickCount64))
            {
                Logger.Log.Warn("Overlay read check: the app read its own subtitle although the check had passed. The overlay is checked again.");
                return;
            }
            PanelReaderFailed("the reader returned the app’s own line twice");
        }
    }
}
