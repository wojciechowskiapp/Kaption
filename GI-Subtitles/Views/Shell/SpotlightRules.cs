using System;
using System.Collections.Generic;
using System.Linq;
using GI_Subtitles.Core.Config;

namespace GI_Subtitles.Views.Shell
{
    public sealed class SpotlightInputs
    {
        public bool SetupCompleted { get; init; }
        public bool OnboardingRanThisLaunch { get; init; }
        public bool Intro25Visible { get; init; }
        public bool WuWaPolishListed { get; init; }
        public bool WuWaComing { get; init; }
        public string WuWaGameVersion { get; init; }
        public bool WuWaSelected { get; init; }
        public bool SeenWuWa { get; init; }
        public bool SeenGuess { get; init; }
        public int ShowsWuWa { get; init; }
        public int ShowsGuess { get; init; }
        // The live listing includes only packs available to every player.
        public bool EndfieldPolishListed { get; init; }
        public bool EndfieldComing { get; init; }
        public string EndfieldGameVersion { get; init; }
        public bool EndfieldSelected { get; init; }
        public bool SeenEndfield { get; init; }
        public int ShowsEndfield { get; init; }
    }

    public enum SpotlightWuWaAction { None, Switch, OpenGamePage }

    public sealed record SpotlightRows(bool WuWa, SpotlightWuWaAction WuWaAction, string WuWaVersion, bool Guess)
    {
        public bool Endfield { get; init; }
        public string EndfieldVersion { get; init; }
        public bool Any => WuWa || Endfield || Guess;
        public static readonly SpotlightRows None = new(false, SpotlightWuWaAction.None, null, false);
    }

    // Retire each row independently on dismissal, use or the display limit.
    // Only advertise packs confirmed by the live listing.
    public static class SpotlightRules
    {
        public const int MaxShows = 3;

        public const string SeenWuWaKey = "Ui.Seen.WuWaPolish";
        public const string SeenGuessKey = "Ui.Seen.GuessGame";
        public const string ShowsWuWaKey = "Ui.Spotlight.Shows.WuWaPolish";
        public const string ShowsGuessKey = "Ui.Spotlight.Shows.GuessGame";
        public const string SeenEndfieldKey = "Ui.Seen.EndfieldPolish";
        public const string ShowsEndfieldKey = "Ui.Spotlight.Shows.EndfieldPolish";

        public static SpotlightRows Rows(SpotlightInputs i)
        {
            if (i == null || !i.SetupCompleted || i.OnboardingRanThisLaunch || i.Intro25Visible) return SpotlightRows.None;
            bool wuwa = i.WuWaPolishListed && !i.WuWaComing && !i.SeenWuWa && i.ShowsWuWa < MaxShows;
            bool guess = !i.SeenGuess && i.ShowsGuess < MaxShows;
            var action = !wuwa ? SpotlightWuWaAction.None : i.WuWaSelected ? SpotlightWuWaAction.OpenGamePage : SpotlightWuWaAction.Switch;
            // Never to a player who has the game selected,
            // and a launch that finds it selected retires the row for good.
            bool endfield = i.EndfieldPolishListed && !i.EndfieldComing && !i.EndfieldSelected && !i.SeenEndfield && i.ShowsEndfield < MaxShows;
            return new SpotlightRows(wuwa, action, wuwa ? i.WuWaGameVersion : null, guess)
            {
                Endfield = endfield,
                EndfieldVersion = endfield ? i.EndfieldGameVersion : null,
            };
        }

        public static bool HasPolishPack(IEnumerable<LatestPack> packs, string wireId, out string gameVersion)
        {
            var pack = packs?.FirstOrDefault(p => string.Equals(p.Game, wireId, StringComparison.OrdinalIgnoreCase)
                                                && string.Equals(p.Language, "pl", StringComparison.OrdinalIgnoreCase));
            gameVersion = pack == null ? null : ShortVersion(pack.GameVersion);
            return pack != null;
        }

        public static bool HasWuWaPolish(IEnumerable<LatestPack> packs, out string gameVersion) => HasPolishPack(packs, "wuwa", out gameVersion);

        public static bool HasEndfieldPolish(IEnumerable<LatestPack> packs, out string gameVersion) => HasPolishPack(packs, "endfield", out gameVersion);

        public static string ShortVersion(string v)
        {
            if (string.IsNullOrWhiteSpace(v)) return null;
            string[] parts = v.Trim().Split('.');
            return parts.Length == 3 && parts[2] == "0" ? parts[0] + "." + parts[1] : v.Trim();
        }

        public static SpotlightInputs FromConfig(SpotlightInputs live) => new()
        {
            SetupCompleted = live.SetupCompleted,
            OnboardingRanThisLaunch = live.OnboardingRanThisLaunch,
            Intro25Visible = live.Intro25Visible,
            WuWaPolishListed = live.WuWaPolishListed,
            WuWaComing = live.WuWaComing,
            WuWaGameVersion = live.WuWaGameVersion,
            WuWaSelected = live.WuWaSelected,
            SeenWuWa = Config.Get(SeenWuWaKey, false),
            SeenGuess = Config.Get(SeenGuessKey, false),
            ShowsWuWa = Config.Get(ShowsWuWaKey, 0),
            ShowsGuess = Config.Get(ShowsGuessKey, 0),
            EndfieldPolishListed = live.EndfieldPolishListed,
            EndfieldComing = live.EndfieldComing,
            EndfieldGameVersion = live.EndfieldGameVersion,
            EndfieldSelected = live.EndfieldSelected,
            SeenEndfield = Config.Get(SeenEndfieldKey, false),
            ShowsEndfield = Config.Get(ShowsEndfieldKey, 0),
        };

        public static void MarkSeen(bool wuwa, bool guess, bool endfield = false)
        {
            if (wuwa) Config.Set(SeenWuWaKey, true);
            if (guess) Config.Set(SeenGuessKey, true);
            if (endfield) Config.Set(SeenEndfieldKey, true);
        }

        // Count each visible row once per launch.
        public static void CountShown(SpotlightRows rows)
        {
            if (rows.WuWa) Config.Set(ShowsWuWaKey, Config.Get(ShowsWuWaKey, 0) + 1);
            if (rows.Guess) Config.Set(ShowsGuessKey, Config.Get(ShowsGuessKey, 0) + 1);
            if (rows.Endfield) Config.Set(ShowsEndfieldKey, Config.Get(ShowsEndfieldKey, 0) + 1);
        }

        public static (double Endfield, double Guess) RowGaps(bool wuwa, bool endfield, bool guess) =>
            (wuwa && endfield ? 14 : 0, (wuwa || endfield) && guess ? 14 : 0);
    }
}
