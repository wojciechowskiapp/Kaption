using System;
using System.Collections.Generic;
using System.Linq;

namespace GI_Subtitles.Services.Characters
{
    /// <summary>A set or weapon the long guide names, with the game's own name and icon.</summary>
    public sealed class OverviewGuidePick
    {
        public string Name { get; set; } = "";
        /// <summary>Two or three words on what it is good for; empty on a budget pick and a way's swap.</summary>
        public AiLocalized Tag { get; set; } = AiLocalized.Empty;
        /// <summary>When to take it, one sentence.</summary>
        public AiLocalized When { get; set; } = AiLocalized.Empty;
        public string IconUrl { get; set; }
        public string IconPath { get; set; }
    }

    public sealed class OverviewGuideFact
    {
        public AiLocalized Label { get; set; } = AiLocalized.Empty;
        public AiLocalized Text { get; set; } = AiLocalized.Empty;
    }

    /// <summary>What we say about one constellation, eidolon or mindscape.</summary>
    public sealed class OverviewGuideRank
    {
        /// <summary>"pick", "nice" or "skip".</summary>
        public string Verdict { get; set; } = "";
        public AiLocalized Text { get; set; } = AiLocalized.Empty;
    }

    /// <summary>One way to play the character, shown on the card of the team it is for.</summary>
    public sealed class OverviewGuideWay
    {
        public AiLocalized When { get; set; } = AiLocalized.Empty;
        public AiLocalized How { get; set; } = AiLocalized.Empty;
        public AiLocalized Watch { get; set; } = AiLocalized.Empty;
        /// <summary>What it wears instead of the build above; empty when it keeps that build.</summary>
        public IReadOnlyList<OverviewGuidePick> Swaps { get; set; } = Array.Empty<OverviewGuidePick>();
        /// <summary>Other main stats and targets, a sentence each.</summary>
        public IReadOnlyList<AiLocalized> Stats { get; set; } = Array.Empty<AiLocalized>();
    }

    public sealed class OverviewGuideBudget
    {
        public OverviewGuidePick Weapon { get; set; }
        public OverviewGuidePick Set { get; set; }
        /// <summary>The place of its team in <see cref="CharacterOverviewModel.Teams"/>, -1 for none.</summary>
        public int TeamIndex { get; set; } = -1;
        public AiLocalized Text { get; set; } = AiLocalized.Empty;
        public IReadOnlyList<AiLocalized> Skip { get; set; } = Array.Empty<AiLocalized>();
    }

    /// <summary>
    /// The site's long build guide joined to the app's own data (<see cref="CharacterOverviewBuilder.AddGuide"/>). A part the data
    /// no longer holds is left out, and the reasons for a set or a weapon are here only when the build table leads with the same one.
    /// </summary>
    public sealed class OverviewBuildGuide
    {
        public AiLocalized Lead { get; set; } = AiLocalized.Empty;
        public IReadOnlyList<AiLocalized> Strengths { get; set; } = Array.Empty<AiLocalized>();
        public IReadOnlyList<AiLocalized> Weak { get; set; } = Array.Empty<AiLocalized>();
        public AiLocalized BuildIf { get; set; } = AiLocalized.Empty;
        public AiLocalized SkipIf { get; set; } = AiLocalized.Empty;
        /// <summary>Why the best set and weapon are the best; empty when the build table leads with another.</summary>
        public AiLocalized SetWhy { get; set; } = AiLocalized.Empty;
        public AiLocalized WeaponWhy { get; set; } = AiLocalized.Empty;
        public IReadOnlyList<OverviewGuidePick> OtherSets { get; set; } = Array.Empty<OverviewGuidePick>();
        public IReadOnlyList<OverviewGuidePick> OtherWeapons { get; set; } = Array.Empty<OverviewGuidePick>();
        public AiLocalized StatsLead { get; set; } = AiLocalized.Empty;
        public IReadOnlyList<OverviewGuideFact> StatFacts { get; set; } = Array.Empty<OverviewGuideFact>();
        public AiLocalized Leveling { get; set; } = AiLocalized.Empty;
        public AiLocalized Buttons { get; set; } = AiLocalized.Empty;
        public OverviewGuideBudget Budget { get; set; }
        public AiLocalized RanksLead { get; set; } = AiLocalized.Empty;
        /// <summary>By the rank's name in the game's shorthand: "C1", "E2", "M6".</summary>
        public IReadOnlyDictionary<string, OverviewGuideRank> Ranks { get; set; } = new Dictionary<string, OverviewGuideRank>();
        /// <summary>By the team's place in <see cref="CharacterOverviewModel.Teams"/>.</summary>
        public IReadOnlyDictionary<int, OverviewGuideWay> Ways { get; set; } = new Dictionary<int, OverviewGuideWay>();

        /// <summary>Every set and weapon with an icon.</summary>
        internal IEnumerable<OverviewGuidePick> Picks =>
            OtherSets.Concat(OtherWeapons).Concat(Ways.Values.SelectMany(w => w.Swaps)).Append(Budget?.Weapon).Append(Budget?.Set).Where(p => p != null);
    }
}
