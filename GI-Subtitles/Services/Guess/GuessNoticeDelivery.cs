using System;
using GI_Subtitles.Services.Notices;

namespace GI_Subtitles.Services.Guess
{
    public enum GuessDeliveryStep
    {
        Idle,
        ShowBalloon,
        /// <summary>The notice is from an earlier day: no balloon any more; the strip keeps it until the next read.</summary>
        Expired,
        Disabled,
        /// <summary>A notice already reached the player today: no balloon; the strip keeps it.</summary>
        CappedToday,
        /// <summary>Subtitles run, a game is in front or Windows says not now: ask again later.</summary>
        Wait,
    }

    public sealed record GuessDeliveryDecision(GuessDeliveryStep Step, GuessGateResult Gate);

    // Advance baselines only after a balloon is shown or the player acts on the strip.
    // A visible Settings window alone does not mean the player saw the notice.
    public sealed class GuessNoticeDelivery
    {
        public GuessStanding Standing { get; private set; }

        public GuessNotice Notice { get; private set; }

        public bool Undelivered { get; private set; }

        /// <summary>The local day the notice was found on; its balloon is only shown that day.</summary>
        public string PendingDay { get; private set; }

        public GuessOvertakeRule.Outcome LastOutcome { get; private set; }

        // A new read replaces the strip, clearing it when there is no candidate.
        public GuessBaselines Read(GuessBaselines baselines, GuessStanding standing, string gameBoard, string today,
                                   Func<GuessOvertake, GuessNotice> build, out GuessOvertake candidate) =>
            Read(baselines, standing, gameBoard, today, null, build, out candidate);

        public GuessBaselines Read(GuessBaselines baselines, GuessStanding standing, string gameBoard, string today, string lastShownDay,
                                   Func<GuessOvertake, GuessNotice> build, out GuessOvertake candidate)
        {
            candidate = null;
            if (standing == null) return baselines ?? GuessBaselines.Empty;
            Standing = standing;
            var outcome = GuessOvertakeRule.Evaluate(baselines, standing, gameBoard, lastShownDay);
            LastOutcome = outcome;
            candidate = outcome.Candidate;
            GuessNotice notice = candidate == null ? null : build?.Invoke(candidate);
            if (notice == null)
            {
                Clear();
                return outcome.Baselines;
            }
            Notice = notice;
            Undelivered = true;
            PendingDay = today;
            return outcome.Baselines;
        }

        public GuessDeliveryDecision Next(string today, bool enabled, string lastShownDay, bool translating, bool gameInFront, int quns)
        {
            if (Notice == null || !Undelivered) return new GuessDeliveryDecision(GuessDeliveryStep.Idle, GuessGateResult.Show);
            if (!enabled) return new GuessDeliveryDecision(GuessDeliveryStep.Disabled, GuessGateResult.Disabled);
            if (!string.Equals(today, PendingDay, StringComparison.Ordinal))
                return new GuessDeliveryDecision(GuessDeliveryStep.Expired, GuessGateResult.Show);
            var gate = GuessNoticeGate.Check(true, lastShownDay, today, translating, gameInFront, quns);
            return gate switch
            {
                GuessGateResult.Show => new GuessDeliveryDecision(GuessDeliveryStep.ShowBalloon, gate),
                GuessGateResult.ShownToday => new GuessDeliveryDecision(GuessDeliveryStep.CappedToday, gate),
                _ => new GuessDeliveryDecision(GuessDeliveryStep.Wait, gate),
            };
        }

        // Reaching the shared daily limit leaves the notice on the strip.
        public GuessDeliveryDecision Next(string today, bool enabled, NoticeGateResult gate)
        {
            if (Notice == null || !Undelivered) return new GuessDeliveryDecision(GuessDeliveryStep.Idle, GuessGateResult.Show);
            if (!enabled || gate == NoticeGateResult.Disabled) return new GuessDeliveryDecision(GuessDeliveryStep.Disabled, GuessGateResult.Disabled);
            if (!string.Equals(today, PendingDay, StringComparison.Ordinal))
                return new GuessDeliveryDecision(GuessDeliveryStep.Expired, GuessGateResult.Show);
            return gate switch
            {
                NoticeGateResult.Show => new GuessDeliveryDecision(GuessDeliveryStep.ShowBalloon, GuessGateResult.Show),
                NoticeGateResult.KindShownToday or NoticeGateResult.CapReached => new GuessDeliveryDecision(GuessDeliveryStep.CappedToday, GuessGateResult.ShownToday),
                NoticeGateResult.Translating => new GuessDeliveryDecision(GuessDeliveryStep.Wait, GuessGateResult.Translating),
                NoticeGateResult.GameInFront => new GuessDeliveryDecision(GuessDeliveryStep.Wait, GuessGateResult.GameInFront),
                _ => new GuessDeliveryDecision(GuessDeliveryStep.Wait, GuessGateResult.WindowsBusy),
            };
        }

        // Reset the selected, global and notified boards from the latest read.
        // Keep the strip until the next read.
        public GuessBaselines Delivered(GuessBaselines baselines, string gameBoard)
        {
            Undelivered = false;
            return GuessOvertakeRule.Delivered(baselines, Standing, gameBoard, Notice?.Board);
        }

        /// <summary>The player opened the ranking (balloon or strip): re-base as for a delivery, then clear the strip.</summary>
        public GuessBaselines LobbyOpened(GuessBaselines baselines, string gameBoard)
        {
            var rebased = GuessOvertakeRule.Delivered(baselines, Standing, gameBoard, Notice?.Board);
            Clear();
            return rebased;
        }

        public void Clear()
        {
            Notice = null;
            Undelivered = false;
            PendingDay = null;
        }
    }
}
