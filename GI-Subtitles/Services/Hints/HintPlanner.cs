using System;
using GI_Subtitles.Services.Notices;
using GI_Subtitles.Views.Shell;

namespace GI_Subtitles.Services.Hints
{
    public enum HintShowing
    {
        None,
        Echo,
        Tip,
        WelcomeSheet,
        AskedSheet,
        PinnedSheet,
    }

    public enum HintRequest
    {
        None,
        SubtitlesHidden,
        SubtitlesBack,
        TranslationStopped,
        HintsSwitchedOff,
        Sheet,
    }

    public enum HintAction
    {
        Keep,
        Show,
        Hide,
    }

    // Zero duration means a pinned sheet stays up or a tip uses its text's reading time.
    public readonly record struct HintDecision(HintAction Action, HintShowing What = HintShowing.None, HintEntry Entry = null, double Seconds = 0)
    {
        public static HintDecision Keep => default;
        public static HintDecision Hide => new(HintAction.Hide);
        public static HintDecision Show(HintShowing what, double seconds = 0) => new(HintAction.Show, what, null, seconds);
        public static HintDecision Show(HintShowing what, HintEntry entry) => new(HintAction.Show, what, entry, entry.Seconds);
    }

    public enum HintCheckAnswer
    {
        Cannot,
        // Delay the balloon while the card can still show the message or the player is reading it.
        Later,
        /// <summary>The card said it in this run, long enough to be read: no balloon.</summary>
        Shown,
    }

    public readonly record struct HintSignals
    {
        public bool Enabled { get; init; }
        public bool Pinned { get; init; }
        // E2E runs hide hints unless explicitly enabled.
        public bool Blocked { get; init; }
        public bool Translating { get; init; }
        public bool GameInFront { get; init; }
        // Only the answers card, quick translation, picker, fix window,
        // overlap warning and dialogs count as blocking windows.
        public bool OwnWindowUp { get; init; }
        public HintShowing Showing { get; init; }
        public HintEntry ShowingEntry { get; init; }
        // Wait for the tip to finish fading before allowing its tray balloon.
        public HintEntry LeavingEntry { get; init; }
        public HintRequest Request { get; init; }
        // Hidden translated lines still mean someone is speaking. A ready message does not.
        public bool LineUp { get; init; }
        /// <summary>Seconds since the last such line left; null when there was none in this run.</summary>
        public double? SecondsSinceLine { get; init; }
        // Only a shortcut starts this timer. Hiding subtitles in the app leaves it unset.
        public double? HiddenByKeySeconds { get; init; }
        /// <summary>Seconds since a line was last matched in this run; null when none was.</summary>
        public double? SecondsSinceLineMatched { get; init; }
        public int LinesShown { get; init; }
        // Use the Start card's visible checks so advice agrees.
        // Exclusive full screen independently prevents drawing.
        public SessionCheckKind Check { get; init; }
        /// <summary>Reads wait because the game's window cannot carry the dialogue frame (too small, off the screen).</summary>
        public Services.Detection.AreaHold AreaHold { get; init; }
        public bool TeachingOn { get; init; }
        public HintBindings Bindings { get; init; }
    }

    public sealed record HintRun(DateTimeOffset StartedAt)
    {
        public bool WelcomeShown { get; init; }
        public bool NoDialogueShown { get; init; }
        public bool NoMatchShown { get; init; }
        // One bit per held-read reason already explained this run.
        public int AreaHeldSaid { get; init; }
        public int SubtitlesHiddenTips { get; init; }
        public DateTimeOffset? SubtitlesHiddenTipAt { get; init; }
        // Even unread attempts count toward the per-run limit.
        public int TeachingTries { get; init; }
        // Once the tray takes a check, suppress the same advice on the card for this run.
        public int ChecksLeftToTray { get; init; }

        public bool LeftToTray(SessionCheckKind kind) => (ChecksLeftToTray & (1 << (int)kind)) != 0;

        public static HintRun Start(DateTimeOffset now) => new(now);
    }

    // Prioritize key feedback, missing-line explanations, welcome, teaching tips and finally the pinned sheet.
    // Only direct feedback interrupts a message. Never spend the automatic allowance unseen in exclusive full screen.
    public static class HintPlanner
    {
        public const double WelcomeSeconds = 12, FirstWelcomeSeconds = 20, AskedSeconds = 10;
        // A welcome sheet that times out waiting for a quiet foreground game costs no day.
        public const double WelcomeWaitSeconds = 60;
        // Count only after the player has had time to read the card.
        public const double CountsAfterSeconds = 3;
        // Wait longer than the longest competing card, the 20-second welcome sheet.
        public const double CheckWaitSeconds = 30;
        public const double QuietSeconds = 2;
        // A recent match counts as speech even when subtitles are hidden.
        public const double JustMatchedSeconds = 3;
        public const double HiddenBeforeTipSeconds = 60, HiddenTipGapSeconds = 600;
        public const int HiddenTipsPerRun = 2;
        public const double QuickTranslateAfterSeconds = 180, QuickTranslateNoLineSeconds = 90;
        public const int FixLineAfterLines = 30;
        public const double FixLineFromSeconds = 3, FixLineToSeconds = 10;
        public const int TeachingShowsEver = 2;
        // Limit attempts too, or interrupted tips could flash at every pause in dialogue.
        public const int TeachingTriesPerRun = 2;
        public static readonly TimeSpan TeachingGap = TimeSpan.FromDays(1);

        public static HintDecision Next(in HintSignals s, HintState state, HintRun run, DateTimeOffset now)
        {
            ArgumentNullException.ThrowIfNull(state);
            bool up = s.Showing != HintShowing.None;
            if (s.Blocked) return up ? HintDecision.Hide : HintDecision.Keep;

            if (Reply(s) is HintDecision reply) return reply;

            // The session check's word for exclusive full screen: the tray keeps that one.
            bool unseen = s.Check == SessionCheckKind.FullScreen;
            switch (s.Showing)
            {
                case HintShowing.Echo:
                    return HintDecision.Keep; // four seconds at most, never cut short
                case HintShowing.AskedSheet:
                    return s.OwnWindowUp ? HintDecision.Hide : HintDecision.Keep;
                case HintShowing.WelcomeSheet:
                case HintShowing.Tip:
                    // Hide automatic cards when speech resumes to avoid moving them mid-read.
                    // The hidden-subtitles tip stays relevant.
                    bool aboutThisLine = ReferenceEquals(s.ShowingEntry, HintCatalog.TipSubtitlesHidden);
                    return s.Enabled && s.GameInFront && !s.OwnWindowUp && !unseen && (!s.LineUp || aboutThisLine)
                        ? HintDecision.Keep
                        : HintDecision.Hide;
            }

            // A pinned sheet returns after a tip.
            if (!s.Enabled || !s.GameInFront || s.OwnWindowUp || !s.Translating || run == null || unseen)
                return up ? HintDecision.Hide : HintDecision.Keep;

            if (OnItsOwn(s, state, run, now) is HintDecision own) return own;
            if (s.Pinned && HintCatalog.HasRows(s.Bindings))
                return up ? HintDecision.Keep : HintDecision.Show(HintShowing.PinnedSheet);
            return up ? HintDecision.Hide : HintDecision.Keep;
        }

        private static HintDecision? Reply(in HintSignals s)
        {
            switch (s.Request)
            {
                case HintRequest.HintsSwitchedOff:
                    // The answer to a button on the card itself: it shows where the card was, although hints are now off.
                    return HintDecision.Show(HintShowing.Echo, HintCatalog.EchoHintsOff);
                case HintRequest.Sheet:
                    // Asked for: whatever is in front, and also with hints switched off.
                    return !s.OwnWindowUp && HintCatalog.HasRows(s.Bindings) ? HintDecision.Show(HintShowing.AskedSheet, AskedSeconds) : null;
                case HintRequest.SubtitlesHidden: return Echo(s, HintCatalog.EchoSubtitlesHidden);
                case HintRequest.SubtitlesBack: return Echo(s, HintCatalog.EchoSubtitlesBack);
                case HintRequest.TranslationStopped: return Echo(s, HintCatalog.EchoStopped);
                default: return null;
            }
        }

        private static HintDecision? Echo(in HintSignals s, HintEntry echo) =>
            s.Enabled && s.GameInFront && s.Bindings.Allows(echo) ? HintDecision.Show(HintShowing.Echo, echo) : null;

        private static HintDecision? OnItsOwn(in HintSignals s, HintState state, HintRun run, DateTimeOffset now)
        {
            if (s.HiddenByKeySeconds >= HiddenBeforeTipSeconds && s.SecondsSinceLineMatched <= JustMatchedSeconds
                && s.Bindings.Allows(HintCatalog.TipSubtitlesHidden) && HiddenTipAllowed(s, run, now))
                return HintDecision.Show(HintShowing.Tip, HintCatalog.TipSubtitlesHidden);
            if (s.LineUp || s.SecondsSinceLine < QuietSeconds) return null;
            double intoRun = (now - run.StartedAt).TotalSeconds;
            string today = NoticeGate.DayOf(now);

            // Explain a blocked frame first. Advice about dialogue or language
            // would be misleading until reading resumes.
            if (HeldTip(s, run) is HintEntry heldTip) return HintDecision.Show(HintShowing.Tip, heldTip);
            if (s.AreaHold == Services.Detection.AreaHold.None && SessionTip(s, run) is HintEntry sessionTip) return HintDecision.Show(HintShowing.Tip, sessionTip);

            // A pinned sheet already serves as the welcome.
            if (!s.Pinned && !run.WelcomeShown && intoRun <= WelcomeWaitSeconds && state.WelcomeDays.Count < state.WelcomeLimit
                && !state.WelcomeShownOn(today) && HintCatalog.HasRows(s.Bindings))
                return HintDecision.Show(HintShowing.WelcomeSheet, state.WelcomeDays.Count == 0 ? FirstWelcomeSeconds : WelcomeSeconds);

            // Skip teaching shortcuts that cannot work while the pack fails to match the game's text.
            if (s.TeachingOn && s.Check != SessionCheckKind.NoMatch && !run.WelcomeShown && run.TeachingTries < TeachingTriesPerRun
                && !TeachingTipShownOn(state, today))
                foreach (HintEntry tip in HintCatalog.TeachingTips)
                    if (TeachingTipDue(tip, s, state, intoRun, today, now)) return HintDecision.Show(HintShowing.Tip, tip);
            return null;
        }

        public static HintEntry HeldTip(in HintSignals s, HintRun run)
        {
            if (s.AreaHold == Services.Detection.AreaHold.None || (run.AreaHeldSaid & (1 << (int)s.AreaHold)) != 0) return null;
            HintEntry tip = s.AreaHold == Services.Detection.AreaHold.TooSmall ? HintCatalog.TipAreaHeldSmall : HintCatalog.TipAreaHeldOff;
            return s.Bindings.Allows(tip) ? tip : null;
        }

        private static HintEntry SessionTip(in HintSignals s, HintRun run) =>
            run.LeftToTray(s.Check) || CheckSaid(run, s.Check) ? null : TipFor(s.Check);

        public static HintEntry TipFor(SessionCheckKind kind) => kind switch
        {
            SessionCheckKind.NoMatch => HintCatalog.TipNoMatch,
            SessionCheckKind.NoDialogue => HintCatalog.TipNoDialogue,
            _ => null,
        };

        private static bool CheckSaid(HintRun run, SessionCheckKind kind) => kind switch
        {
            SessionCheckKind.NoMatch => run.NoMatchShown,
            SessionCheckKind.NoDialogue => run.NoDialogueShown,
            _ => false,
        };

        // A session check goes to the card or the tray, never both.
        public static HintCheckAnswer CheckAnswer(SessionCheckKind kind, in HintSignals s, HintRun run, bool noPlace, double waitedSeconds)
        {
            HintEntry tip = TipFor(kind);
            if (tip == null) return HintCheckAnswer.Cannot;
            // Reads wait for the game's window: the balloon says nothing about the game's text until they run again.
            if (!s.Blocked && s.AreaHold != Services.Detection.AreaHold.None) return HintCheckAnswer.Later;
            // Never repeat a message the player read, even if the card later failed or was disabled.
            if (run != null && CheckSaid(run, kind)) return HintCheckAnswer.Shown;
            // An unread or fading card delays its balloon without permanently silencing it.
            // A failed card cannot count a read, so let the tray take over.
            bool onScreen = (s.Showing == HintShowing.Tip && ReferenceEquals(s.ShowingEntry, tip)) || ReferenceEquals(s.LeavingEntry, tip);
            if (!s.Blocked && onScreen) return HintCheckAnswer.Later;
            if (s.Blocked || !s.Enabled || !s.Translating || run == null || run.LeftToTray(kind)) return HintCheckAnswer.Cannot;
            // Fall back to the tray if the game stays in the background too long.
            return noPlace || waitedSeconds >= CheckWaitSeconds ? HintCheckAnswer.Cannot : HintCheckAnswer.Later;
        }

        /// <summary>The balloon has this check now: the card keeps quiet about it for the rest of the run.</summary>
        public static HintRun CheckLeftToTray(HintRun run, SessionCheckKind kind) =>
            run == null || TipFor(kind) == null ? run : run with { ChecksLeftToTray = run.ChecksLeftToTray | (1 << (int)kind) };

        // Repeat only after the player responded and hid subtitles again at least ten minutes later.
        private static bool HiddenTipAllowed(in HintSignals s, HintRun run, DateTimeOffset now)
        {
            if (run.SubtitlesHiddenTips == 0) return true;
            if (run.SubtitlesHiddenTips >= HiddenTipsPerRun || run.SubtitlesHiddenTipAt is not DateTimeOffset at) return false;
            double sinceTip = (now - at).TotalSeconds;
            return sinceTip >= HiddenTipGapSeconds && s.HiddenByKeySeconds < sinceTip;
        }

        private static bool TeachingTipShownOn(HintState state, string day)
        {
            foreach (HintEntry tip in HintCatalog.TeachingTips)
                if (state.Tip(tip.Id).Last is DateTimeOffset last && NoticeGate.DayOf(last) == day) return true;
            return false;
        }

        private static bool TeachingTipDue(HintEntry tip, in HintSignals s, HintState state, double intoRun, string today, DateTimeOffset now)
        {
            HintTipRecord shown = state.Tip(tip.Id);
            if (shown.Count >= TeachingShowsEver || state.KeyUsed(tip.KeyId) || !s.Bindings.Allows(tip)) return false;
            if (shown.Last is DateTimeOffset last && now - last < TeachingGap) return false;
            if (ReferenceEquals(tip, HintCatalog.TipQuickTranslate))
                return intoRun >= QuickTranslateAfterSeconds && (s.SecondsSinceLine ?? intoRun) >= QuickTranslateNoLineSeconds;
            // Fixing a line is for a player who has read a few: not on the first day, and right after a line has gone.
            if (ReferenceEquals(tip, HintCatalog.TipFixLine))
                return string.CompareOrdinal(today, state.Since) > 0 && s.LinesShown >= FixLineAfterLines
                    && s.SecondsSinceLine is >= FixLineFromSeconds and <= FixLineToSeconds;
            return false; // a tip without a moment of its own is never due
        }

        // Closing counts as reading. Dismiss teaching tips permanently
        // and explanations only for this run.
        public static (HintState State, HintRun Run) Closed(HintShowing what, HintEntry entry, HintState state, HintRun run, DateTimeOffset now)
        {
            ArgumentNullException.ThrowIfNull(state);
            return what == HintShowing.Tip && entry?.Kind == HintEntryKind.TeachingTip
                ? (state.WithTipOver(entry.Id, now), run)
                : Stayed(what, entry, state, run, now);
        }

        // Hiding or unpinning a sheet suppresses this run's welcome without spending a welcome day.
        public static HintRun SheetDismissed(HintRun run) => run == null ? null : run with { WelcomeShown = true };

        // An appearance uses one teaching attempt. Count the hidden-subtitles tip
        // immediately because a key can answer it at once.
        public static HintRun Shown(HintDecision decision, HintRun run, DateTimeOffset now)
        {
            if (run == null || decision.Action != HintAction.Show || decision.What != HintShowing.Tip || decision.Entry is not HintEntry tip)
                return run;
            if (tip.Kind == HintEntryKind.TeachingTip) return run with { TeachingTries = run.TeachingTries + 1 };
            if (ReferenceEquals(tip, HintCatalog.TipSubtitlesHidden))
                return run with { SubtitlesHiddenTips = run.SubtitlesHiddenTips + 1, SubtitlesHiddenTipAt = now };
            return run;
        }

        // Never count a card on the tick that removes it.
        // A late tick may follow a lock or a switch away from the game.
        public static bool CountsNow(in HintDecision decision, double upSeconds) =>
            decision.Action == HintAction.Keep && upSeconds >= CountsAfterSeconds;

        // Reading spends a welcome day or teaching appearance, or marks an explanation as given for this run.
        // Return the same object when nothing changed so the caller can skip saving.
        public static (HintState State, HintRun Run) Stayed(HintShowing what, HintEntry entry, HintState state, HintRun run, DateTimeOffset now)
        {
            ArgumentNullException.ThrowIfNull(state);
            switch (what)
            {
                case HintShowing.WelcomeSheet:
                    return (state.WithWelcomeOn(NoticeGate.DayOf(now)), run == null ? null : run with { WelcomeShown = true });
                case HintShowing.Tip when entry is HintEntry tip:
                    if (tip.Kind == HintEntryKind.TeachingTip) return (state.WithTipShown(tip.Id, now), run);
                    if (run == null) return (state, null);
                    if (ReferenceEquals(tip, HintCatalog.TipNoMatch)) return (state, run with { NoMatchShown = true });
                    if (ReferenceEquals(tip, HintCatalog.TipNoDialogue)) return (state, run with { NoDialogueShown = true });
                    if (ReferenceEquals(tip, HintCatalog.TipAreaHeldSmall))
                        return (state, run with { AreaHeldSaid = run.AreaHeldSaid | (1 << (int)Services.Detection.AreaHold.TooSmall) });
                    if (ReferenceEquals(tip, HintCatalog.TipAreaHeldOff))
                        return (state, run with { AreaHeldSaid = run.AreaHeldSaid | (1 << (int)Services.Detection.AreaHold.OffScreen) });
                    return (state, run);
                default:
                    return (state, run);
            }
        }
    }
}
