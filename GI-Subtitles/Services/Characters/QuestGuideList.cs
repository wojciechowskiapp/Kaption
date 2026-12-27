using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Services.Games;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Characters
{
    /// <summary>
    /// The guide of a quest by its exact English name, from the list the site already publishes for each game with quest
    /// pages (/data/quests/&lt;game&gt;.json). The request names the game and nothing else. UI thread only.
    /// </summary>
    internal static class QuestGuideList
    {
        internal static readonly TimeSpan FreshFor = TimeSpan.FromHours(6), RetryAfter = TimeSpan.FromMinutes(15);

        private readonly record struct Known(Dictionary<string, QuestGuide> ByQuest, DateTime AskAgainUtc);
        private static readonly Dictionary<string, Known> Lists = new(StringComparer.Ordinal);

        /// <summary>The guide, or null: no such quest in the list, a name two guides carry, or no list to read.</summary>
        internal static async Task<QuestGuide> FindAsync(GameManifest game, string quest, DateTime nowUtc)
        {
            if (string.IsNullOrEmpty(quest) || game?.Site?.Hub is not { Length: > 0 } hub) return null;
            Lists.TryGetValue(game.Id, out Known known);
            // The upper bound lets a clock that was set back ask again.
            if (known.ByQuest == null || nowUtc >= known.AskAgainUtc || known.AskAgainUtc - nowUtc > FreshFor)
                Lists[game.Id] = known = await ReadAsync(game.Id, hub, known.ByQuest, nowUtc);
            return known.ByQuest.GetValueOrDefault(quest);
        }

        private static async Task<Known> ReadAsync(string game, string hub, Dictionary<string, QuestGuide> last, DateTime nowUtc)
        {
            try
            {
                string body = await QuestGuides.Download($"{CharacterPageLink.Site}/data/quests/{game}.json", CancellationToken.None);
                QuestGuide[] guides = await Task.Run(() => QuestGuides.Parse(body, game, hub));
                if (guides.Length > 0) return new Known(ByQuest(guides), nowUtc + FreshFor);
                Logger.Log.Warn($"Quest guides: the site's list for {game} is not readable.");
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return new Known([], nowUtc + FreshFor); // the site has no quest pages for this game
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                Logger.Log.Info($"Quest guides: the site's list for {game} was not read ({ex.GetType().Name}).");
            }
            return new Known(last ?? [], nowUtc + RetryAfter);
        }

        // A chain's guide carries its quests' names as aliases. The steps are not kept: nothing here reads them.
        private static Dictionary<string, QuestGuide> ByQuest(QuestGuide[] guides) => guides
            .SelectMany(g => g.Aliases.Append(g.Title).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct()
                .Select(name => (name, guide: g with { Objectives = [] })))
            .GroupBy(row => row.name, StringComparer.Ordinal)
            .Where(rows => rows.Count() == 1)
            .ToDictionary(rows => rows.Key, rows => rows.Single().guide, StringComparer.Ordinal);
    }
}
