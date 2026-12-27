using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Services.Experiments;

namespace GI_Subtitles.Services.Characters
{
    internal static class GuideScan
    {
        internal static string Key(string value)
        {
            var key = new StringBuilder();
            foreach (char c in (value ?? "").ToLowerInvariant().Normalize(NormalizationForm.FormD))
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
                if (char.IsLetterOrDigit(c)) key.Append(c == 'ł' ? 'l' : c);
                else if (key.Length > 0 && key[^1] != ' ') key.Append(' ');
            }
            return key.ToString().TrimEnd();
        }

        // Match a whole label, never a mention in dialogue. A match is not proof of ownership.
        internal static List<CharacterRecord> Characters(IEnumerable<CharacterRecord> rows, IEnumerable<string> lines)
        {
            var keys = lines.Select(Key).Where(k => k.Length > 0).ToHashSet(StringComparer.Ordinal);
            return rows.Where(row => keys.Contains(Key(row.Name))).DistinctBy(row => row.Id).ToList();
        }

        internal static List<QuestGuide> Quests(IEnumerable<QuestGuide> quests, IEnumerable<string> lines)
        {
            var labels = lines.Select(s => Key(Regex.Replace(s, @"\s*[\[(]?\d+\s*/\s*\d+[\])]?\s*$", "")))
                .Where(k => k.Length > 0).ToArray();
            var keys = labels.ToHashSet(StringComparer.Ordinal);
            // Titles, aliases, chapters and objectives can all wrap. Match a complete known label.
            var joined = labels.Zip(labels.Skip(1), (a, b) => a + " " + b).ToHashSet(StringComparer.Ordinal);
            bool Visible(string key) => keys.Contains(key) || joined.Contains(key);
            bool ClearGoal(string key) => key.Length >= 18 && key.Count(c => c == ' ') >= 2 && Visible(key);
            static IEnumerable<string> Names(QuestGoal row) => [Key(row.En), Key(row.Pl)];
            var matches = new List<QuestGuide>();
            var anchors = new List<(int Index, string[] Labels)>();
            var chapterKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var quest in quests)
            {
                var chapters = quest.Chapters ?? [];
                QuestGoal[] parts = chapters.Length == 0 ? [] : chapters.Where(c => Names(c).Any(Visible)).ToArray();
                foreach (var part in parts) chapterKeys.UnionWith(Names(part).Where(Visible));
                // Even a short objective can contradict a chapter, but never use it to pick a step.
                var hits = quest.Objectives.Where(o => parts.Length == 0
                    ? ClearGoal(Key(o.En)) || ClearGoal(Key(o.Pl))
                    : Visible(Key(o.En)) || Visible(Key(o.Pl))).Take(2).ToArray();
                bool title = Visible(Key(quest.Title)) || Visible(Key(quest.TitlePl));
                if (!title && parts.Length == 0 && hits.Length == 0 && !quest.Aliases.Any(a => Visible(Key(a)))) continue;

                int? step = hits.Length == 1 && hits[0].Step is > 0 and <= 1000 ? hits[0].Step : null;
                // Keep only the visible labels that independently justify this anchor.
                string[] evidence = step.HasValue ? Names(hits[0]).Where(ClearGoal).ToArray() : [];
                if (parts.Length == 1)
                {
                    int? start = parts[0].Step;
                    int? next = chapters.FirstOrDefault(c => c.Step > start)?.Step;
                    if (hits.Length > 0 && (step < start || (next.HasValue && step >= next))) step = null;
                    else if (hits.Length == 0 || (step.HasValue && evidence.Length == 0))
                    {
                        // Seeing the guide on another line is fine. Its own title alone cannot identify a part.
                        evidence = Names(parts[0]).Where(k => Visible(k) && k != Key(quest.Title) && k != Key(quest.TitlePl)).ToArray();
                        step = evidence.Length > 0 ? start : null;
                    }
                }
                else if (parts.Length > 1) step = null;
                if (step.HasValue) anchors.Add((matches.Count, evidence));
                matches.Add(step == quest.MatchedStep ? quest : quest with { MatchedStep = step });
            }
            // A chapter can also be another guide's title, alias or objective. Count each guide once
            // and discard an anchor only when every visible label behind it also belongs to another guide.
            if (chapterKeys.Count > 0 && matches.Count > 1 && anchors.Count > 0)
            {
                IEnumerable<string> Evidence(QuestGuide q) => q.Aliases.Append(q.Title).Append(q.TitlePl)
                    .Select(Key)
                    .Concat((q.Chapters ?? []).SelectMany(Names))
                    .Concat(q.Objectives.SelectMany(Names))
                    .Where(Visible).Distinct();
                var shared = matches.SelectMany(Evidence)
                    .GroupBy(k => k).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
                foreach (var (index, supportingLabels) in anchors)
                {
                    if (supportingLabels.All(shared.Contains))
                        matches[index] = matches[index] with { MatchedStep = null };
                }
            }
            return matches;
        }
    }

    internal sealed record QuestGoal(string En, string Pl, int? Step);

    internal sealed record QuestGuide(string Title, string[] Aliases, string En, string Pl,
        QuestGoal[] Objectives, int? Primogems, int? Rank, string TitlePl = null)
    {
        internal QuestGoal[] Chapters { get; private init; }

        // Treat chapters as an optional extension. Bad metadata must not discard the entire
        // index or disable older alias and objective links. Match the website's one-based anchors.
        [JsonPropertyName("chapters")]
        public JsonElement ChapterData
        {
            init
            {
                if (Objectives == null || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 2 or > 1000) return;
                var parts = new List<QuestGoal>();
                foreach (var c in value.EnumerateArray())
                {
                    if (c.ValueKind != JsonValueKind.Object ||
                        !c.TryGetProperty("en", out var en) || en.ValueKind != JsonValueKind.String ||
                        !c.TryGetProperty("pl", out var pl) || pl.ValueKind is not (JsonValueKind.String or JsonValueKind.Null) ||
                        !c.TryGetProperty("step", out var n) || n.ValueKind != JsonValueKind.Number || !n.TryGetInt32(out int step) ||
                        (parts.Count == 0 ? step != 1 : step <= parts[^1].Step) ||
                        step > 1000 || step > Objectives.Length || Objectives[step - 1]?.Step != step) return;
                    var part = new QuestGoal(en.GetString(), pl.GetString(), step);
                    if (string.IsNullOrWhiteSpace(part.En) || part.En.Length > 300 || part.Pl?.Length > 300) return;
                    parts.Add(part);
                }
                Chapters = parts.ToArray();
            }
        }

        internal int? MatchedStep { get; init; }
        internal string Label(bool polish)
        {
            if (!polish) return Title;
            string name = string.IsNullOrWhiteSpace(TitlePl) || TitlePl == Title ? Title : $"{TitlePl} ({Title})";
            return Pl == null ? name + " (EN)" : name;
        }
        internal string Url(bool polish) => "https://kaption.one" + (polish && Pl != null ? Pl : En)
            + (MatchedStep.HasValue ? "#s" + MatchedStep.Value.ToString(CultureInfo.InvariantCulture) : "");
    }

    internal static class QuestGuides
    {
        private sealed record Index(int Schema, string Game, QuestGuide[] Quests);
        private const string Feed = "https://kaption.one/data/quests/genshin.json";
        private static readonly HttpClient Client = new(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        }) { MaxResponseContentBufferSize = 1024 * 1024, Timeout = TimeSpan.FromSeconds(10) };

        /// <summary>The guide list's download; the tests count the calls through it.</summary>
        internal static Func<string, CancellationToken, Task<string>> Download { get; set; } =
            (url, cancel) => Client.GetStringAsync(url, cancel);

        // This request has no arguments derived from the screen. Only the player's quest button starts it, and only
        // while the scan's experiment is switched on.
        internal static async Task<QuestGuide[]> LoadAsync(CancellationToken cancel)
        {
            if (!ExperimentSwitches.ScreenScanOn) return [];
            string body = await Download(Feed, cancel).ConfigureAwait(false);
            return Parse(body);
        }

        internal static QuestGuide[] Parse(string body) => Parse(body, "genshin", "genshin-impact");

        /// <summary>The list of the game with this manifest id; every link must be a page under its <paramref name="hub"/>.</summary>
        internal static QuestGuide[] Parse(string body, string game, string hub)
        {
            try
            {
                var index = JsonSerializer.Deserialize<Index>(body, JsonSerializerOptions.Web);
                if (index is not { Schema: 1, Quests.Length: > 0 and <= 2000 } || index.Game != game) return [];
                hub = Regex.Escape(hub);
                foreach (var q in index.Quests)
                {
                    if (q == null || string.IsNullOrWhiteSpace(q.Title) || q.Title.Length > 300 || q.TitlePl?.Length > 300 ||
                        q.Aliases == null || q.Objectives == null || q.Objectives.Any(o => o == null) ||
                        q.Primogems < 0 || q.Rank < 0 ||
                        !Regex.IsMatch(q.En ?? "", $@"\A/quests/{hub}/[a-z0-9-]+/\z") ||
                        (q.Pl != null && !Regex.IsMatch(q.Pl, $@"\A/pl/questy/{hub}/[a-z0-9-]+/\z")))
                        return [];
                }
                return index.Quests;
            }
            catch (JsonException) { return []; }
        }
    }
}
