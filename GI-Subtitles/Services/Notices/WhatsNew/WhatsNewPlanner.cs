using System;
using System.Collections.Generic;
using System.Linq;
using GI_Subtitles.Views.Shell;

namespace GI_Subtitles.Services.Notices.WhatsNew
{
    public enum WhatsNewAnswer
    {
        On,
        Later,
        // Store “Not now” separately from “Don't ask again”. Both suppress future automatic prompts.
        Never,
    }

    // Each feature needs code to read and set its switch.
    public static class WhatsNewFeatures
    {
        public const string StaminaNotice = "stamina-notice";
        public const string StartWithWindows = "start-with-windows";
        public const string ShowInRecordings = "show-in-recordings";
        public const string DayNotice = "day-notice";
        public const string InGameHints = "in-game-hints";

        public static readonly IReadOnlyCollection<string> Known =
            new HashSet<string>(StringComparer.Ordinal) { StaminaNotice, StartWithWindows, ShowInRecordings, DayNotice, InGameHints };
    }

    public static class WhatsNewRequirements
    {
        public const string StaminaScreen = "stamina-screen";
        public const string TodayCard = "today-card";

        public static readonly IReadOnlyCollection<string> Known = new HashSet<string>(StringComparer.Ordinal) { StaminaScreen, TodayCard };
    }

    public static class WhatsNewActions
    {
        public const string TodayCard = "today-card";
        // The announcement offers one-click opt-out. The full list has the switch itself.
        public const string StartWithWindowsOff = "start-with-windows-off";
        /// <summary>"open:Learn" shows a page of this window, or a section of one: any id SettingsNavigation knows.</summary>
        private const string Open = "open:";

        private static readonly HashSet<string> Named = new(StringComparer.Ordinal) { TodayCard, StartWithWindowsOff };

        public static string SectionOf(string action) =>
            action != null && action.StartsWith(Open, StringComparison.Ordinal) ? action[Open.Length..] : null;

        public static bool IsKnown(string action) => Named.Contains(action) || SettingsNavigation.Resolve(SectionOf(action)).Page != null;
    }

    public sealed record WhatsNewInputs
    {
        public bool Enabled { get; init; } = true;
        public Version SeenThrough { get; init; }
        // Players who just completed setup have already seen the features.
        public bool FreshInstall { get; init; }
        public string Game { get; init; }
        public Func<string, bool> Answered { get; init; } = _ => false;
        public Func<string, bool> FeatureOn { get; init; } = _ => false;
        public Func<string, bool> Meets { get; init; } = _ => false;
    }

    public enum WhatsNewPlanState
    {
        None,
        /// <summary>A new install: remember the current level and show nothing.</summary>
        Baseline,
        /// <summary>Newer entries exist but none is for this player, or the card is switched off: remember the level.</summary>
        Retire,
        Show,
    }

    public sealed record WhatsNewPlan(WhatsNewPlanState State, Version Level, IReadOnlyList<WhatsNewEntry> Rows)
    {
        public static readonly WhatsNewPlan None = new(WhatsNewPlanState.None, null, Array.Empty<WhatsNewEntry>());
    }

    // Record the newest entry's release only when the card appears.
    // The build stamp can differ from the catalog.
    public static class WhatsNewPlanner
    {
        public const int MaxRows = 3;

        private static readonly Version Never = new(0, 0);

        public static WhatsNewPlan Lead(WhatsNewCatalog catalog, WhatsNewInputs i)
        {
            Version level = catalog?.Level;
            if (level == null || i == null) return WhatsNewPlan.None;
            if (i.SeenThrough == null && i.FreshInstall) return new WhatsNewPlan(WhatsNewPlanState.Baseline, level, Array.Empty<WhatsNewEntry>());
            Version seen = i.SeenThrough ?? Never;
            if (level <= seen) return WhatsNewPlan.None;
            // Switched off: the release still counts as told, so switching it on later brings no old news.
            if (!i.Enabled) return new WhatsNewPlan(WhatsNewPlanState.Retire, level, Array.Empty<WhatsNewEntry>());
            // After skipped releases, ask only the newest question about each feature.
            var asked = new HashSet<string>(StringComparer.Ordinal);
            // What a player has to know stays visible even when newer entries fill the card.
            // Preserve the remaining catalog order.
            var offered = catalog.Entries.Where(e => e.Since > seen && Offered(e, i))
                .Where(e => e.Kind != WhatsNewKind.Ask || asked.Add(e.Feature)).ToList();
            var rows = offered.OrderBy(e => e.Keep ? 0 : 1).Take(MaxRows).OrderBy(offered.IndexOf).ToList();
            return rows.Count == 0
                ? new WhatsNewPlan(WhatsNewPlanState.Retire, level, rows)
                : new WhatsNewPlan(WhatsNewPlanState.Show, level, rows);
        }

        // The full list includes answered entries for the selected game.
        public static IReadOnlyList<WhatsNewEntry> List(WhatsNewCatalog catalog, WhatsNewInputs i) =>
            catalog == null || i == null ? Array.Empty<WhatsNewEntry>() : catalog.Entries.Where(e => Applies(e, i)).ToList();

        public static bool Applies(WhatsNewEntry e, WhatsNewInputs i)
        {
            if (e == null) return false;
            if (e.Feature != null && !WhatsNewFeatures.Known.Contains(e.Feature)) return false;
            if (e.Action != null && !WhatsNewActions.IsKnown(e.Action)) return false;
            if (e.Games.Count > 0 && !e.Games.Contains(i.Game ?? "", StringComparer.OrdinalIgnoreCase)) return false;
            if (e.Requires != null && !(WhatsNewRequirements.Known.Contains(e.Requires) && i.Meets(e.Requires))) return false;
            return true;
        }

        // Skip questions for active features and prior answers.
        // Suppress news about switches the player turned off.
        public static bool Offered(WhatsNewEntry e, WhatsNewInputs i)
        {
            if (!Applies(e, i)) return false;
            if (e.Feature == null) return true;
            bool on = i.FeatureOn(e.Feature);
            return e.Kind == WhatsNewKind.Ask ? !on && !i.Answered(e.Feature) : on;
        }
    }

    public sealed record WhatsNewRow(WhatsNewEntry Entry, string Title, string Body, string Done, string ActionLabel, bool FeatureOn)
    {
        public bool IsAsk => Entry.Kind == WhatsNewKind.Ask;
        public bool HasSwitch => Entry.Feature != null;
    }

    public static class WhatsNewRows
    {
        // Skip rows missing values required by the localized text.
        public static IReadOnlyList<WhatsNewRow> Build(IEnumerable<WhatsNewEntry> entries, bool polish,
            IReadOnlyDictionary<string, string> values, Func<string, bool> featureOn)
        {
            var rows = new List<WhatsNewRow>();
            foreach (WhatsNewEntry e in entries ?? Array.Empty<WhatsNewEntry>())
            {
                WhatsNewText t = e.Text(polish);
                string title = WhatsNewCatalog.Fill(t.Title, values), body = WhatsNewCatalog.Fill(t.Body, values);
                if (title == null || body == null) continue;
                // A confirmation that cannot be filled falls back to none: the row then just shows its switch on.
                rows.Add(new WhatsNewRow(e, title, body, WhatsNewCatalog.Fill(t.Done, values), e.Action == null ? null : t.Action,
                    e.Feature != null && featureOn != null && featureOn(e.Feature)));
            }
            return rows;
        }
    }
}
