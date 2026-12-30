using System;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Services.Stamina
{
    public enum StaminaVerdict
    {
        AsExpected,
        Accepted,
        Waiting,
    }

    public enum StaminaChange
    {
        None,
        First,
        Spent,
        Refilled,
        Corrected,
    }

    // Accept expected readings immediately. Confirm other values across samples, using the refill threshold for larger gains.
    // A confirmed point arriving between samples establishes the next regeneration time.
    public sealed class StaminaTracker
    {
        private readonly GameStamina _stamina;
        private readonly int _confirmations, _refillConfirmations;
        private readonly TimeSpan _agreeWithin;

        private int _candidateBase, _candidateValue, _candidateLooks;
        private DateTimeOffset _candidateAt;
        private DateTimeOffset? _candidateTickAt;
        private int? _seenValue;
        private DateTimeOffset _seenAt;

        public StaminaReading Reading { get; private set; }

        public StaminaChange LastChange { get; private set; }

        public DateTimeOffset? LastSeenAt => _seenValue.HasValue ? _seenAt : null;

        // Only nearby samples can confirm each other or establish when a point arrived.
        public StaminaTracker(GameStamina stamina, int confirmations, int refillConfirmations, TimeSpan agreeWithin, StaminaReading known = null)
        {
            _stamina = stamina ?? throw new ArgumentNullException(nameof(stamina));
            _confirmations = Math.Max(1, confirmations);
            _refillConfirmations = Math.Max(_confirmations, refillConfirmations);
            _agreeWithin = agreeWithin;
            Reading = known;
        }

        public StaminaVerdict Offer(int value, DateTimeOffset now)
        {
            int? expected = Reading == null ? null : StaminaClock.ValueAt(_stamina, Reading, now);
            if (expected == value)
            {
                _candidateLooks = 0;
                Saw(value, now);
                return StaminaVerdict.AsExpected;
            }

            // Agrees with the candidate: its value again, or the single point regeneration can add meanwhile.
            bool recent = _candidateLooks > 0 && now - _candidateAt <= _agreeWithin;
            bool same = recent && value == _candidateValue;
            bool onePointMore = recent && value == _candidateValue + 1 && value == _candidateBase + 1 && value <= _stamina.Max;
            if (same || onePointMore)
            {
                _candidateLooks++;
                if (onePointMore) _candidateTickAt = now;
            }
            else
            {
                _candidateBase = value;
                _candidateLooks = 1;
                // One point more than the value on screen moments ago: a point arriving, if the next looks agree.
                bool arrived = _seenValue.HasValue && value == _seenValue.Value + 1 && value <= _stamina.Max && now - _seenAt <= _agreeWithin;
                _candidateTickAt = arrived ? now : null;
            }
            _candidateValue = value;
            _candidateAt = now;

            // Above what regeneration explains (one point of slack for the unknown moment within the interval): a refill.
            bool refill = expected.HasValue && value > expected.Value + 1;
            if (_candidateLooks < (refill ? _refillConfirmations : _confirmations)) return StaminaVerdict.Waiting;

            // One point either way is the unknown moment within the interval, not spending: nothing costs one point.
            LastChange = !expected.HasValue ? StaminaChange.First
                : refill ? StaminaChange.Refilled
                : value < expected.Value - 1 ? StaminaChange.Spent
                : StaminaChange.Corrected;
            double nextIn = _candidateTickAt is DateTimeOffset tick
                ? Math.Clamp(_stamina.RegenSeconds - (now - tick).TotalSeconds, 1, _stamina.RegenSeconds)
                : StaminaClock.UnknownPhase(_stamina);
            Reading = new StaminaReading(value, now, nextIn);
            _candidateLooks = 0;
            Saw(value, now);
            return StaminaVerdict.Accepted;
        }

        private void Saw(int value, DateTimeOffset now)
        {
            _seenValue = value;
            _seenAt = now;
        }
    }
}
