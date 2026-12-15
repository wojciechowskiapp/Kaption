using System;
using System.Collections.Generic;
using System.Linq;
using GI_Subtitles.Services.Text;

namespace GI_Subtitles.Services.Characters
{
    internal sealed record EndgameTeam(string HostId, int Index, string Name, CharacterRecord[] Members, string Missing, int Owned);

    internal static class EndgameTeams
    {
        // Only full, distinct, four-member guide lineups. A suggested healer is not a
        // requirement, and a Theater guest is an exception to the element rule, not ownership.
        internal static bool Fits(EndgameMode mode, EndgameBoss boss, CharacterCatalog catalog, CharacterRecord[] team)
        {
            if (!mode.HasRule(boss) || team.Length != 4 || team.Any(c => c == null) ||
                team.DistinctBy(c => c.Id).Count() != 4) return false;
            bool Has(string element) => team.Any(c => string.Equals(c.Element, element, StringComparison.OrdinalIgnoreCase));
            return mode.Slug switch
            {
                "stygian-onslaught" => boss.Elements.Any(Has),
                "imaginarium-theater" => team.All(c => mode.Elements.Contains(c.Element, StringComparer.OrdinalIgnoreCase) ||
                    mode.Opening.Contains(CharacterPageLink.SlugFor(c, catalog)) || mode.Guests.Contains(CharacterPageLink.SlugFor(c, catalog))),
                "spiral-abyss" => Has("cryo") && Has("electro"),
                _ => false,
            };
        }

        /// <summary>
        /// The guide lineups that fit, fewest missing first. With nothing saved yet every fitting lineup comes back in
        /// the guides' own order, none owned, so a new player sees the season's teams before picking characters.
        /// </summary>
        internal static IReadOnlyList<EndgameTeam> Find(EndgameMode mode, EndgameBoss boss, CharacterCatalog catalog,
            IReadOnlyCollection<string> owned, string language)
        {
            if (!mode.HasRule(boss)) return [];
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var candidates = new List<(string Host, int Index, CharacterRecord[] Members)>();
            var lineups = new List<OverviewTeam>();
            foreach (var host in catalog.Characters)
            foreach (var (index, team) in CharacterTeamIndex.ShownTeams(host.Ai, catalog).Index())
            {
                if (team.Members.Count != 4) continue;
                var members = team.Members.Select(catalog.Find).ToArray();
                if (!Fits(mode, boss, catalog, members) || !seen.Add(string.Join("\0", team.Members.Order(StringComparer.Ordinal)))) continue;
                candidates.Add((host.Id, index, members));
                lineups.Add(new OverviewTeam
                {
                    Name = GameTextFormatter.StripMarkup(team.Name.PickFor(language)),
                    Members = members.Select(c => new OverviewTeamMember { Id = c.Id, Name = c.Name }).ToArray(),
                });
            }
            if (owned.Count == 0)
                return candidates.Select((c, i) => new EndgameTeam(c.Host, c.Index, lineups[i].Name, c.Members,
                    string.Join(", ", c.Members.Select(m => m.Name)), 0)).ToArray();
            return TeamFinder.Match(new CharacterOverviewModel { Teams = lineups }, owned)
                .Select(match => new EndgameTeam(candidates[match.Index].Host, candidates[match.Index].Index, match.Name,
                    candidates[match.Index].Members, match.Missing, match.Owned)).ToArray();
        }
    }
}
