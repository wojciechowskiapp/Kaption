using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using GI_Subtitles.Services.Text;

namespace GI_Subtitles.Services.Characters
{
    public sealed class OverviewSkill
    {
        public string KindKey { get; set; } = "";
        public string Kind { get; set; } = "";
        public string Name { get; set; } = "";
        /// <summary>The name the game shows (English): the reference players look for.</summary>
        public string EnglishName { get; set; } = "";
        public string Marker { get; set; } = "";
        public string IconUrl { get; set; }
        public string IconPath { get; set; }
        public string Short { get; set; } = "";
        public string Description { get; set; } = "";
        public string AiSummary { get; set; } = "";
        /// <summary>A pack is loaded but has no translation of the description: it shows in English.</summary>
        public bool DescriptionInEnglish { get; set; }
    }

    public sealed class OverviewSetBonus
    {
        public int Pieces { get; set; }
        public string Text { get; set; } = "";
    }

    public sealed class OverviewSet
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string EnglishName { get; set; } = "";
        public string IconUrl { get; set; }
        public string IconPath { get; set; }
        // Plain text uses "N: text" for each bonus.
        public IReadOnlyList<string> Bonuses { get; set; } = Array.Empty<string>();
        public IReadOnlyList<OverviewSetBonus> BonusItems { get; set; } = Array.Empty<OverviewSetBonus>();
    }

    public sealed class OverviewHighlight
    {
        public string LabelKey { get; set; } = "";
        public string Text { get; set; } = "";
        /// <summary>The same terms in the pack's language, shown smaller; "" when they read the same.</summary>
        public string Gloss { get; set; } = "";
        public bool IsAi { get; set; }
        /// <summary>The set or weapon this line names, the first one of a combination; "" for any other line.</summary>
        public string ItemId { get; set; } = "";
        /// <summary>Two and two pieces of two sets.</summary>
        public bool IsCombination { get; set; }
        public string IconUrl { get; set; }
        public string IconPath { get; set; }
    }

    public sealed class OverviewMaterial
    {
        public string Name { get; set; } = "";
        public string EnglishName { get; set; } = "";
        public int Count { get; set; }
        public string IconUrl { get; set; }
        public string IconPath { get; set; }
    }

    public sealed class OverviewLink
    {
        public string Site { get; set; } = "";
        public string Label { get; set; } = "";
        public string Url { get; set; } = "";
        // Draw site marks locally without contacting the site.
        public string IconKey { get; set; } = LinkHosts.Generic;
        public string Monogram { get; set; } = "";
    }

    public sealed class OverviewGuideSection
    {
        public string Heading { get; set; } = "";
        public string Body { get; set; } = "";
        /// <summary>The parts the long build guide can replace: "build", "ranks"; "" for any other.</summary>
        public string Topic { get; set; } = "";
    }

    public sealed class OverviewTeammate
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string IconUrl { get; set; }
        public string IconPath { get; set; }
    }

    public sealed class OverviewTeamMember
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Role { get; set; } = "";
        public string IconUrl { get; set; }
        public string IconPath { get; set; }
        // Use rank 0–6 for a required constellation, eidolon or mindscape. Null means any rank.
        public int? Rank { get; set; }
        public string RankLabel { get; set; } = "";
    }

    public sealed class OverviewTeam
    {
        /// <summary>A truncated team is useful to read, but cannot count as a roster match.</summary>
        public bool MissingFromCatalog { get; set; }
        public string Name { get; set; } = "";
        public string Source { get; set; } = "";
        public string Slot { get; set; } = "";
        public string Why { get; set; } = "";
        public IReadOnlyList<OverviewTeamMember> Members { get; set; } = Array.Empty<OverviewTeamMember>();
        public IReadOnlyList<OverviewRotation> Rotations { get; set; } = Array.Empty<OverviewRotation>();
    }

    public sealed class OverviewRotation
    {
        // Label rotations composed from character kits as suggestions.
        public bool IsSuggested { get; set; }
        // A suggested rotation can link to the guide it was adapted from.
        public string SourceUrl { get; set; } = "";
        public string Variant { get; set; } = "";
        public IReadOnlyList<OverviewRotationStep> Steps { get; set; } = Array.Empty<OverviewRotationStep>();
        /// <summary>One footnote per member whose combo the strip shows, in step order.</summary>
        public IReadOnlyList<OverviewRotationCombo> Combos { get; set; } = Array.Empty<OverviewRotationCombo>();
    }

    public sealed class OverviewRotationStep
    {
        public string MemberId { get; set; } = "";
        public string MemberName { get; set; } = "";
        public bool IsSelf { get; set; }
        public string IconUrl { get; set; }
        public string IconPath { get; set; }
        public IReadOnlyList<OverviewRotationAction> Actions { get; set; } = Array.Empty<OverviewRotationAction>();
        /// <summary>The page's condition on this turn, English as written ("Omit if C6"); "" for none.</summary>
        public string Note { get; set; } = "";
    }

    public sealed class OverviewRotationAction
    {
        public string Action { get; set; } = "";
        public int Count { get; set; } = 1;
        public string SkillName { get; set; } = "";
        /// <summary>That skill's icon; null when the bundle names none (every ZZZ skill) or for any other input.</summary>
        public string IconUrl { get; set; }
        public string IconPath { get; set; }
        public string Marker { get; set; } = "";
        public string Name { get; set; } = "";
        /// <summary>A held skill: an "H" tag on an icon chip, "hold" after a text chip's text.</summary>
        public bool Hold { get; set; }
        /// <summary>The page marks the input optional: a dashed outline.</summary>
        public bool Optional { get; set; }
        public string Alt { get; set; } = "";
        public string AltSkillName { get; set; } = "";
        public string AltName { get; set; } = "";
        public string AltIconUrl { get; set; }
        public string AltIconPath { get; set; }
        // The English tooltip doubles as the accessible name.
        public string Description { get; set; } = "";
    }

    public sealed class OverviewRotationCombo
    {
        public string Marker { get; set; } = "*";
        public string MemberName { get; set; } = "";
        public string Text { get; set; } = "";
    }

    public sealed class OverviewTeamHost
    {
        public string HostId { get; set; } = "";
        public string HostName { get; set; } = "";
        public string IconUrl { get; set; }
        public string IconPath { get; set; }
        public string TeamName { get; set; } = "";
        public string Role { get; set; } = "";
        /// <summary>The rank the host's team assumes for this character (0..6), null when it does not matter.</summary>
        public int? Rank { get; set; }
        public string RankLabel { get; set; } = "";
    }

    /// <summary>A stat value to aim for. The numbers stay raw: the view writes them in the interface's language.</summary>
    public sealed class OverviewStatGoal
    {
        public string Stat { get; set; } = "";
        public double? Min { get; set; }
        public double? Max { get; set; }
        public string Unit { get; set; } = "";
        public bool Open { get; set; }
        public AiLocalized Note { get; set; } = AiLocalized.Empty;

        public string ValueFor(string language) => StatGoalFormat.Value(Min, Max, Unit, Open, language);
    }

    public sealed class OverviewSetGroup
    {
        public int Pieces { get; set; }
        /// <summary>True: all options are worn together (2+2); false: pick one.</summary>
        public bool Combine { get; set; }
        public IReadOnlyList<OverviewSet> Options { get; set; } = Array.Empty<OverviewSet>();
        public string PiecesText => Combine ? string.Join(" + ", Options.Select(_ => Pieces)) : Pieces.ToString();
    }

    public sealed class OverviewMainStat
    {
        public string SlotKey { get; set; } = "";
        public string Slot { get; set; } = "";
        public IReadOnlyList<string> Stats { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> EnglishStats { get; set; } = Array.Empty<string>();
    }

    public sealed class OverviewWeapon
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string EnglishName { get; set; } = "";
        public string EnglishPassiveName { get; set; } = "";
        public string IconUrl { get; set; }
        public string IconPath { get; set; }
        public int Rarity { get; set; }
        public string RarityText { get; set; } = "";
        public string PassiveName { get; set; } = "";
        public string Passive { get; set; } = "";
    }

    public sealed class CharacterOverviewModel
    {
        internal (string Url, string Path)[] UnreadablePortraits { get; set; } = [];
        public string CharacterId { get; set; } = "";
        /// <summary>Wire id of the game the catalog came from ("genshin", "starrail", "zzz").</summary>
        public string Game { get; set; } = "";
        public string Variant { get; set; } = "";
        public IReadOnlyList<string> Variants { get; set; } = Array.Empty<string>();
        /// <summary>English proper name; packs carry machine translations of names, never shown.</summary>
        public string Name { get; set; } = "";
        public string EnglishName { get; set; } = "";
        public string NameGloss { get; set; } = "";
        /// <summary>English element label from the data ("Hydro", "Quantum"), for colours and filters.</summary>
        public string ElementKey { get; set; } = "";
        public string IconUrl { get; set; }
        public string IconPath { get; set; }
        public string SplashUrl { get; set; }
        public string SplashPath { get; set; }
        public string AmbienceUrl { get; set; }
        public string AmbiencePath { get; set; }
        public string AmbienceAlt { get; set; } = "";
        /// <summary>Width / height of the ambience image, 0 when unknown.</summary>
        public double AmbienceAspect { get; set; }
        // Crop coordinates range from 0 to 1. Subjects usually sit just above the middle.
        public double AmbienceFocalX { get; set; } = 0.5;
        public double AmbienceFocalY { get; set; } = DefaultFocalY;
        public const double DefaultFocalY = 0.42;
        public int Rarity { get; set; }
        public string RarityText { get; set; } = "";
        public string Element { get; set; } = "";
        public string WeaponType { get; set; } = "";
        public string Role { get; set; } = "";
        public string GameVersion { get; set; } = "";
        public IReadOnlyList<OverviewSkill> Skills { get; set; } = Array.Empty<OverviewSkill>();
        public IReadOnlyList<OverviewSetGroup> SetGroups { get; set; } = Array.Empty<OverviewSetGroup>();
        public IReadOnlyList<OverviewMainStat> MainStats { get; set; } = Array.Empty<OverviewMainStat>();
        public IReadOnlyList<string> SubStats { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> SubStatsEnglish { get; set; } = Array.Empty<string>();
        public IReadOnlyList<OverviewWeapon> Weapons { get; set; } = Array.Empty<OverviewWeapon>();
        public IReadOnlyList<string> Teammates { get; set; } = Array.Empty<string>();
        public IReadOnlyList<OverviewTeammate> TeammateCards { get; set; } = Array.Empty<OverviewTeammate>();
        /// <summary>Team comps, official first, then AI, then other sources.</summary>
        public IReadOnlyList<OverviewTeam> Teams { get; set; } = Array.Empty<OverviewTeam>();
        public IReadOnlyList<OverviewStatGoal> StatGoals { get; set; } = Array.Empty<OverviewStatGoal>();
        public bool HasStatGoals => StatGoals.Count > 0;
        public IReadOnlyList<OverviewTeamHost> TeamHosts { get; set; } = Array.Empty<OverviewTeamHost>();
        /// <summary>Skills to level first, English names in order; the game's order, else the AI's.</summary>
        public IReadOnlyList<string> Leveling { get; set; } = Array.Empty<string>();
        public bool LevelingIsAi { get; set; }

        public IReadOnlyList<OverviewHighlight> Highlights { get; set; } = Array.Empty<OverviewHighlight>();
        public IReadOnlyList<OverviewMaterial> MaterialsAscension { get; set; } = Array.Empty<OverviewMaterial>();
        public IReadOnlyList<OverviewMaterial> MaterialsSkills { get; set; } = Array.Empty<OverviewMaterial>();
        public IReadOnlyList<OverviewLink> Links { get; set; } = Array.Empty<OverviewLink>();
        public IReadOnlyList<OverviewGuideSection> Guide { get; set; } = Array.Empty<OverviewGuideSection>();
        /// <summary>The site's long build guide, null until it is read and for a character without one.</summary>
        public OverviewBuildGuide BuildGuide { get; set; }
        /// <summary>The file <see cref="BuildGuide"/> was made from, to tell a new one.</summary>
        internal string BuildGuideBody { get; set; }
        public string PageUrlPl { get; set; } = "";
        public string PageUrlEn { get; set; } = "";

        public string PageUrlFor(string uiLanguage)
        {
            string preferred = CharacterPageLink.IsPolish(uiLanguage) ? PageUrlPl : PageUrlEn;
            return !string.IsNullOrEmpty(preferred) ? preferred : (PageUrlPl.Length > 0 ? PageUrlPl : PageUrlEn) ?? "";
        }
        public bool HasTips => Highlights.Count > 0 || Links.Count > 0 || Guide.Count > 0 ||
                               MaterialsAscension.Count > 0 || MaterialsSkills.Count > 0;
        public bool HasOfficialBuild { get; set; }
        public bool HasBuild { get; set; }
        public bool BuildIsAi { get; set; }
        public string BuildNote { get; set; } = "";
        public IReadOnlyList<string> Playstyle { get; set; } = Array.Empty<string>();
        public bool HasAi => Playstyle.Count > 0 || BuildIsAi || Skills.Any(s => s.AiSummary.Length > 0);

        public string Tagline =>
            string.Join(" · ", new[] { Element, WeaponType }.Where(s => !string.IsNullOrEmpty(s)));

        /// <summary>For the copy button. Section labels come from the caller (UI language).</summary>
        public string ToPlainText(Func<string, string> label = null)
        {
            string L(string key, string fallback) => label?.Invoke(key) ?? fallback;
            var sb = new StringBuilder();
            sb.AppendLine(string.Join(" · ", new[] { Name, Element, WeaponType }.Where(s => !string.IsNullOrEmpty(s))));
            if (!string.IsNullOrEmpty(Role)) sb.AppendLine(Role);
            foreach (var s in Skills)
            {
                sb.AppendLine().AppendLine(Both(s.EnglishName, s.Name));
                sb.AppendLine(string.IsNullOrEmpty(s.Short) ? s.Description : s.Short);
            }
            if (HasBuild)
            {
                sb.AppendLine().AppendLine(L("Char_Section_Build", "Recommended build"));
                foreach (var g in SetGroups)
                    sb.AppendLine($"{g.PiecesText}: {string.Join(g.Combine ? " + " : " / ", g.Options.Select(o => Both(o.EnglishName, o.Name)))}");
                foreach (var m in MainStats)
                    sb.AppendLine($"{L(m.SlotKey, m.Slot)}: {string.Join(" / ", m.Stats.Select((s, i) => Both(i < m.EnglishStats.Count ? m.EnglishStats[i] : "", s)))}");
                if (SubStats.Count > 0)
                    sb.AppendLine(string.Join(", ", SubStats.Select((s, i) => Both(i < SubStatsEnglish.Count ? SubStatsEnglish[i] : "", s))));
                if (Weapons.Count > 0) sb.AppendLine(string.Join(" / ", Weapons.Select(w => Both(w.EnglishName, w.Name))));
            }
            return sb.ToString().TrimEnd();
        }

        // "Golden Troupe (Złota Trupa)": the game's name first, the translation when it differs.
        private static string Both(string english, string translated)
        {
            if (string.IsNullOrWhiteSpace(english)) return translated ?? "";
            return string.IsNullOrWhiteSpace(translated) || string.Equals(english, translated, StringComparison.OrdinalIgnoreCase)
                ? english : $"{english} ({translated})";
        }
    }

    /// <summary>Builds the translated overview from catalog data. Pure; safe on any thread.</summary>
    public static class CharacterOverviewBuilder
    {
        private static readonly System.Text.RegularExpressions.Regex CompositeName =
            new System.Text.RegularExpressions.Regex(@"^(.+?) \(([^()]+)\)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        /// <summary>Stars, except ZZZ, whose data stores ranks B/A/S as 2/3/4.</summary>
        public static string RarityText(string game, int rarity)
        {
            if (rarity <= 0) return "";
            if (string.Equals(game, "zzz", StringComparison.OrdinalIgnoreCase))
                return rarity >= 4 ? "S" : rarity == 3 ? "A" : "B";
            return new string('★', Math.Min(rarity, 6));
        }

        // A null variant selects the default kit.
        public static CharacterOverviewModel Build(CharacterRecord record, CharacterCatalog catalog, ITranslationLookup lookup,
                                                   string variant = null)
        {
            if (record == null) return null;
            catalog = catalog ?? CharacterCatalog.Empty;
            var variants = record.Variants;
            string chosen = variants.Count == 0 ? ""
                : variants.Contains(variant ?? "") ? variant
                : variants.Contains(record.DefaultVariant) ? record.DefaultVariant
                : variants[0];

            string Exact(string english) =>
                lookup != null && lookup.TryTranslateExact(english, out string t) && !string.IsNullOrEmpty(t) ? t : null;

            string T(string english)
            {
                if (string.IsNullOrEmpty(english)) return "";
                string whole = Exact(english);
                if (whole != null) return whole;
                // Composite names ("Traveler (Hydro)") are not pack keys, but both parts are.
                var m = CompositeName.Match(english);
                return m.Success
                    ? $"{Exact(m.Groups[1].Value) ?? m.Groups[1].Value} ({Exact(m.Groups[2].Value) ?? m.Groups[2].Value})"
                    : english;
            }

            string F(GameText g)
            {
                if (g == null || string.IsNullOrEmpty(g.Template)) return "";
                string translated = T(g.Template).Replace("\\n", "\n");
                return GameTextFormatter.StripMarkup(GameTextFormatter.FillFromParams(g.Template, translated, g.Params));
            }

            bool Untranslated(GameText g) =>
                g != null && !string.IsNullOrWhiteSpace(g.Template) && Exact(g.Template) == null;

            string Stat(string key) =>
                catalog.Stats.TryGetValue(key ?? "", out string label) && !string.IsNullOrEmpty(label) ? T(label) : key ?? "";
            string StatEnglish(string key) =>
                catalog.Stats.TryGetValue(key ?? "", out string label) && !string.IsNullOrEmpty(label) ? label : key ?? "";

            string[] markers = SkillMarkers.ForRecord(catalog.Game, record.Skills, chosen);
            var references = new List<SkillReference>();
            for (int i = 0; i < markers.Length; i++)
            {
                if (markers[i].Length == 0) continue;
                references.Add(new SkillReference(record.Skills[i].Name, markers[i], i));
                string translatedName = T(record.Skills[i].Name);
                if (translatedName != record.Skills[i].Name) references.Add(new SkillReference(translatedName, markers[i], i));
            }
            string A(string text, int self = -1) => SkillMarkers.Annotate(text, references, self);

            var model = new CharacterOverviewModel
            {
                CharacterId = record.Id,
                Game = catalog.Game ?? "",
                Name = record.Name ?? "",
                EnglishName = record.Name ?? "",
                NameGloss = CharacterNames.Gloss(record.Name, Exact),
                ElementKey = record.Element,
                IconUrl = catalog.IconUrl(IconKind.Character, record.Icon),
                SplashUrl = catalog.IconUrl(IconKind.Splash, record.Splash),
                Rarity = record.Rarity,
                RarityText = RarityText(catalog.Game, record.Rarity),
                Element = T(record.Element),
                WeaponType = T(record.WeaponType),
                Role = F(record.Role) is { Length: > 0 } own ? own : TeamRole(record, catalog),
                GameVersion = catalog.GameVersion,
                Variant = chosen,
                Variants = variants,
                // AI skill lines are keyed by the index into the FULL skills list, so filter after indexing.
                Skills = record.Skills.Select((s, i) => (s, i))
                    .Where(x => x.s.Variant.Length == 0 || x.s.Variant == chosen)
                    .Select(x => new OverviewSkill
                    {
                        Kind = x.s.Kind,
                        KindKey = "Char_Kind_" + x.s.Kind,
                        Name = T(x.s.Name),
                        EnglishName = x.s.Name,
                        Marker = markers[x.i],
                        IconUrl = catalog.IconUrl(IconKind.Skill, x.s.Icon),
                        Short = A(F(x.s.Short), x.i),
                        Description = A(F(x.s.Description), x.i),
                        DescriptionInEnglish = lookup != null && Untranslated(x.s.Description),
                        AiSummary = A(AiLine(record.Ai, x.i), x.i),
                    }).ToList(),
                Playstyle = PickAiText(record.Ai, t => t.Playstyle.Count > 0)?.Playstyle
                                .Select(p => A(GameTextFormatter.StripMarkup(p))).ToList()
                            ?? (IReadOnlyList<string>)Array.Empty<string>(),
                Teams = Teams(record.Ai, catalog, A, record.Id),
                TeamHosts = TeamHosts(record, catalog, A),
                StatGoals = StatGoals(record.Ai, catalog, A),
            };
            var image = record.Ai?.Image;
            if (image != null)
            {
                model.AmbienceUrl = image.Url;
                model.AmbienceAlt = GameTextFormatter.StripMarkup(image.Alt.Pick());
                model.AmbienceAspect = image.Width > 0 && image.Height > 0 ? (double)image.Width / image.Height : 0;
                if (image.FocalX is double fx && image.FocalY is double fy)
                {
                    model.AmbienceFocalX = fx;
                    model.AmbienceFocalY = fy;
                }
            }

            // Official data always wins; the AI build only fills a gap.
            var build = record.Build;
            if (build == null && record.Ai?.Build != null)
            {
                build = record.Ai.Build;
                model.BuildIsAi = true;
                model.BuildNote = A(GameTextFormatter.StripMarkup(
                    PickAiText(record.Ai, t => t.BuildNote.Length > 0)?.BuildNote ?? ""));
            }
            string SkillRef(int i) => i >= 0 && i < record.Skills.Count ? SkillMarkers.WithMarker(record.Skills[i].Name, markers[i]) : "";
            if (build == null)
            {
                FillTips(model, record, catalog, T, SkillRef, A); // links, materials and AI picks exist without a build
                return model;
            }

            model.SetGroups = build.Sets
                .Select(choice => new OverviewSetGroup
                {
                    Pieces = choice.Pieces,
                    Combine = choice.Combine,
                    Options = choice.Ids
                        .Where(id => catalog.Sets.ContainsKey(id))
                        .Select(id => (id, set: catalog.Sets[id]))
                        .Select(x => new OverviewSet
                        {
                            Id = x.id,
                            Name = T(x.set.Name),
                            EnglishName = x.set.Name,
                            IconUrl = catalog.IconUrl(IconKind.Set, x.set.Icon),
                            Bonuses = x.set.Bonuses.Select(b => $"{b.Pieces}: {F(b.Text)}").ToList(),
                            BonusItems = x.set.Bonuses.Select(b => new OverviewSetBonus { Pieces = b.Pieces, Text = F(b.Text) }).ToList(),
                        }).ToList(),
                })
                .Where(g => g.Options.Count > 0).ToList();

            model.MainStats = build.MainStats.Select(m => new OverviewMainStat
            {
                Slot = m.Slot,
                SlotKey = "Char_Slot_" + m.Slot,
                Stats = m.Stats.Select(Stat).ToList(),
                EnglishStats = m.Stats.Select(StatEnglish).ToList(),
            }).ToList();

            model.SubStats = build.SubStats.Select(Stat).ToList();
            model.SubStatsEnglish = build.SubStats.Select(StatEnglish).ToList();

            model.Weapons = build.Weapons
                .Where(id => catalog.Weapons.ContainsKey(id))
                .Select(id => (id, w: catalog.Weapons[id]))
                .Select(x => new OverviewWeapon
                {
                    Id = x.id,
                    Name = T(x.w.Name),
                    EnglishName = x.w.Name,
                    EnglishPassiveName = x.w.PassiveName,
                    IconUrl = catalog.IconUrl(IconKind.Weapon, x.w.Icon),
                    Rarity = x.w.Rarity,
                    RarityText = RarityText(catalog.Game, x.w.Rarity),
                    PassiveName = T(x.w.PassiveName),
                    Passive = F(x.w.Passive),
                }).ToList();

            var mates = build.Teammates.Select(catalog.Find).Where(c => c != null).ToList();
            model.Teammates = mates.Select(c => c.Name).ToList();
            model.TeammateCards = mates.Select(c => new OverviewTeammate
            {
                Id = c.Id,
                Name = c.Name,
                IconUrl = catalog.IconUrl(IconKind.Character, c.Icon),
            }).ToList();

            model.HasBuild = model.SetGroups.Count > 0 || model.MainStats.Count > 0 ||
                             model.SubStats.Count > 0 || model.Weapons.Count > 0;
            model.HasOfficialBuild = model.HasBuild && !model.BuildIsAi;
            if (!model.HasBuild) model.BuildIsAi = false;
            FillTips(model, record, catalog, T, SkillRef, A);
            return model;
        }

        // Use in-game English names with skill markers so players can locate them.
        // Translate the explanations.
        private static void FillTips(CharacterOverviewModel model, CharacterRecord record, CharacterCatalog catalog,
                                     Func<string, string> T, Func<int, string> skillRef, Func<string, int, string> annotate)
        {
            var tips = new List<OverviewHighlight>();
            var priority = record.Ai?.Priority;
            string SkillName(int i) => i >= 0 && i < record.Skills.Count ? record.Skills[i].Name : "";

            if (model.HasBuild)
            {
                var g = model.SetGroups.FirstOrDefault();
                if (g != null && g.Options.Count > 0)
                {
                    var shown = g.Combine ? g.Options : g.Options.Take(1).ToList();
                    tips.Add(new OverviewHighlight
                    {
                        LabelKey = "Char_Tip_Set",
                        Text = string.Join(" + ", shown.Select(o => EnglishOr(o.EnglishName, o.Name))),
                        Gloss = Gloss(shown.Select(o => (EnglishOr(o.EnglishName, o.Name), o.Name)), " + "),
                        IconUrl = g.Options[0].IconUrl,
                        ItemId = g.Options[0].Id,
                        IsCombination = g.Combine,
                        IsAi = model.BuildIsAi,
                    });
                }
                // Short percentage labels like ATK% need no gloss.
                var primaries = model.MainStats.Where(m => m.Stats.Count > 0)
                    .Select(m => (English: GI_Subtitles.Views.CharacterOverviewViewModel.ShortStatName(m.EnglishStats.Count > 0 ? m.EnglishStats[0] : m.Stats[0]),
                                  Translated: m.Stats[0]))
                    .Select(s => s.English is "ATK%" or "DEF%" or "HP%" ? (s.English, Translated: s.English) : s)
                    .Where(s => !string.IsNullOrEmpty(s.English)).ToList();
                if (primaries.Count > 0)
                    tips.Add(new OverviewHighlight
                    {
                        LabelKey = "Char_Tip_MainStats",
                        Text = string.Join(" · ", primaries.Select(s => s.English)),
                        Gloss = Gloss(primaries, " · "),
                        IsAi = model.BuildIsAi,
                    });
                if (model.Weapons.Count > 0)
                {
                    var w = model.Weapons[0];
                    tips.Add(new OverviewHighlight
                    {
                        LabelKey = "Char_Tip_Weapon",
                        Text = EnglishOr(w.EnglishName, w.Name),
                        Gloss = Gloss(new[] { (EnglishOr(w.EnglishName, w.Name), w.Name) }, ""),
                        IconUrl = w.IconUrl,
                        ItemId = w.Id,
                        IsAi = model.BuildIsAi,
                    });
                }
            }
            else if (priority != null)
            {
                string setId = priority.Sets.FirstOrDefault(catalog.Sets.ContainsKey);
                var set = setId == null ? null : catalog.Sets[setId];
                if (set != null)
                    tips.Add(new OverviewHighlight
                    {
                        LabelKey = "Char_Tip_Set", Text = set.Name, Gloss = Gloss(new[] { (set.Name, T(set.Name)) }, ""),
                        IconUrl = catalog.IconUrl(IconKind.Set, set.Icon), ItemId = setId, IsAi = true,
                    });
                string weaponId = priority.Weapons.FirstOrDefault(catalog.Weapons.ContainsKey);
                var weapon = weaponId == null ? null : catalog.Weapons[weaponId];
                if (weapon != null)
                    tips.Add(new OverviewHighlight
                    {
                        LabelKey = "Char_Tip_Weapon", Text = weapon.Name, Gloss = Gloss(new[] { (weapon.Name, T(weapon.Name)) }, ""),
                        IconUrl = catalog.IconUrl(IconKind.Weapon, weapon.Icon), ItemId = weaponId, IsAi = true,
                    });
            }

            // Leveling: the game's own order wins; the AI order only fills a gap.
            var order = record.Leveling.Where(i => SkillName(i).Length > 0).ToList();
            bool levelingIsAi = false;
            if (order.Count == 0 && priority != null)
            {
                order = priority.Skills.Where(i => SkillName(i).Length > 0).ToList();
                levelingIsAi = true;
            }
            if (order.Count > 0)
                tips.Add(new OverviewHighlight { LabelKey = "Char_Tip_Leveling", Text = string.Join(" → ", order.Select(skillRef)), IsAi = levelingIsAi });
            model.Leveling = order.Select(SkillName).ToList();
            model.LevelingIsAi = order.Count > 0 && levelingIsAi;

            var worth = priority?.Progression.Where(i => SkillName(i).Length > 0).ToList();
            if (worth != null && worth.Count > 0)
                tips.Add(new OverviewHighlight { LabelKey = "Char_Tip_WorthIt", Text = string.Join(", ", worth.Select(skillRef)), IsAi = true });

            model.Highlights = tips;

            IReadOnlyList<OverviewMaterial> Mats(IReadOnlyList<MaterialCost> list) => (list ?? Array.Empty<MaterialCost>())
                .Select(mc => new OverviewMaterial
                {
                    Name = T(mc.Name), EnglishName = mc.Name, Count = mc.Count, IconUrl = catalog.IconUrl(IconKind.Material, mc.Icon),
                })
                .ToList();
            model.MaterialsAscension = Mats(record.Materials?.Ascension);
            model.MaterialsSkills = Mats(record.Materials?.Skills);

            model.Links = record.Links.Select(l => new OverviewLink
            {
                Site = l.Site,
                Label = l.Label,
                Url = l.Url,
                IconKey = LinkHosts.KeyFor(l.Url),
                Monogram = LinkHosts.MonogramFor(l.Url),
            }).ToList();

            var guide = PickAiText(record.Ai, t => t.Guide.Count > 0)?.Guide ?? Array.Empty<GuideSection>();
            // "Build and why" speaks of its own first picks. Where the build table leads with others, the page would name two
            // bests, so the part goes, as on the site (older-guide.ts).
            bool Another(string tip, IReadOnlyList<string> picks) =>
                tips.FirstOrDefault(t => t.LabelKey == tip)?.ItemId is { Length: > 0 } best && picks?.Count > 0 && picks[0] != best;
            bool otherBest = priority != null && (Another("Char_Tip_Set", priority.Sets) || Another("Char_Tip_Weapon", priority.Weapons));
            model.Guide = guide.Select(s => new OverviewGuideSection
            {
                Heading = GameTextFormatter.StripMarkup(s.Heading),
                Body = annotate(GameTextFormatter.StripMarkup(s.Body), -1),
                Topic = TopicOf(s.Heading),
            }).Where(s => !(otherBest && s.Topic == "build")).ToList();

            model.PageUrlPl = CharacterPageLink.For(record, catalog, "pl-PL");
            model.PageUrlEn = CharacterPageLink.For(record, catalog, "en-US");
        }

        // The guide's parts have the same headings on every page; the ranks part is named by the game's word for them
        // (guide-topics.ts on the site).
        private static string TopicOf(string heading)
        {
            string h = (heading ?? "").Trim().ToLowerInvariant();
            if (h is "build and why" or "build i dlaczego taki") return "build";
            return RankWords.Any(h.Contains) ? "ranks" : "";
        }

        private static readonly string[] RankWords = { "constellation", "konstelac", "eidolon", "mindscape", "resonance chain" };

        /// <summary>
        /// Joins the site's long build guide to the page (null takes it away). The build table decides what is best: the guide's
        /// reasons for a set or a weapon are kept only when its first pick is the one the page already leads with, because the table
        /// comes with the game's newest data and the guide can be a version behind. A way to play goes to the team with its members.
        /// </summary>
        internal static void AddGuide(CharacterOverviewModel model, BuildGuide guide, CharacterRecord record, CharacterCatalog catalog)
        {
            if (model == null) return;
            model.BuildGuideBody = guide?.Body;
            if (guide == null || record == null || catalog == null)
            {
                model.BuildGuide = null;
                return;
            }

            string[] markers = SkillMarkers.ForRecord(catalog.Game, record.Skills, model.Variant);
            var references = markers.Select((m, i) => new SkillReference(record.Skills[i].Name, m, i)).Where(r => r.Marker.Length > 0).ToList();
            string Clean(string text) => SkillMarkers.Annotate(GameTextFormatter.StripMarkup(text ?? "").Trim(), references);
            AiLocalized Both(AiLocalized v) => new AiLocalized { En = Clean(v?.En), Pl = Clean(v?.Pl) } is { IsEmpty: false } text ? text : AiLocalized.Empty;
            List<AiLocalized> Lines(BuildGuide.Lines v)
            {
                string At(string[] list, int i) => i < list?.Length ? list[i] : "";
                return Enumerable.Range(0, Math.Max(v?.En?.Length ?? 0, v?.Pl?.Length ?? 0))
                    .Select(i => Both(new AiLocalized { En = At(v.En, i), Pl = At(v.Pl, i) })).Where(t => !t.IsEmpty).ToList();
            }

            OverviewGuidePick Weapon(string id, BuildGuide.Pick words = null) => id != null && catalog.Weapons.TryGetValue(id, out var w)
                ? new OverviewGuidePick { Name = w.Name, IconUrl = catalog.IconUrl(IconKind.Weapon, w.Icon), Tag = Both(words?.Tag), When = Both(words?.Who) } : null;
            OverviewGuidePick Set(string id, BuildGuide.Pick words = null) => id != null && catalog.Sets.TryGetValue(id, out var s)
                ? new OverviewGuidePick { Name = s.Name, IconUrl = catalog.IconUrl(IconKind.Set, s.Icon), Tag = Both(words?.Tag), When = Both(words?.Who) } : null;

            // A reason for four pieces of a set is not a reason for two of it beside two of another, so a combination has no "best" here.
            string Best(string tip) => model.Highlights.FirstOrDefault(h => h.LabelKey == tip) is { IsCombination: false } h ? h.ItemId : "";
            string bestSet = Best("Char_Tip_Set"), bestWeapon = Best("Char_Tip_Weapon");
            (AiLocalized Why, List<OverviewGuidePick> Others) Compared(BuildGuide.Pick[] picks, string best, Func<string, BuildGuide.Pick, OverviewGuidePick> item)
            {
                // The first entry as the guide has it: in a damaged one the second must not pass for the best.
                return best.Length == 0 || picks?.FirstOrDefault() is not { } first || first.Id != best ? (AiLocalized.Empty, [])
                    : (Both(first.Text), picks.Skip(1).Where(p => p != null).Select(p => item(p.Id, p)).Where(p => p is { When.IsEmpty: false }).ToList());
            }
            var sets = Compared(guide.Sets, bestSet, Set);
            var weapons = Compared(guide.Weapons, bestWeapon, Weapon);

            int TeamOf(string[] members) => members == null ? -1
                : model.Teams.ToList().FindIndex(t => !t.MissingFromCatalog && t.Members.Count == members.Length && t.Members.All(m => members.Contains(m.Id)));

            var ways = new Dictionary<int, OverviewGuideWay>();
            foreach (var w in guide.Variants ?? [])
            {
                if (w == null || TeamOf(w.Team) is not (>= 0 and var team) || Both(w.When).IsEmpty) continue;
                var swaps = new List<OverviewGuidePick>();
                if (!w.Main && w.Weapon != null && w.Weapon.Id != bestWeapon) swaps.Add(Weapon(w.Weapon.Id));
                if (!w.Main && w.Set != bestSet) swaps.Add(Set(w.Set));
                ways.TryAdd(team, new OverviewGuideWay
                {
                    When = Both(w.When), How = Both(w.How), Watch = Both(w.Watch), Swaps = swaps.Where(p => p != null).ToList(),
                    Stats = w.Main ? [] : new[] { Both(w.MainStats), Both(w.Goals) }.Where(t => !t.IsEmpty).ToList(),
                });
            }

            // Only the upgrades this character has: words about another would take the page's own advice away and put nothing there.
            var ranks = model.Skills.Where(s => SkillMarkers.IsRankKind(s.Kind)).Select((s, i) => SkillMarkers.RankLetterOfKind(s.Kind) + (i + 1)).ToHashSet();
            var budget = guide.F2p == null ? null : new OverviewGuideBudget
            {
                Weapon = Weapon(guide.F2p.Weapon), Set = Set(guide.F2p.Set), TeamIndex = TeamOf(guide.F2p.Team),
                Text = Both(guide.F2p.Text), Skip = Lines(guide.F2p.Skip),
            };
            model.BuildGuide = new OverviewBuildGuide
            {
                Lead = Both(guide.Take?.Lead), Strengths = Lines(guide.Take?.Strengths), Weak = Lines(guide.Take?.Weak),
                BuildIf = Both(guide.Take?.BuildIf), SkipIf = Both(guide.Take?.SkipIf),
                SetWhy = sets.Why, OtherSets = sets.Others, WeaponWhy = weapons.Why, OtherWeapons = weapons.Others,
                StatsLead = Both(guide.Stats?.Lead),
                StatFacts = (guide.Stats?.Facts ?? []).Where(f => f != null).Select(f => new OverviewGuideFact { Label = Both(f.K), Text = Both(f.V) })
                    .Where(f => !f.Text.IsEmpty).ToList(),
                Leveling = Both(guide.Skills?.Text),
                Buttons = Both(guide.Buttons),
                // Its text speaks of the weapon and the set by name: with one this PC's data does not know, the whole part waits for the data.
                Budget = budget is null or { Weapon: null, Set: null } || (guide.F2p.Weapon != null && budget.Weapon == null)
                    || (guide.F2p.Set != null && budget.Set == null) ? null : budget,
                RanksLead = Both(guide.Upgrades?.Lead),
                Ranks = (guide.Upgrades?.Items ?? []).Where(r => r is { N: not null, Verdict: "pick" or "nice" or "skip" } && ranks.Contains(r.N) && !Both(r.Text).IsEmpty)
                    .GroupBy(r => r.N, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => new OverviewGuideRank { Verdict = g.First().Verdict, Text = Both(g.First().Text) }, StringComparer.Ordinal),
                Ways = ways,
            };
        }

        private static string EnglishOr(string english, string translated) =>
            string.IsNullOrWhiteSpace(english) ? translated ?? "" : english;

        // The translated names joined, or "" when every one reads the same as the English.
        private static string Gloss(IEnumerable<(string English, string Translated)> names, string separator)
        {
            var list = names.ToList();
            bool differs = list.Any(n => !string.IsNullOrWhiteSpace(n.Translated) &&
                                         !string.Equals(n.English, n.Translated, StringComparison.OrdinalIgnoreCase));
            return differs
                ? string.Join(separator, list.Select(n => string.IsNullOrWhiteSpace(n.Translated) ? n.English : n.Translated))
                : "";
        }

        // Show teams with at least two known members.
        // Keep card order consistent with the reverse index.
        private static IReadOnlyList<OverviewTeam> Teams(CharacterAi ai, CharacterCatalog catalog, Func<string, int, string> annotate,
                                                         string selfId) =>
            CharacterTeamIndex.ShownTeams(ai, catalog)
                .Select(t => new OverviewTeam
                {
                    MissingFromCatalog = t.Members.Any(id => catalog.Find(id) == null),
                    Name = GameTextFormatter.StripMarkup(t.Name.Pick()),
                    Source = t.Source,
                    Slot = Array.IndexOf(SlotOrder, t.Slot) >= 0 ? t.Slot : "",
                    Why = annotate(GameTextFormatter.StripMarkup(t.Why.Pick()), -1),
                    Members = t.Members.Select(catalog.Find).Where(c => c != null).Select(c => new OverviewTeamMember
                    {
                        Id = c.Id,
                        Name = c.Name,
                        Role = t.Roles.TryGetValue(c.Id, out var role) ? annotate(GameTextFormatter.StripMarkup(role.Pick()), -1) : "",
                        IconUrl = catalog.IconUrl(IconKind.Character, c.Icon),
                        Rank = RankOf(t, c.Id),
                        RankLabel = RankLabelOf(t, c.Id, catalog.Game),
                    }).ToList(),
                    Rotations = Rotations(t, catalog, selfId),
                })
                .ToList();

        // Omit the whole rotation if any member is missing. Number combo footnotes in turn order.
        private static IReadOnlyList<OverviewRotation> Rotations(AiTeam team, CharacterCatalog catalog, string selfId)
        {
            if (team.Rotations.Count == 0) return Array.Empty<OverviewRotation>();
            var list = new List<OverviewRotation>();
            foreach (var r in team.Rotations)
            {
                var members = r.Steps.Select(s => catalog.Find(s.Member)).ToList();
                if (members.Any(m => m == null)) continue;
                var combos = new List<OverviewRotationCombo>();
                var markers = new Dictionary<string, string>(StringComparer.Ordinal);
                var steps = new List<OverviewRotationStep>();
                for (int i = 0; i < r.Steps.Count; i++)
                {
                    var member = members[i];
                    var actions = new List<OverviewRotationAction>();
                    foreach (var a in r.Steps[i].Actions)
                    {
                        string marker = "";
                        if ((a.Action == RotationNotation.Combo || a.Alt == RotationNotation.Combo) && r.Combo.TryGetValue(member.Id, out string raw))
                        {
                            string text = GameTextFormatter.StripMarkup(raw).Trim();
                            if (text.Length > 0 && !markers.TryGetValue(member.Id, out marker))
                            {
                                marker = markers[member.Id] = RotationNotation.Marker(markers.Count);
                                combos.Add(new OverviewRotationCombo { Marker = marker, MemberName = member.Name, Text = text });
                            }
                        }
                        actions.Add(ActionOf(a, member, catalog, marker ?? ""));
                    }
                    steps.Add(new OverviewRotationStep
                    {
                        MemberId = member.Id,
                        MemberName = member.Name,
                        IsSelf = member.Id == selfId,
                        IconUrl = catalog.IconUrl(IconKind.Character, member.Icon),
                        Actions = actions,
                        Note = GameTextFormatter.StripMarkup(r.Steps[i].Note ?? "").Trim(),
                    });
                }
                bool suggested = r.Origin == RotationNotation.OriginModel;
                list.Add(new OverviewRotation
                {
                    IsSuggested = suggested, SourceUrl = RotationSource.Normalize(r.Source),
                    Variant = GameTextFormatter.StripMarkup(r.Variant ?? "").Trim(), Steps = steps, Combos = combos,
                });
            }
            return list;
        }

        private static OverviewRotationAction ActionOf(RotationAction a, CharacterRecord member, CharacterCatalog catalog, string marker)
        {
            var action = new OverviewRotationAction
            {
                Action = a.Action, Count = a.Count, Marker = marker, Hold = a.Hold, Optional = a.Optional, Alt = a.Alt ?? "",
            };
            var skill = RotationSkill(catalog.Game, member, a.Action);
            if (skill != null)
            {
                action.SkillName = skill.Name;
                action.IconUrl = catalog.IconUrl(IconKind.Skill, skill.Icon);
            }
            action.Name = RotationNotation.Name(a.Action, catalog.Game, action.SkillName);
            if (action.Alt.Length > 0)
            {
                var alt = RotationSkill(catalog.Game, member, action.Alt);
                if (alt != null)
                {
                    action.AltSkillName = alt.Name;
                    action.AltIconUrl = catalog.IconUrl(IconKind.Skill, alt.Icon);
                }
                action.AltName = RotationNotation.Name(action.Alt, catalog.Game, action.AltSkillName);
            }
            action.Description = RotationNotation.Describe(action.Name, action.AltName, a.Count, marker,
                RotationNotation.Flags(action.Alt.Length > 0, a.Hold, a.Optional, RotationWords.English));
            return action;
        }

        private static readonly System.Text.RegularExpressions.Regex UltimateName =
            new System.Text.RegularExpressions.Regex(@"^Ultimate\b", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        // E, Q and N map to the first skill, ultimate and basic attack in the default kit.
        // ZZZ uses special for E and the chain named “Ultimate: …” for Q.
        internal static CharacterSkill RotationSkill(string game, CharacterRecord member, string action)
        {
            if (member == null) return null;
            bool zzz = string.Equals(game, "zzz", StringComparison.OrdinalIgnoreCase);
            string kind = action == RotationNotation.Skill ? (zzz ? "special" : "skill")
                : action == RotationNotation.Burst ? (zzz ? "chain" : "ultimate")
                : action == RotationNotation.Normal ? "basic" : null;
            if (kind == null) return null;
            string kit = RotationKit(member);
            var own = member.Skills.Where(s => s.Kind == kind && (kit == null || s.Variant.Length == 0 || s.Variant == kit)).ToList();
            return (zzz && action == RotationNotation.Burst ? own.FirstOrDefault(s => UltimateName.IsMatch(s.Name)) : null) ?? own.FirstOrDefault();
        }

        // The site's kitStates(member)[0]: the default kit, else "original", else the first; null (every skill) for one kit.
        private static string RotationKit(CharacterRecord member)
        {
            var found = member.Variants;
            string first = member.DefaultVariant.Length > 0 ? member.DefaultVariant : found.Contains("original") ? "original" : found.FirstOrDefault();
            return first != null && 1 + found.Count(v => v != first) > 1 ? first : null;
        }

        private static int? RankOf(AiTeam team, string id) => team.Ranks.TryGetValue(id, out int rank) ? rank : (int?)null;

        private static string RankLabelOf(AiTeam team, string id, string game) =>
            RankOf(team, id) is int rank ? SkillMarkers.RankLabel(game, rank) : "";

        // Match the site with short percentage labels and skip unknown stat keys.
        private static IReadOnlyList<OverviewStatGoal> StatGoals(CharacterAi ai, CharacterCatalog catalog, Func<string, int, string> annotate)
        {
            if (ai == null || ai.StatGoals.Count == 0) return Array.Empty<OverviewStatGoal>();
            string Note(string text) => annotate(GameTextFormatter.StripMarkup(text ?? "").Trim(), -1);
            var goals = new List<OverviewStatGoal>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var g in ai.StatGoals)
            {
                string key = g.Stat ?? "";
                if (!catalog.Stats.TryGetValue(key, out string english) || string.IsNullOrWhiteSpace(english) || !seen.Add(key)) continue;
                string label = catalog.StatsShort.TryGetValue(key, out string shortName) ? shortName : english.Trim();
                var note = new AiLocalized { En = Note(g.Note?.En), Pl = Note(g.Note?.Pl) };
                goals.Add(new OverviewStatGoal
                {
                    Stat = label, Min = g.Min, Max = g.Max, Unit = g.Unit ?? "", Open = g.Open,
                    Note = note.IsEmpty ? AiLocalized.Empty : note,
                });
            }
            return goals;
        }

        private static IReadOnlyList<OverviewTeamHost> TeamHosts(CharacterRecord record, CharacterCatalog catalog, Func<string, int, string> annotate) =>
            CharacterTeamIndex.HostsOf(catalog, record.Id)
                .Select(h => new OverviewTeamHost
                {
                    HostId = h.Host.Id,
                    HostName = h.Host.Name,
                    IconUrl = catalog.IconUrl(IconKind.Character, h.Host.Icon),
                    TeamName = GameTextFormatter.StripMarkup(h.Team.Name.Pick()),
                    Role = h.Team.Roles.TryGetValue(record.Id, out var role) ? annotate(GameTextFormatter.StripMarkup(role.Pick()), -1) : "",
                    Rank = RankOf(h.Team, record.Id),
                    RankLabel = RankLabelOf(h.Team, record.Id, catalog.Game),
                })
                .ToList();

        private static readonly string[] SlotOrder = { "best", "budget", "alternative", "upcoming", "earlier" };

        // For Genshin and Star Rail use the role from the best team, ranked by slot then data order.
        private static string TeamRole(CharacterRecord record, CharacterCatalog catalog)
        {
            if (record.Ai == null) return "";
            int Rank(string slot) { int i = Array.IndexOf(SlotOrder, slot); return i < 0 ? SlotOrder.Length : i; }
            var team = record.Ai.Teams
                .Where(t => t.Members.Count(id => catalog.Find(id) != null) >= 2 && t.Roles.TryGetValue(record.Id, out var r) && r.En.Length > 0)
                .OrderBy(t => Rank(t.Slot))
                .FirstOrDefault();
            return team == null ? "" : GameTextFormatter.StripMarkup(team.Roles[record.Id].Pick());
        }

        private static AiText PickAiText(CharacterAi ai, Func<AiText, bool> has) =>
            ai == null ? null : ai.Pl != null && has(ai.Pl) ? ai.Pl : ai.En != null && has(ai.En) ? ai.En : null;

        private static string AiLine(CharacterAi ai, int skillIndex)
        {
            var text = PickAiText(ai, t => t.Skills.ContainsKey(skillIndex));
            return text == null ? "" : GameTextFormatter.StripMarkup(text.Skills[skillIndex]);
        }
    }
}
