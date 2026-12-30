using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace GI_Subtitles.Services.Characters
{
    // Keep rotation notation consistent with the website, including skill icons and repeat badges.
    public static class RotationNotation
    {
        public const string Skill = "E";
        public const string Burst = "Q";
        public const string Normal = "N";
        public const string Charged = "CA";
        public const string Plunge = "P";
        public const string Dash = "D";
        public const string Combo = "combo";
        public const char Times = '\u00D7';
        /// <summary>A held skill's marks, the game's own English in every language: "H" on an icon chip, "E hold" as text.</summary>
        public const string HoldTag = "H";
        public const string HoldWord = "hold";

        public const string OriginGuide = "guide";
        public const string OriginModel = "model";

        private static readonly string[] Tokens = { Skill, Burst, Normal, Charged, Plunge, Dash, Combo };

        public static bool IsOrigin(string origin) => origin == OriginGuide || origin == OriginModel;

        /// <summary>The grammar's tokens, case as written in the data.</summary>
        public static IReadOnlyList<string> Actions => Tokens;

        public static bool IsAction(string token) => token != null && Array.IndexOf(Tokens, token) >= 0;

        /// <summary>E, Q and N with an icon in the bundle draw as that icon (its letter until it is on disk).</summary>
        public static bool HasIconSlot(string action, bool hasIcon) => hasIcon && (action == Skill || action == Burst || action == Normal);

        /// <summary>A choice draws as icons side by side only when both inputs have one; otherwise as text, "E / CA".</summary>
        public static bool HasIconSlot(string action, bool hasIcon, string alt, bool altHasIcon) =>
            HasIconSlot(action, hasIcon) && (string.IsNullOrEmpty(alt) || HasIconSlot(alt, altHasIcon));

        public static string Label(string action, int count, bool hasIcon) =>
            action == Combo ? "Combo"
            : action == Normal && !hasIcon && count > 1 ? Normal + count.ToString(CultureInfo.InvariantCulture)
            : action ?? "";

        public static string Count(string action, int count, bool hasIcon) =>
            count > 1 && !(action == Normal && !hasIcon) ? Times + count.ToString(CultureInfo.InvariantCulture) : "";

        /// <summary>A choice reads "E / Q", "N / CA": its count belongs to the whole chip, so an N never folds it in.</summary>
        public static string Label(string action, int count, bool hasIcon, string alt) =>
            string.IsNullOrEmpty(alt) ? Label(action, count, hasIcon) : Label(action, 1, hasIcon) + " / " + Label(alt, 1, hasIcon);

        public static string Count(string action, int count, bool hasIcon, string alt) =>
            string.IsNullOrEmpty(alt) ? Count(action, count, hasIcon)
            : count > 1 ? Times + count.ToString(CultureInfo.InvariantCulture) : "";

        // Follow the site's order of input, hold, count and footnote.
        // KQM puts optional inputs in parentheses.
        public static string Text(string action, int count, bool hasIcon, string marker = "", bool hold = false, string alt = "",
                                  bool optional = false)
        {
            string times = Count(action, count, hasIcon, alt);
            string core = Label(action, count, hasIcon, alt) + (hold ? " " + HoldWord : "") + (times.Length > 0 ? " " + times : "");
            return (optional ? "(" + core + ")" : core) + (marker ?? "");
        }

        public static string Marker(int index) => new string('*', Math.Max(0, index) + 1);

        private static readonly Dictionary<string, string> Terms = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Skill] = "Skill", [Burst] = "Ultimate", [Normal] = "Normal Attack", [Charged] = "Charged Attack",
            [Plunge] = "Plunging Attack", [Dash] = "Dash", [Combo] = "Combo",
        };

        private static readonly Dictionary<string, Dictionary<string, string>> GameTerms =
            new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["genshin"] = new Dictionary<string, string> { [Skill] = "Elemental Skill", [Burst] = "Elemental Burst" },
                ["starrail"] = new Dictionary<string, string> { [Normal] = "Basic ATK" },
                ["zzz"] = new Dictionary<string, string> { [Skill] = "Special Attack", [Normal] = "Basic Attack", [Dash] = "Dodge" },
            };

        public static string Term(string action, string game) =>
            game != null && GameTerms.TryGetValue(game, out var own) && own.TryGetValue(action ?? "", out string term) ? term
            : Terms.TryGetValue(action ?? "", out term) ? term : action ?? "";

        // Skip the type prefix when the skill name already begins with it.
        public static string Name(string action, string game, string skillName)
        {
            string term = Term(action, game);
            return string.IsNullOrEmpty(skillName) ? term
                : skillName.StartsWith(term + ":", StringComparison.OrdinalIgnoreCase) ? skillName
                : term + ": " + skillName;
        }

        public static string Describe(string action, int count, string game, string skillName, string marker) =>
            Describe(Name(action, game, skillName), "", count, marker, null);

        // The tooltip and accessible name use the site's order, with flags after the count and marker.
        public static string Describe(string name, string altName, int count, string marker, IEnumerable<string> flags)
        {
            string label = string.IsNullOrEmpty(altName) ? name ?? "" : (name ?? "") + " / " + altName;
            string times = count > 1 ? Times + count.ToString(CultureInfo.InvariantCulture) : "";
            string words = string.Join(", ", (flags ?? Enumerable.Empty<string>()).Where(w => !string.IsNullOrEmpty(w)));
            return string.Join(" ", new[] { label, times, marker ?? "", words.Length > 0 ? "(" + words + ")" : "" }.Where(s => s.Length > 0));
        }

        public static IReadOnlyList<string> Flags(bool choice, bool hold, bool optional, RotationWords words)
        {
            words ??= RotationWords.English;
            var list = new List<string>(3);
            if (choice) list.Add(words.Either);
            if (hold) list.Add(words.Hold);
            if (optional) list.Add(words.Optional);
            return list;
        }

        // The site's plWith: "ze Skirk", "ze Sparkle", but "z Prune", "z Shenhe", "z Zhongli", "z Sucrose", "z Szymonem".
        private static readonly Regex PolishZe = new Regex(@"^(?:sz|[sśzźż](?![hz]))[bcdfgjklmnpqrstvwxzćłńśźż]",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static bool TakesPolishZe(string name) => !string.IsNullOrEmpty(name) && PolishZe.IsMatch(name);
    }

    // In heading tooltips {0} is the source site's name.
    public sealed record RotationWords(string Hold, string Optional, string Either)
    {
        public static readonly RotationWords English = new RotationWords("hold", "optional", "either");

        public string Guide { get; init; } = "Rotation";
        public string Suggested { get; init; } = "Suggested rotation";
        public string Per { get; init; } = "per {0}";
        public string TipGuideFrom { get; init; } = "From the {0} guide. Check it in play.";
        public string TipGuide { get; init; } = "From a guide. Check it in play.";
        public string TipSuggested { get; init; } = "Suggested from the team's kits. Check it in play.";
        // A suggested rotation may be adapted from a guide for a similar team.
        public string TipSuggestedFrom { get; init; } = "Suggested from the {0} guide's rotation for a similar team. Check it in play.";

        // Use English if the translation is malformed or omits the source name.
        public static string Fill(string pattern, string english, string name)
        {
            if (!string.IsNullOrEmpty(pattern) && pattern.Contains("{0}"))
            {
                try { return string.Format(CultureInfo.InvariantCulture, pattern, name ?? ""); }
                catch (FormatException) { }
            }
            return string.Format(CultureInfo.InvariantCulture, english, name ?? "");
        }
    }
}
