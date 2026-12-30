using System;
using System.Collections.Generic;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Core.Monitors;
using GI_Subtitles.Services.Validation;

namespace GI_Subtitles.Views.Shell
{
    public enum OnboardingStep { Welcome = 0, Game = 1, SignIn = 2, Prepare = 3, Done = 4 }

    public enum OnboardingMode { FirstRun, Rerun }

    public enum RegionPane { Live, Sample, Empty }

    // Let players preview dialogue before signing in.
    // The download and indexing can finish after setup.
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
        public bool PackSettled { get; set; }
        public bool PackStarted { get; set; }
        public bool KeyFailed { get; set; }

        public int Index => (int)Step;
        public bool IsFirst => Step == OnboardingStep.Welcome;
        public bool IsLast => Step == OnboardingStep.Done;

        public bool CanAdvance => Step switch
        {
            OnboardingStep.Welcome => EulaAccepted,
            OnboardingStep.Game => !string.IsNullOrEmpty(Game),
            OnboardingStep.SignIn => SignedIn,
            // Only the file key must be ready. Downloads can continue in the background.
            OnboardingStep.Prepare => KeyReady && (PackSettled || PackStarted),
            _ => true,
        };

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

        // A server refusal during key provisioning requires a new sign-in.
        public void BackToSignIn()
        {
            SignedIn = false;
            KeyFailed = false;
            Step = OnboardingStep.SignIn;
        }

        // Startup exit codes are 0 for ready, 1 for no sign-in,
        // 2 for declined terms and 3 for a missing key.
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

        // Preserve a saved area unless the player requests automatic placement.
        public static bool ShouldAutoDetectRegion(bool savedRegionValid, bool userAsked) => userAsked || !savedRegionValid;

        // Show only a capture matching the current game and frame.
        // Otherwise prefer the game's sample to a blank preview.
        public static RegionPane PreviewPane(bool frameSet, bool pickedGameRunning, bool drawnJustNow, bool captured, bool hasSample) =>
            frameSet && captured && (pickedGameRunning || drawnJustNow) ? RegionPane.Live
            : hasSample ? RegionPane.Sample
            : RegionPane.Empty;

        // Capture while the selected game runs or once for a drawing made for that game.
        // Never sample an unrelated desktop.
        public static bool ShouldCapture(bool frameSet, bool pickedGameRunning, bool drawnHere, bool capturedHere) =>
            frameSet && (pickedGameRunning || (drawnHere && !capturedHere));

        // A completed or dismissed setup satisfies first run.
        public static bool IsFirstRunNeeded(bool setupCompleted, bool setupDismissed) => !setupCompleted && !setupDismissed;

        public static bool IsFirstRunNeeded() =>
            IsFirstRunNeeded(Config.Get("SetupCompleted", false), Config.Get("SetupDismissed", false));
    }

    public static class RegionPicker
    {
        // Save x,y,width,height in physical pixels clamped to the desktop.
        public static string Pick(Func<System.Windows.Rect, bool> overlapPredicate = null)
        {
            var rect = Screenshot.Screenshot.GetRegion(WarnWhen(overlapPredicate));
            if (rect.IsEmpty || double.IsInfinity(rect.Width) || double.IsNaN(rect.Width) || rect.Width < 1 || rect.Height < 1) return null;
            var desktop = DesktopState.VirtualScreen;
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
            var screen = Screen.FromRectangle(
                new System.Drawing.Rectangle((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height)).Bounds;
            return CaptureRegionBounds.HoldsDialogue(r.Width, r.Height, Math.Min(screen.Width, screen.Height));
        }
    }
}
