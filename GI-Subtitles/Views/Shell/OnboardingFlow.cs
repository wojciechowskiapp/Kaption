using System;
using System.Collections.Generic;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Validation;

namespace GI_Subtitles.Views.Shell
{
    public enum OnboardingStep { Welcome = 0, Game = 1, SignIn = 2, Prepare = 3, Done = 4 }

    /// <summary>FirstRun replaces the EULA → sign-in → key → wizard chain; Rerun is "Uruchom kreator" from Help.</summary>
    public enum OnboardingMode { FirstRun, Rerun }

    /// <summary>What step 2's preview pane shows: the frame over the live game, the picked game's sample line, or the empty text.</summary>
    public enum RegionPane { Live, Sample, Empty }

    /// <summary>
    /// The setup window's steps and their rules, without UI: Witaj → Gra → Zaloguj → Przygotowuję → Gotowe. The
    /// user sees the product read their own screen (Gra) before the sign-in wall; "Gotowe" opens as soon as the file key
    /// is there and the pack download has started; the download and the index finish in the background.
    /// </summary>
    public sealed class OnboardingFlow
    {
        public static readonly IReadOnlyList<OnboardingStep> Steps =
            new[] { OnboardingStep.Welcome, OnboardingStep.Game, OnboardingStep.SignIn, OnboardingStep.Prepare, OnboardingStep.Done };

        public OnboardingFlow(OnboardingMode mode) { Mode = mode; }

        public OnboardingMode Mode { get; }
        public OnboardingStep Step { get; private set; } = OnboardingStep.Welcome;
        public bool EulaAccepted { get; set; }
        public string Game { get; set; }
        public bool RegionSet { get; set; }
        public bool SignedIn { get; set; }
        public bool KeyReady { get; set; }
        /// <summary>The pack sync finished (downloaded, already current, or not available for this plan).</summary>
        public bool PackSettled { get; set; }
        /// <summary>The pack sync has started: the player may move on and the download finishes in the background.</summary>
        public bool PackStarted { get; set; }
        /// <summary>The key fetch failed for good (sign-in expired, device unknown): only Quit or Retry remain.</summary>
        public bool KeyFailed { get; set; }

        public int Index => (int)Step;
        public bool IsFirst => Step == OnboardingStep.Welcome;
        public bool IsLast => Step == OnboardingStep.Done;

        public bool CanAdvance => Step switch
        {
            OnboardingStep.Welcome => EulaAccepted,
            OnboardingStep.Game => !string.IsNullOrEmpty(Game),
            OnboardingStep.SignIn => SignedIn,
            // The download goes on in the background; only the file key has to be there first.
            OnboardingStep.Prepare => KeyReady && (PackSettled || PackStarted),
            _ => true,
        };

        /// <summary>Back is offered on Gra and Zaloguj; preparing and done only move forward.</summary>
        public bool CanGoBack => Step is OnboardingStep.Game or OnboardingStep.SignIn;

        public bool Advance()
        {
            if (!CanAdvance || IsLast) return false;
            Step++;
            return true;
        }

        public bool Back()
        {
            if (!CanGoBack) return false;
            Step--;
            return true;
        }

        /// <summary>Jump straight to a step that is already reachable (a click on a finished step in the rail).</summary>
        public bool GoTo(OnboardingStep target)
        {
            if (target >= Step || Step > OnboardingStep.SignIn) return false;
            Step = target;
            return true;
        }

        /// <summary>The server refused the sign-in while the key was fetched: back to Zaloguj, the only step that helps.</summary>
        public void BackToSignIn()
        {
            SignedIn = false;
            KeyFailed = false;
            Step = OnboardingStep.SignIn;
        }

        /// <summary>
        /// What closing the window means for a first run, as the old chain's exit codes: 2 legal terms not accepted,
        /// 1 not signed in, 3 no file key; 0 = setup is far enough to start the app.
        /// </summary>
        public int ExitCodeIfClosed
        {
            get
            {
                if (Mode == OnboardingMode.Rerun) return 0;
                if (!EulaAccepted) return 2;
                if (!SignedIn) return 1;
                if (!KeyReady) return 3;
                return 0;
            }
        }

        /// <summary>
        /// Finding the game in step 2 detects the dialogue area only when none is saved; a saved one (drawn by hand, or
        /// set on an earlier run) is replaced only when the user clicks "Ustaw automatycznie".
        /// </summary>
        public static bool ShouldAutoDetectRegion(bool savedRegionValid, bool userAsked) => userAsked || !savedRegionValid;

        /// <summary>
        /// Step 2's preview: the live frame once there is one to show, that is a frame is set, a capture of it exists for
        /// the picked game and the game is on screen (found running, or the player drew this frame for this game).
        /// Until then the picked game's sample line; the empty text only for a game without one.
        /// </summary>
        public static RegionPane PreviewPane(bool frameSet, bool pickedGameRunning, bool drawnJustNow, bool captured, bool hasSample) =>
            frameSet && captured && (pickedGameRunning || drawnJustNow) ? RegionPane.Live
            : hasSample ? RegionPane.Sample
            : RegionPane.Empty;

        /// <summary>
        /// Whether step 2 may capture the frame: always while the picked game runs (the picture stays current), and once
        /// for a frame the player drew for this game; never a desktop the game is not on.
        /// </summary>
        public static bool ShouldCapture(bool frameSet, bool pickedGameRunning, bool drawnHere, bool capturedHere) =>
            frameSet && (pickedGameRunning || (drawnHere && !capturedHere));

        /// <summary>A first run is due when no setup was ever completed or dismissed (2.3 and 2.4 users have one).</summary>
        public static bool IsFirstRunNeeded(bool setupCompleted, bool setupDismissed) => !setupCompleted && !setupDismissed;

        public static bool IsFirstRunNeeded() =>
            IsFirstRunNeeded(Config.Get("SetupCompleted", false), Config.Get("SetupDismissed", false));
    }

    /// <summary>Drawing the dialogue area by hand, before or after the main window exists.</summary>
    public static class RegionPicker
    {
        /// <summary>"x,y,w,h" in physical pixels clamped to the desktop, or null when cancelled.</summary>
        public static string Pick(Func<System.Windows.Rect, bool> overlapPredicate = null)
        {
            var rect = Screenshot.Screenshot.GetRegion(WarnWhen(overlapPredicate));
            if (rect.IsEmpty || double.IsInfinity(rect.Width) || double.IsNaN(rect.Width) || rect.Width < 1 || rect.Height < 1) return null;
            var desktop = System.Windows.Forms.SystemInformation.VirtualScreen;
            if (!CaptureRegionBounds.TryClamp((int)Math.Round(rect.X), (int)Math.Round(rect.Y), (int)Math.Round(rect.Width), (int)Math.Round(rect.Height),
                    desktop.Left, desktop.Top, desktop.Width, desktop.Height, out int x, out int y, out int w, out int h))
                return null;
            if (!HoldsDialogue(new System.Windows.Rect(x, y, w, h)))
            {
                TellTooSmall(owner: null); // the setup window is minimized while the picker is open
                return null;
            }
            return $"{x},{y},{w},{h}";
        }

        /// <summary>The outline is red while the frame is too small to be saved, or while <paramref name="overlap"/> says so.</summary>
        internal static Func<System.Windows.Rect, bool> WarnWhen(Func<System.Windows.Rect, bool> overlap) =>
            r => !HoldsDialogue(r) || overlap?.Invoke(r) == true;

        /// <summary>The player drew a frame and it was refused. A cancelled drawing says nothing.</summary>
        internal static void TellTooSmall(System.Windows.Window owner)
        {
            static string L(string key, string fallback) => System.Windows.Application.Current?.TryFindResource(key) as string ?? fallback;
            ModernDialog.Info(owner, L("Dialog_FrameTooSmall_Title", "That frame is too small"),
                L("Dialog_FrameTooSmall_Body", "Draw it again around the whole dialogue text. Nothing has changed for now."));
        }

        internal static bool HoldsDialogue(System.Windows.Rect r)
        {
            var screen = System.Windows.Forms.Screen.FromRectangle(
                new System.Drawing.Rectangle((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height)).Bounds;
            return CaptureRegionBounds.HoldsDialogue(r.Width, r.Height, Math.Min(screen.Width, screen.Height));
        }
    }
}
