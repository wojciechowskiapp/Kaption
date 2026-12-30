using System;
using System.Windows.Controls;
using GI_Subtitles.Services.Capture;
using GI_Subtitles.Services.Diagnostics;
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

        private readonly OverlayReadProof _readProof = new();
        private readonly SelfReadTripwire _selfRead = new();
        private OverlayReadHost _readCheckHost;
        private bool _outOfDuplication;
        private bool _windowsHidingLiftedForCheck;

        private void InitOverlayReadCheck()
        {
            DiagnosticBundle.RegisterStateProvider("Subtitles over the game's text", DescribeOverlayReadCheck);
            Closed += (_, __) => _readCheckHost?.Dispose();
        }

        private string DescribeOverlayReadCheck() =>
            !_readProof.Wanted ? "off" : $"read check: {_readProof.State}, checks without proof: {_readProof.ChecksWithoutProof}";

        // A Desktop Duplication restart invalidates proof even
        // when the backend object stays the same.
        private static long ReaderEpoch(IScreenCapture reader) => reader is DxgiScreenCapture duplication ? duplication.Restarts : 0;

        // Check proof after every capture.
        // It applies only while translation monitors this reader configuration.
        private bool PanelProvenOutOfReads =>
            OCRTimer.IsEnabled && _readProof.Holds(_captureBackend, ReaderEpoch(_captureBackend));

        /// <summary>
        /// The panel has touched the game's text since it was last put somewhere. Kept until it is moved,
        /// so a line too short to reach the text does not cost a new check.
        /// </summary>
        private bool _panelOnText;

        private bool OverlapIntended => CaptureVisibility.OverlapIntended(_showInRecordings,
            reading: OCRTimer.IsEnabled, undecided: _readProof.Undecided, proven: PanelProvenOutOfReads);

        /// <summary>The picker warns of a frame under the panel only where the panel cannot stay on the text.</summary>
        internal bool PanelMayLieOnText => !_showInRecordings && _readProof.State != OverlayReadState.InFrame;

        // Another screen is read with a plain screen copy, and that shows the panel.
        internal bool PanelMayLieOn(System.Windows.Rect pixels)
        {
            var main = _captureBackend switch
            {
                DxgiScreenCapture fast => fast.OutputBounds,
                null => (System.Drawing.Rectangle?)GI_Subtitles.Core.Monitors.Screen.PrimaryScreen.Bounds, // nothing is read yet
                _ => _dxgiScreenLeft,                                           // back on that screen the fast way takes over again
            };
            return PanelMayLieOnText && main is { } m && new System.Windows.Rect(m.X, m.Y, m.Width, m.Height).Contains(pixels);
        }

        internal OnTextRefusal WhyNotOnText => CaptureVisibility.WhyNotOnText(_showInRecordings, _readProof.State, _readProof.Undecided,
            otherScreen: _dxgiScreenLeft != null, otherReader: _captureBackend is not DxgiScreenCapture);

        internal string WhyNotOnTextLine() => WhyNotOnText switch
        {
            OnTextRefusal.Recordings => LocalizedString("Overlap_Why_Recordings", "To leave them here, turn off \"Show subtitles in recordings and streams\" under Subtitles › Look."),
            OnTextRefusal.OtherScreen => LocalizedString("Overlap_Why_OtherScreen", "They can lie on the dialogue only when the game is on your main screen."),
            OnTextRefusal.OtherReader => LocalizedString("Overlap_Why_OtherReader", "They can't stay here while Kaption's fast way of reading the screen isn't working on this PC."),
            OnTextRefusal.SeesItself => LocalizedString("Overlap_Why_SeesItself", "They can't stay here: Kaption checked, and on this PC it reads its own translation too."),
            OnTextRefusal.Unsure => LocalizedString("Overlap_Why_Unsure", "Kaption couldn't check whether it reads its own translation here. Drop the subtitles in this place again to repeat the check."),
            _ => null,
        };

        private void NotePanelPlace(bool onText)
        {
            _panelOnText |= onText || _overlayStyle.OnDialogue;
            if (_readProof.Wanted != CaptureVisibility.LeavesOutOfDuplication(_panelOnText, _showInRecordings)) ApplyDuplicationExclusion();
        }

        // The player moved the panel or the area: the next layout says anew whether it lies on the text, and there it is checked at once.
        private void PanelPutDown()
        {
            _panelOnText = false;
            if (_readProof.Wanted) _readProof.AskAgain(Environment.TickCount64);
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
            bool changed = _readProof.SettingsSay(wanted, now);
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
            _panelOnText = _overlayStyle.OnDialogue || PanelTouchesReadArea();
            ApplyDuplicationExclusion();
            _readProof.TranslationStarted(Environment.TickCount64);
        }

        // Skip the tick after checking because focus or translation may have changed.
        // Never throw past the caller's busy flag.
        private bool RunOverlayReadCheckIfDue()
        {
            if (!_readProof.Wanted) return false;
            // With the game on another screen the next read changes to the plain screen copy, and that answers without a check.
            if (_captureBackend is DxgiScreenCapture fast && !Covers(fast.OutputBounds, notify?.Region)) return false;
            try
            {
                long now = Environment.TickCount64;
                if (_readProof.State == OverlayReadState.OutOfFrame && !_readProof.Holds(_captureBackend, ReaderEpoch(_captureBackend)))
                    _readProof.Forget(now);
                // Between two tries nothing is read under the panel.
                if (_dragging || !_readProof.Due(now)) return _readProof.Undecided && PanelTouchesReadArea();
                RunOverlayReadCheck();
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Overlay read check failed: {ex.Message}");
            }
            return true;
        }

        // A replacement backend must prove exclusion for itself.
        private void OnOverlayReaderReplaced()
        {
            if (_readProof.Wanted) _readProof.Forget(Environment.TickCount64);
        }

        private void RunOverlayReadCheck()
        {
            OverlayReadState before = _readProof.State;
            bool first = _readProof.FirstSinceStart;
            long ticket = _readProof.Begin();
            IScreenCapture reader = _captureBackend;
            long epoch = ReaderEpoch(reader);
            OverlayReadResult result = null;
            try
            {
                if (reader is not DxgiScreenCapture)
                    result = new OverlayReadResult(OverlayReadState.InFrame, "a plain screen copy shows the overlay", 0, 0, 0, []);
                else if (ReadCheckHost() is { } host) result = OverlayReadCheck.Run(host, ReadCheckLimits);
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
            if (state == OverlayReadState.OutOfFrame && (!ReferenceEquals(reader, _captureBackend) || epoch != ReaderEpoch(_captureBackend)))
            {
                state = OverlayReadState.Unknown;
                detail = "the reader was replaced or set up again during the check";
            }
            if (!_readProof.End(ticket, state, reader, epoch, Environment.TickCount64)) return;
            SettlePanel();

            if (first || state != before)
            {
                Logger.Log.Info($"Overlay read check {(first ? "after a start" : "while translating")}: {state}" +
                                (result != null ? $" in {result.ElapsedMs} ms" : "") +
                                (state == OverlayReadState.OutOfFrame ? "." : $": {detail}. The panel cannot stay on the dialogue."));
            }
        }

        private OverlayReadHost ReadCheckHost()
        {
            if (_readCheckHost != null) return _readCheckHost;
            if (Content is not Panel root || _mainWindowHandle == IntPtr.Zero) return null;
            return _readCheckHost = new OverlayReadHost(this, root, () => _captureBackend, SetOverlayHiddenForCheck, KeepOverlayOnTop);
        }

        private void KeepOverlayOnTop() => SetWindowPos(_mainWindowHandle, -1, 0, 0, 0, 0, TopmostNoActivate);

        // First verify the strip appears in both captures. Then hide it from Desktop Duplication alone
        // so the plain screen copy still provides a visible reference.
        private bool SetOverlayHiddenForCheck(bool hidden)
        {
            if (hidden)
            {
                if (CaptureExclusion.TrySetOutOfDesktopDuplication(_mainWindowHandle, true)) _outOfDuplication = true;
                return true;
            }
            if (CaptureExclusion.TrySetOutOfDesktopDuplication(_mainWindowHandle, false)) _outOfDuplication = false;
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
            if (_outOfDuplication != _readProof.Wanted
                && CaptureExclusion.TrySetOutOfDesktopDuplication(_mainWindowHandle, _readProof.Wanted))
                _outOfDuplication = _readProof.Wanted;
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
            Logger.Log.Error("Overlay read check: the app read its own subtitle twice in one run. The subtitles cannot stay on the dialogue until the next start.");
            SettlePanel();
        }
    }
}
