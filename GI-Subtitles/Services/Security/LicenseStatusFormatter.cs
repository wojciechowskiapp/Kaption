using System;

namespace GI_Subtitles.Services.Security
{
    /// <summary>
    /// The server encodes lifetime as 36,500 days.
    /// A 20-year cutoff leaves room for stacked renewals.
    /// </summary>
    public static class LicenseStatusFormatter
    {
        private static readonly TimeSpan LifetimeThreshold = TimeSpan.FromDays(365 * 20);

        public static string ShortLabel(ActivationData activation)
        {
            if (activation == null) return "Signed out";

            string tier = activation.EffectiveTier ?? activation.Tier ?? "free";

            if (!IsPaid(tier))
            {
                if (string.Equals(tier, "free_beta", StringComparison.OrdinalIgnoreCase))
                    return "Free beta";
                if (string.Equals(tier, "admin", StringComparison.OrdinalIgnoreCase))
                    return "Admin";
                return "Free";
            }

            DateTime? paidUntil = activation.PaidUntilUtc;
            if (!paidUntil.HasValue)
            {
                // A paid base tier can have no expiry date.
                return "Pro";
            }

            TimeSpan remaining = paidUntil.Value - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                return "Pro (expired)";

            if (remaining >= LifetimeThreshold)
                return "Pro — Lifetime";

            int daysLeft = (int)Math.Ceiling(remaining.TotalDays);
            if (daysLeft <= 1)
                return "Pro — expires today";
            if (daysLeft == 1)
                return "Pro — 1 day left";
            return $"Pro — {daysLeft} days left";
        }

        public static string Tooltip(ActivationData activation)
        {
            if (activation == null) return string.Empty;
            string label = ShortLabel(activation);
            string email = activation.Email ?? "(no email)";

            DateTime? paidUntil = activation.PaidUntilUtc;
            if (paidUntil.HasValue && (paidUntil.Value - DateTime.UtcNow) < LifetimeThreshold)
            {
                // Show the renewal date for time-limited grants.
                return $"Kaption — {label}\n{email}\nExpires {paidUntil.Value.ToLocalTime():yyyy-MM-dd}";
            }
            return $"Kaption — {label}\n{email}";
        }

        /// <summary>
        /// Use for display only. Protected endpoints authorize access on the server.
        /// </summary>
        public static bool IsPaid(string tier)
        {
            if (string.IsNullOrEmpty(tier)) return false;
            return string.Equals(tier, "paid", StringComparison.OrdinalIgnoreCase)
                || string.Equals(tier, "admin", StringComparison.OrdinalIgnoreCase);
        }
    }
}
