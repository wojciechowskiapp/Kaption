using System;
using System.Collections.Generic;
using System.Linq;
using GI_Subtitles.Services.Characters;

namespace GI_Subtitles.Views
{
    /// <summary>"Nasza ocena": one sentence; who should build the character, and the strengths and weak spots, open under it.</summary>
    public sealed class GuideVerdictRow : ExpandableRow
    {
        internal GuideVerdictRow(OverviewBuildGuide guide, Func<AiLocalized, string> text)
        {
            Lead = text(guide.Lead);
            Strengths = guide.Strengths.Select(text).ToList();
            Weak = guide.Weak.Select(text).ToList();
            BuildIf = text(guide.BuildIf);
            SkipIf = text(guide.SkipIf);
        }

        public string Lead { get; }
        public IReadOnlyList<string> Strengths { get; }
        public IReadOnlyList<string> Weak { get; }
        public string BuildIf { get; }
        public string SkipIf { get; }
        public bool CanExpand => Strengths.Count + Weak.Count + BuildIf.Length + SkipIf.Length > 0;
    }

    /// <summary>A line of explanation: a slot and what to pick there ("Klepsydra"), or a sentence on its own.</summary>
    public sealed class GuideLineRow
    {
        internal GuideLineRow(string text, string label = "")
        {
            Label = label;
            Text = text;
        }

        public string Label { get; }
        public string Text { get; }
    }

    /// <summary>A set or a weapon with its icon: an alternative and when to take it, a budget pick, or a way's swap.</summary>
    public sealed class GuidePickRow
    {
        internal GuidePickRow(OverviewGuidePick pick, Func<AiLocalized, string> text)
        {
            Name = pick.Name;
            Initial = CharacterOverviewViewModel.InitialOf(pick.Name);
            IconPath = pick.IconPath;
            Tag = text(pick.Tag);
            When = text(pick.When);
        }

        /// <summary>English, as the game shows it.</summary>
        public string Name { get; }
        public string Initial { get; }
        public string IconPath { get; }
        public string Tag { get; }
        public string When { get; }
    }

    /// <summary>"Co zamiast": the other sets or weapons, shut until the player asks.</summary>
    public sealed class GuideOthersRow : ExpandableRow
    {
        internal GuideOthersRow(IEnumerable<OverviewGuidePick> picks, Func<AiLocalized, string> text) =>
            Picks = picks.Select(p => new GuidePickRow(p, text)).ToList();

        public IReadOnlyList<GuidePickRow> Picks { get; }
        /// <summary>For screen readers: the sets' and the weapons' button say the same words.</summary>
        public string Names => string.Join(", ", Picks.Select(p => p.Name));
        public bool CanExpand => Picks.Count > 0;
    }

    /// <summary>"Budżetowy build": the weapon, the set and the team as pictures, the reason and what to skip under them.</summary>
    public sealed class GuideBudgetRow : ExpandableRow
    {
        internal GuideBudgetRow(OverviewGuideBudget budget, IReadOnlyList<TeamCardRow> teams, Func<AiLocalized, string> text)
        {
            Picks = new[] { budget.Weapon, budget.Set }.Where(p => p != null).Select(p => new GuidePickRow(p, text)).ToList();
            TeamIndex = budget.TeamIndex >= 0 && budget.TeamIndex < teams.Count ? budget.TeamIndex : -1;
            Members = TeamIndex >= 0 ? teams[TeamIndex].Members : Array.Empty<TeamMemberRow>();
            Text = text(budget.Text);
            Skip = budget.Skip.Select(text).ToList();
        }

        public IReadOnlyList<GuidePickRow> Picks { get; }
        public int TeamIndex { get; }
        public IReadOnlyList<TeamMemberRow> Members { get; }
        public bool HasTeam => Members.Count > 0;
        /// <summary>The members' names, for screen readers.</summary>
        public string TeamNames => string.Join(", ", Members.Select(m => m.Name));
        public string Text { get; }
        public IReadOnlyList<string> Skip { get; }
        public bool CanExpand => Text.Length > 0 || Skip.Count > 0;
    }

    /// <summary>The way to play a team, on its card: when to pick it; how, what to watch and what it wears open under it.</summary>
    public sealed class GuideWayRow
    {
        internal GuideWayRow(OverviewGuideWay way, Func<AiLocalized, string> text)
        {
            When = text(way.When);
            How = text(way.How);
            Watch = text(way.Watch);
            Swaps = way.Swaps.Select(p => new GuidePickRow(p, text)).ToList();
            Stats = way.Stats.Select(text).ToList();
        }

        public string When { get; }
        public string How { get; }
        public string Watch { get; }
        public IReadOnlyList<GuidePickRow> Swaps { get; }
        public IReadOnlyList<string> Stats { get; }
    }
}
