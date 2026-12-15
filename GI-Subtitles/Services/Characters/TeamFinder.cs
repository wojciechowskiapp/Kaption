using System;
using System.Collections.Generic;
using System.Linq;

namespace GI_Subtitles.Services.Characters
{
    /// <summary>One of this guide's own lineups. Index points into the unchanged card list.</summary>
    internal sealed record TeamMatch(int Index, string Name, int Size, int Owned, string Missing, string Members)
    {
        public bool Complete => Owned == Size;
        public string Count => $"{Owned} / {Size}";
    }

    internal static class TeamFinder
    {
        private static bool Eligible(OverviewTeam team) =>
            !team.MissingFromCatalog && team.Members.Count > 1 &&
            team.Members.All(m => !string.IsNullOrWhiteSpace(m.Id)) &&
            team.Members.Select(m => m.Id).Distinct(StringComparer.Ordinal).Count() == team.Members.Count;

        public static IReadOnlyList<OverviewTeamMember> Options(CharacterOverviewModel model) =>
            model.Teams.Where(Eligible).SelectMany(t => t.Members).DistinctBy(m => m.Id)
                .OrderByDescending(m => m.Id == model.CharacterId)
                .ThenBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

        public static IReadOnlyList<TeamMatch> Match(CharacterOverviewModel model, IEnumerable<string> selected)
        {
            var ids = selected.ToHashSet(StringComparer.Ordinal);
            var results = new List<TeamMatch>();
            for (int i = 0; i < model.Teams.Count; i++)
            {
                var team = model.Teams[i];
                if (!Eligible(team)) continue;
                var missing = team.Members.Where(m => !ids.Contains(m.Id)).Select(m => m.Name).ToList();
                int count = team.Members.Count;
                if (missing.Count == count) continue;
                string members = string.Join(", ", team.Members.Select(m => m.Name));
                results.Add(new TeamMatch(i, team.Name, count, count - missing.Count, string.Join(", ", missing), members));
            }
            // Fewest missing slots first. For equal matches keep the guide's stable order.
            return results.OrderBy(r => r.Size - r.Owned).ThenByDescending(r => r.Owned).ToList();
        }
    }
}
