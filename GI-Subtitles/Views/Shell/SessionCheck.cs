using GI_Subtitles.Services.Detection;

namespace GI_Subtitles.Views.Shell
{
    // Stronger evidence replaces a general diagnosis.
    // Never downgrade a warning on the next refresh alone.
    public enum SessionCheckKind
    {
        None = 0,
        NoDialogue = 1,
        NoMatch = 2,
        FullScreen = 3,
    }

    // Each game sets its own thresholds. Zero disables a check.
    public readonly record struct SessionCheckThresholds(int BlackSeconds, int UnmatchedReads, int QuietSeconds)
    {
        public static SessionCheckThresholds From(GameRegionProfile profile) =>
            new(profile.CheckBlackSeconds, profile.CheckUnmatchedReads, profile.CheckQuietSeconds);
    }

    // A black cloud stream cannot establish local fullscreen mode.
    public readonly record struct SessionCheckContext(bool Translating, bool LocalGameWindow, bool FirstLinePending);

    // A new match clears the warning.
    // Any newly recognized text proves capture works, even without a match.
    public readonly record struct SessionCheckState(SessionCheckKind Kind, int HitsAtRaise, int Dismissed, int ReadsAtRaise = 0)
    {
        public bool IsDismissed(SessionCheckKind kind) => (Dismissed & (1 << (int)kind)) != 0;

        // Acting on a warning dismisses it for the rest of this translation session.
        public SessionCheckState Dismiss() =>
            Kind == SessionCheckKind.None ? this : new SessionCheckState(SessionCheckKind.None, 0, Dismissed | (1 << (int)Kind));
    }

    public static class SessionCheckModel
    {
        public static SessionCheckState Next(SessionCheckState current, in SessionEvidenceSnapshot e,
                                             SessionCheckThresholds t, SessionCheckContext c)
        {
            if (!c.Translating) return default;

            SessionCheckKind kind = current.Kind;
            int hits = e.MatchedReads + e.PackHits;
            if (kind != SessionCheckKind.None && (hits > current.HitsAtRaise || Disproved(current, e, t, c)))
                kind = SessionCheckKind.None;

            SessionCheckKind found = Evidence(e, t, c);
            if (found > kind && !current.IsDismissed(found))
                return new SessionCheckState(found, hits, current.Dismissed, e.TextReads);
            return kind == current.Kind ? current : new SessionCheckState(kind, 0, current.Dismissed);
        }

        public static SessionCheckKind Evidence(in SessionEvidenceSnapshot e, SessionCheckThresholds t, SessionCheckContext c)
        {
            // A splash can precede fullscreen.
            // A fade to black after dialogue has already matched is part of the game.
            if (t.BlackSeconds > 0 && c.LocalGameWindow && e.MatchedReads + e.PackHits == 0 && e.BlackSeconds >= t.BlackSeconds)
                return SessionCheckKind.FullScreen;
            if (t.UnmatchedReads > 0 && e.UnmatchedRun >= t.UnmatchedReads)
                return SessionCheckKind.NoMatch;
            if (t.QuietSeconds > 0 && c.FirstLinePending && e.InFrontSeconds >= t.QuietSeconds && e.DialogueReads + e.PackHits == 0)
                return SessionCheckKind.NoDialogue;
            return SessionCheckKind.None;
        }

        private static bool Disproved(SessionCheckState shown, in SessionEvidenceSnapshot e, SessionCheckThresholds t, SessionCheckContext c) => shown.Kind switch
        {
            // Require as much uninterrupted picture as the black interval that raised the warning.
            // A single transition frame can flicker through, but any recognized text proves capture works.
            SessionCheckKind.FullScreen => e.PictureSeconds >= t.BlackSeconds || e.TextReads > shown.ReadsAtRaise || !c.LocalGameWindow,
            SessionCheckKind.NoDialogue => e.DialogueReads + e.PackHits > 0 || !c.FirstLinePending,
            _ => false,
        };
    }
}
