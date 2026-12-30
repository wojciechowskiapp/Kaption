using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Threading;
using GI_Subtitles.Services.Characters;

namespace GI_Subtitles.Views
{
    // Sizes are in DIPs. Decode once at twice the display size and share through IconImages.
    public static class OverviewImageSizes
    {
        public const int Portrait = 84;
        public const int Skill = 40;
        public const int Rank = 36;
        public const int Set = 24;
        public const int Weapon = 40;
        public const int Member = 44;
        public const int Material = 20;
        public const int Tip = 28;
        public const int Fact = 32;
        public const int Ambience = 300;
        public const int SplashDecodeHeight = 760;
        public const int HeroPortrait = 200;
        // Match the updater's 1216×688 backdrop.
        public const int HeroAmbienceDecodeHeight = 688;
    }

    // Adapts the character model for display without introducing WPF types into the service.
    public sealed class CharacterOverviewViewModel : INotifyPropertyChanged
    {
        public const int TeamHostCap = 6;

        private readonly Color _hue;
        private ImageSource _heroArt;
        private ImageSource _heroAmbience;
        private bool _darkSurface;
        private bool _allTeamHostsShown;
        private bool _canOpenCharacters;
        private string _siteLanguage = "pl";
        private RotationWords _rotationWords = RotationWords.English;

        public CharacterOverviewViewModel(CharacterOverviewModel model)
        {
            Model = model ?? throw new ArgumentNullException(nameof(model));
            Game = model.Game.Length > 0 ? model.Game : InferGame(model);

            _hue = ElementPalette.For(Game, model.ElementKey);
            ElementFill = ElementPalette.Brush(_hue);
            ElementInk = ElementPalette.Brush(ElementPalette.InkOn(_hue));
            ElementSoft = ElementPalette.Brush(_hue, 0x40);
            ElementWash = ElementPalette.Brush(_hue, 0x1F);
            HeroWash = Wash(_hue);
            HeroTint = Tint(_hue);

            var skills = model.Skills.Where(s => !SkillMarkers.IsRankKind(s.Kind)).ToList();
            Skills = skills.Select((s, i) => SkillRow.From(s, showKind: i == 0 || skills[i - 1].Kind != s.Kind)).ToList();
            HasAiSummaries = skills.Any(s => s.AiSummary.Length > 0);

            ProgressionKey = model.Skills.FirstOrDefault(s => SkillMarkers.IsRankKind(s.Kind)) is { } rank ? "Char_Tab_" + rank.Kind.ToLowerInvariant() : "";

            SetGroups = model.SetGroups.Select(SetGroupRow.From).Where(g => g.Options.Count > 0).ToList();
            // Show the game's terms first so players can match translated items
            // to their inventory.
            MainStats = model.MainStats.Where(m => m.Stats.Count > 0).Select(m =>
            {
                var english = m.Stats.Select((s, i) => ShortStatName(i < m.EnglishStats.Count && m.EnglishStats[i].Length > 0 ? m.EnglishStats[i] : s)).ToList();
                return new MainStatRow
                {
                    SlotKey = m.SlotKey,
                    Icon = SlotIcons.For(m.Slot),
                    Primary = english[0],
                    Alternatives = english.Count > 1 ? " / " + string.Join(" / ", english.Skip(1)) : "",
                    Gloss = GlossOf(english, GlossInputs(english, m.Stats), " / "),
                };
            }).ToList();
            SubStats = model.SubStats.Select((s, i) =>
            {
                string english = ShortStatName(i < model.SubStatsEnglish.Count && model.SubStatsEnglish[i].Length > 0 ? model.SubStatsEnglish[i] : s);
                return new RankedStat { Rank = i + 1, Name = english, Gloss = GlossOf(new[] { english }, GlossInputs(new[] { english }, new[] { s }), "") };
            }).ToList();
            Weapons = model.Weapons.Select(w => new WeaponRow(w, Game)).ToList();
            StatGoals = StatGoalRow.For(model.StatGoals, _siteLanguage);

            MaterialsAscension = model.MaterialsAscension.Select(m => new MaterialRow(m)).ToList();
            MaterialsSkills = model.MaterialsSkills.Select(m => new MaterialRow(m)).ToList();
            Links = model.Links.Select(l => new LinkRow(l.Label, l.Url, l.IconKey, l.Monogram)).ToList();

            BuildGuideRows();
            // The guide's first section is the summary "at a glance"; the rest is the article further down. Where the long build
            // guide says the same better, the older part goes, and its one-sentence verdict takes the summary's place on top.
            var site = model.BuildGuide;
            var older = model.Guide.Where(g => !(g.Topic == "build" && site != null && !(site.SetWhy.IsEmpty && site.WeaponWhy.IsEmpty)) &&
                                               !(g.Topic == "ranks" && site?.Ranks.Count > 0)).ToList();
            if (HasVerdict)
            {
                Summary = Array.Empty<GuideBlock>();
                Guide = older.Select(g => new GuideRow(g.Heading, g.Body, expanded: false)).ToList();
            }
            else if (older.Count > 0)
            {
                Summary = GuideBlock.Parse(older[0].Body);
                Guide = older.Skip(1).Select((g, i) => new GuideRow(g.Heading, g.Body, expanded: i == 0)).ToList();
            }
            else
            {
                Summary = model.Playstyle.Select(p => new GuideBlock(p, bullet: true)).ToList();
                Guide = Array.Empty<GuideRow>();
            }

            Facts = BuildFacts(model, Skills);
            TeamHosts = model.TeamHosts.Select(h => new TeamHostRow(h)).ToList();
            TeammateCards = model.TeammateCards.Count > 0
                ? model.TeammateCards.Select(t => new TeammateChip(t.Name, t.IconPath)).ToList()
                : model.Teammates.Select(n => new TeammateChip(n, null)).ToList();
            Sections = BuildSections();

            _heroArt = HeroArtCached(model);
            if (_heroArt == null && (model.SplashPath != null || model.IconPath != null))
                Later(() => LoadHeroArt(model), a => { _heroArt = a; Changed(nameof(HeroArt)); Changed(nameof(HasSplash)); Changed(nameof(HasPortraitArt)); Changed(nameof(HasNoArt)); });
            if (HasAmbience)
            {
                _heroAmbience = IconImages.LargeCachedOrNull(model.AmbiencePath, OverviewImageSizes.HeroAmbienceDecodeHeight);
                if (_heroAmbience == null)
                    Later(() => IconImages.LoadLarge(model.AmbiencePath, OverviewImageSizes.HeroAmbienceDecodeHeight),
                        a => { _heroAmbience = a; Changed(nameof(HeroAmbience)); Changed(nameof(HasHeroAmbience)); });
            }
        }

        // Repair a shared portrait only once. Both hosts keep initials until decoding succeeds.
        internal static Task<bool> FetchVisualsAsync(CharacterOverviewModel model, CharacterImageCache cache) =>
            Task.Run(async () =>
            {
                static bool Readable(string path) => IconImages.Load(path, OverviewImageSizes.Member) != null;
                bool fetched = await CharacterIcons.FetchMissingAsync(model, cache).ConfigureAwait(false);
                // Even a file with a valid signature can be truncated. Check new paths once.
                var repairs = model.UnreadablePortraits.Concat(Unreadable(model))
                    .DistinctBy(m => m.Path)
                    .Select(m => cache.RepairPortraitAsync(m.Url, m.Path, Readable))
                    .ToArray();
                var repaired = await Task.WhenAll(repairs).ConfigureAwait(false);
                model.UnreadablePortraits = [];
                return fetched || repaired.Any(path => path != null);
            });

        private static IEnumerable<(string Url, string Path)> Unreadable(CharacterOverviewModel model) =>
            model.Teams.SelectMany(t => t.Members).Select(m => (m.IconUrl, m.IconPath))
                .Concat(model.TeammateCards.Select(m => (m.IconUrl, m.IconPath)))
                .Concat(model.TeamHosts.Select(m => (m.IconUrl, m.IconPath)))
                .Append((model.IconUrl, model.IconPath))
                .Where(m => m.IconPath != null).DistinctBy(m => m.IconPath)
                .Where(m => IconImages.Load(m.IconPath, OverviewImageSizes.Member) == null && m.IconUrl != null);

        // Decode before building the view so disk access and image work stay off the UI thread.
        public static void PrepareVisuals(CharacterOverviewModel model)
        {
            if (model == null) return;
            LoadHeroArt(model);
            IconImages.Load(model.IconPath, OverviewImageSizes.Portrait);
            IconImages.LoadLarge(model.AmbiencePath, OverviewImageSizes.HeroAmbienceDecodeHeight);
            foreach (var s in model.Skills)
                IconImages.Load(s.IconPath, SkillMarkers.IsRankKind(s.Kind) ? OverviewImageSizes.Rank : OverviewImageSizes.Skill);
            foreach (var o in model.SetGroups.SelectMany(g => g.Options)) IconImages.Load(o.IconPath, OverviewImageSizes.Set);
            foreach (var w in model.Weapons) IconImages.Load(w.IconPath, OverviewImageSizes.Weapon);
            // A second open view can finish the repair before our fetch starts.
            // Remember the initial failures.
            model.UnreadablePortraits = Unreadable(model).ToArray();
            foreach (var s in model.Teams.SelectMany(t => t.Rotations).SelectMany(r => r.Steps))
            {
                IconImages.Load(s.IconPath, OverviewImageSizes.Member);
                foreach (var a in s.Actions)
                {
                    IconImages.Load(a.IconPath, OverviewImageSizes.Skill);
                    IconImages.Load(a.AltIconPath, OverviewImageSizes.Skill);
                }
            }
            foreach (var h in model.Highlights) IconImages.Load(h.IconPath, OverviewImageSizes.Tip);
            foreach (var p in model.BuildGuide?.Picks ?? []) IconImages.Load(p.IconPath, OverviewImageSizes.Weapon);
            foreach (var m in model.MaterialsAscension.Concat(model.MaterialsSkills)) IconImages.Load(m.IconPath, OverviewImageSizes.Material);
        }

        private static ImageSource LoadHeroArt(CharacterOverviewModel model) =>
            model.SplashPath != null
                ? IconImages.LoadLarge(model.SplashPath, OverviewImageSizes.SplashDecodeHeight)
                : IconImages.Load(model.IconPath, OverviewImageSizes.HeroPortrait);

        private static ImageSource HeroArtCached(CharacterOverviewModel model) =>
            model.SplashPath != null
                ? IconImages.LargeCachedOrNull(model.SplashPath, OverviewImageSizes.SplashDecodeHeight)
                : IconImages.CachedOrNull(model.IconPath, OverviewImageSizes.HeroPortrait);

        private static Brush Wash(Color hue)
        {
            var brush = new LinearGradientBrush(Color.FromArgb(0x24, hue.R, hue.G, hue.B), Color.FromArgb(0x08, hue.R, hue.G, hue.B), 0);
            brush.Freeze();
            return brush;
        }

        private static Brush Tint(Color hue)
        {
            var brush = new LinearGradientBrush { StartPoint = new System.Windows.Point(0, 0), EndPoint = new System.Windows.Point(0, 1) };
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, hue.R, hue.G, hue.B), 0.35));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x2E, hue.R, hue.G, hue.B), 0.8));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x1F, hue.R, hue.G, hue.B), 1));
            brush.Freeze();
            return brush;
        }

        internal void SetSiteLanguage(string language)
        {
            if (string.IsNullOrEmpty(language) || string.Equals(language, _siteLanguage, StringComparison.OrdinalIgnoreCase)) return;
            _siteLanguage = language;
            Changed(nameof(PageUrl));
            Changed(nameof(TeamUrl));
            Changed(nameof(HasPageUrl));
            StatGoals = StatGoalRow.For(Model.StatGoals, language);
            Changed(nameof(StatGoals));
            if (Model.BuildGuide == null) return;
            BuildGuideRows();
            foreach (string name in new[] { nameof(Verdict), nameof(Tips), nameof(OtherSets), nameof(OtherWeapons), nameof(Buttons),
                                            nameof(RanksLead), nameof(Progression), nameof(Budget) }) Changed(name);
            ShowTeamsAgain();
        }

        // Everything the long build guide adds a sentence to, in the interface's language (Polish first, English where it is missing).
        private void BuildGuideRows()
        {
            var guide = Model.BuildGuide;
            string Text(AiLocalized v) => v.PickFor(_siteLanguage);
            // When the whole build is an AI pick the section says so once; otherwise each AI line does.
            Tips = Model.Highlights.Where(h => !(h.LabelKey == "Char_Tip_WorthIt" && guide?.Ranks.Count > 0 && WorthIt().Length == 0))
                .Select(h => new TipRow(h, Game, guide, Text, h.LabelKey == "Char_Tip_WorthIt" && guide?.Ranks.Count > 0 ? WorthIt() : null)
                {
                    ShowAiTag = h.IsAi && !(Model.HasBuild && Model.BuildIsAi),
                }).ToList();
            var ranks = Model.Skills.Where(s => SkillMarkers.IsRankKind(s.Kind)).ToList();
            Progression = ranks.Select((s, i) => new ProgressionRow(RankName(s, i), s, isFirst: i == 0, isLast: i == ranks.Count - 1,
                guide?.Ranks.GetValueOrDefault(RankName(s, i)), Text)).ToList();
            Teams = TeamRows();
            Verdict = guide is { Lead.IsEmpty: false } ? new GuideVerdictRow(guide, Text) : null;
            OtherSets = new GuideOthersRow(guide?.OtherSets ?? [], Text);
            OtherWeapons = new GuideOthersRow(guide?.OtherWeapons ?? [], Text);
            Buttons = guide == null ? "" : Text(guide.Buttons);
            RanksLead = guide == null || Progression.All(r => !r.HasVerdict) ? "" : Text(guide.RanksLead);
            Budget = guide?.Budget == null ? null : new GuideBudgetRow(guide.Budget, Teams, Text);

            static string RankName(OverviewSkill s, int i) => SkillMarkers.RankLetterOfKind(s.Kind) + (i + 1);
            // The checklist names the ranks the guide picks, so it never says another than the ladder below.
            string WorthIt() => string.Join(", ", Model.Skills.Where(s => SkillMarkers.IsRankKind(s.Kind))
                .Where((s, i) => guide.Ranks.GetValueOrDefault(RankName(s, i))?.Verdict == "pick")
                .Select(s => SkillMarkers.WithMarker(string.IsNullOrEmpty(s.EnglishName) ? s.Name : s.EnglishName, s.Marker)));
        }

        private List<TeamCardRow> TeamRows() => Model.Teams.Select((t, i) => new TeamCardRow(t, _rotationWords,
            Model.BuildGuide?.Ways.GetValueOrDefault(i) is { } way ? new GuideWayRow(way, v => v.PickFor(_siteLanguage)) : null)).ToList();

        internal void SetRotationWords(RotationWords words)
        {
            if (words == null || words == _rotationWords) return;
            _rotationWords = words;
            if (!Model.Teams.Any(t => t.Rotations?.Count > 0)) return;
            Teams = TeamRows();
            ShowTeamsAgain();
        }

        internal void SetSurface(bool dark)
        {
            if (_darkSurface == dark) return;
            _darkSurface = dark;
            Changed(nameof(ElementText));
        }

        public void SetActiveSection(string key)
        {
            foreach (var s in Sections) s.IsActive = s.Key == key;
        }

        private void Later<T>(Func<T> work, Action<T> apply) where T : class
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            Task.Run(work).ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion && t.Result != null)
                    dispatcher.BeginInvoke(new Action(() => apply(t.Result)));
            }, TaskScheduler.Default);
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void Changed([CallerMemberName] string name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        public CharacterOverviewModel Model { get; }

        // An empty wire ID means the data does not identify a game.
        public string Game { get; }

        public string Name => Model.Name;
        public string NameGloss => Model.NameGloss ?? "";
        public string Initial => InitialOf(Model.Name);
        public string IconPath => Model.IconPath;
        public string RarityText => Model.RarityText;
        public string RarityTier => Tier(Game, Model.Rarity);
        // ZZZ uses S, A and B ranks where other games show stars.
        public bool IsRank => RarityText.Length == 1 && char.IsLetter(RarityText[0]);
        public bool ShowStars => RarityText.Length > 0 && !IsRank;
        public string Element => Model.Element;
        public string WeaponType => Model.WeaponType;
        public string Role => Model.Role;
        public string GameVersion => Model.GameVersion;

        public Brush ElementFill { get; }
        public Brush ElementInk { get; }
        public Brush ElementSoft { get; }
        public Brush ElementWash { get; }
        public Brush HeroWash { get; }
        public Brush ElementText => ElementPalette.Brush(ElementPalette.Readable(_hue, _darkSurface));

        public ImageSource HeroAmbience => _heroAmbience;
        public bool HasHeroAmbience => _heroAmbience != null;
        // Focal point coordinates range from 0 to 1.
        public System.Windows.Point AmbienceFocal => new System.Windows.Point(Model.AmbienceFocalX, Model.AmbienceFocalY);
        public Brush HeroTint { get; }

        public ImageSource HeroArt => _heroArt;
        public bool HasSplash => _heroArt != null && Model.SplashPath != null;
        public bool HasPortraitArt => _heroArt != null && Model.SplashPath == null;
        public bool HasNoArt => _heroArt == null;
        public double HeroArtZoom => Game == "genshin" ? 1.9 : Game == "starrail" ? 1.55 : 1.45;

        public IReadOnlyList<SectionLink> Sections { get; }

        public IReadOnlyList<GuideBlock> Summary { get; }
        public bool HasSummary => Summary.Count > 0;
        public bool HasAmbience => !string.IsNullOrEmpty(Model.AmbiencePath);
        public string AmbienceAlt => Model.AmbienceAlt;
        public IReadOnlyList<FactTile> Facts { get; }
        public bool HasGlance => HasSummary || HasVerdict || Facts.Count > 0;
        // Omit the heading and tab when there is no summary to read.
        public bool ShowGlanceHeading => HasSummary || HasVerdict;

        // ── the site's long build guide: each part stands in the section it explains, empty without one ──
        public GuideVerdictRow Verdict { get; private set; }
        public bool HasVerdict => Verdict != null;
        public GuideOthersRow OtherSets { get; private set; }
        public GuideOthersRow OtherWeapons { get; private set; }
        public GuideBudgetRow Budget { get; private set; }
        public bool HasBudget => Budget != null;
        /// <summary>The character's own button order.</summary>
        public string Buttons { get; private set; } = "";
        /// <summary>Which ranks we would consider, over the ladder.</summary>
        public string RanksLead { get; private set; } = "";
        // A catalog update can insert or reorder rows while the player is reading.
        internal IEnumerable<(string Key, ExpandableRow Row)> OpenableRows()
        {
            if (Verdict != null) yield return ("verdict", Verdict);
            foreach (var tip in Tips.Where(t => t.CanExpand)) yield return (tip.LabelKey, tip);
            yield return ("sets", OtherSets);
            yield return ("weapons", OtherWeapons);
            foreach (var set in SetGroups.SelectMany(g => g.Options)) yield return ("set:" + set.Name, set);
            foreach (var weapon in Weapons) yield return ("weapon:" + weapon.Name, weapon);
            if (Budget != null) yield return ("budget", Budget);
            foreach (var skill in Skills) yield return ($"skill:{skill.Kind}:{skill.Title}", skill);
            foreach (var rank in Progression) yield return ("rank:" + rank.Numeral, rank);
            foreach (var (team, data) in Teams.Zip(Model.Teams))
                yield return ("team:" + string.Join(",", data.Members.Select(m => m.Id)), team);
            foreach (var section in Guide) yield return ("guide:" + section.Heading, section);
        }

        public IReadOnlyList<SkillRow> Skills { get; }
        public bool HasSkills => Skills.Count > 0;
        public bool HasAiSummaries { get; }
        public IReadOnlyList<string> Playstyle => Model.Playstyle;
        public IReadOnlyList<ProgressionRow> Progression { get; private set; }
        public bool HasProgression => Progression.Count > 0;
        public string ProgressionKey { get; }

        public bool HasBuild => Model.HasBuild;
        public bool IsOfficialBuild => Model.HasOfficialBuild;
        public bool IsAiBuild => Model.HasBuild && Model.BuildIsAi;
        public string BuildNote => IsAiBuild ? Model.BuildNote : "";
        public IReadOnlyList<SetGroupRow> SetGroups { get; }
        public IReadOnlyList<MainStatRow> MainStats { get; }
        public IReadOnlyList<RankedStat> SubStats { get; }
        public IReadOnlyList<WeaponRow> Weapons { get; }
        // Stat goals can exist without a build.
        public IReadOnlyList<StatGoalRow> StatGoals { get; private set; }
        public bool HasStatGoals => StatGoals.Count > 0;
        public bool HasBuildSection => HasBuild || Tips.Count > 0 || HasStatGoals;

        public IReadOnlyList<TeamCardRow> Teams { get; private set; }
        public bool HasTeamCards => Teams.Count > 0;

        /// <summary>The teams that have their card already. The cards are most of the page's work, so they come one after another.</summary>
        public ObservableCollection<TeamCardRow> ShownTeams { get; } = [];
        internal bool AllTeamsShown => ShownTeams.Count == Teams.Count;

        internal void ShowTeams(int count)
        {
            while (ShownTeams.Count < Math.Min(count, Teams.Count)) ShownTeams.Add(Teams[ShownTeams.Count]);
        }

        // The rows were made anew, in another language or with other words.
        private void ShowTeamsAgain()
        {
            int shown = ShownTeams.Count;
            ShownTeams.Clear();
            ShowTeams(shown);
        }
        public IReadOnlyList<string> Teammates => Model.Teammates;
        public IReadOnlyList<TeammateChip> TeammateCards { get; }
        /// <summary>The game's own teammates, shown only when there are no team comps.</summary>
        public bool ShowTeammates => Teams.Count == 0 && TeammateCards.Count > 0;
        public bool HasTeams => Teams.Count > 0 || TeammateCards.Count > 0 || TeamHosts.Count > 0;

        public IReadOnlyList<TeamHostRow> TeamHosts { get; }
        public bool HasTeamHosts => TeamHosts.Count > 0;
        public IReadOnlyList<TeamHostRow> ShownTeamHosts =>
            _allTeamHostsShown || TeamHosts.Count <= TeamHostCap ? TeamHosts : TeamHosts.Take(TeamHostCap).ToList();
        public int HiddenTeamHosts => TeamHosts.Count - ShownTeamHosts.Count;
        public bool HasHiddenTeamHosts => HiddenTeamHosts > 0;

        public void ShowAllTeamHosts()
        {
            if (_allTeamHostsShown) return;
            _allTeamHostsShown = true;
            Changed(nameof(ShownTeamHosts));
            Changed(nameof(HiddenTeamHosts));
            Changed(nameof(HasHiddenTeamHosts));
        }

        public bool CanOpenCharacters
        {
            get => _canOpenCharacters;
            internal set { if (_canOpenCharacters != value) { _canOpenCharacters = value; Changed(); } }
        }

        public IReadOnlyList<TipRow> Tips { get; private set; }
        public IReadOnlyList<MaterialRow> MaterialsAscension { get; }
        public IReadOnlyList<MaterialRow> MaterialsSkills { get; }
        public IReadOnlyList<LinkRow> Links { get; }
        public IReadOnlyList<GuideRow> Guide { get; }
        public bool HasTips => Model.HasTips;
        public bool HasGuide => Guide.Count > 0;
        public bool HasMaterials => MaterialsAscension.Count > 0 || MaterialsSkills.Count > 0;
        public string PageUrl => Model.PageUrlFor(_siteLanguage);
        public string TeamUrl => CharacterPageLink.TryParsePageUrl(PageUrl, out string game, out string slug)
            ? CharacterPageLink.PageUrl(game, slug, _siteLanguage) + "#team" : "";
        public bool HasPageUrl => PageUrl.Length > 0;
        public bool HasLinks => HasPageUrl || Links.Count > 0;
        public string WeaponsKey => Game.Length > 0 ? "Char_Weapons_" + Game : "Char_Weapons";

        private IReadOnlyList<SectionLink> BuildSections()
        {
            var list = new List<SectionLink>();
            void Add(bool shown, string key, string labelKey) { if (shown) list.Add(new SectionLink(key, labelKey)); }
            Add(HasGlance && ShowGlanceHeading, "Glance", "Char_Nav_Glance");
            Add(HasBuildSection, "Build", "Char_Section_Build");
            Add(HasSkills, "Skills", "Char_Section_Skills");
            Add(HasProgression, "Ranks", ProgressionKey);
            Add(HasTeams, "Teams", "Char_Nav_Teams");
            Add(HasMaterials, "Materials", "Char_Nav_Materials");
            Add(HasGuide, "Guide", "Char_Tips_Guide");
            Add(HasLinks, "Links", "Char_Tips_Links");
            return list;
        }

        private static IReadOnlyList<FactTile> BuildFacts(CharacterOverviewModel model, IReadOnlyList<SkillRow> skills)
        {
            var facts = new List<FactTile>();
            if (!string.IsNullOrWhiteSpace(model.Role))
                facts.Add(new FactTile("Char_Fact_Role", Flatten(model.Role), null));
            var signature = skills.FirstOrDefault(s => s.Kind == "ultimate")
                            ?? skills.FirstOrDefault(s => s.Kind == "chain" && s.Title.StartsWith("Ultimate", StringComparison.OrdinalIgnoreCase))
                            ?? skills.FirstOrDefault(s => s.Kind == "liberation")
                            ?? skills.FirstOrDefault(s => s.Kind == "skill");
            if (signature != null)
                facts.Add(new FactTile("Char_Fact_Signature", SkillMarkers.WithMarker(signature.Title, signature.Marker), signature));
            if (model.Leveling.Count > 0)
            {
                var first = skills.FirstOrDefault(s => s.Title == model.Leveling[0]);
                facts.Add(new FactTile("Char_Fact_LevelFirst", SkillMarkers.WithMarker(model.Leveling[0], first?.Marker), first)
                {
                    IsAi = model.LevelingIsAi,
                });
            }
            return facts;
        }

        // Gold represents five stars or S, violet four stars or A.
        internal static string Tier(string game, int rarity)
        {
            int top = string.Equals(game, "zzz", StringComparison.OrdinalIgnoreCase) ? 4 : 5;
            return rarity >= top ? "top" : rarity == top - 1 ? "high" : "";
        }

        internal static string InitialOf(string name)
        {
            foreach (char c in name ?? "")
                if (char.IsLetterOrDigit(c)) return char.ToUpperInvariant(c).ToString();
            return "?";
        }

        internal static string Flatten(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            var sb = new StringBuilder();
            for (int i = 0; i < lines.Count; i++)
            {
                string line = lines[i];
                sb.Append(line);
                if (i == lines.Count - 1) break;
                char last = line[line.Length - 1];
                bool heading = line.Length <= 40 && ".!?:;…)\"".IndexOf(last) < 0;
                sb.Append(heading ? ": " : " ");
            }
            return sb.ToString();
        }

        // Keep the game's abbreviated percentage labels.
        internal static string ShortStatName(string english)
        {
            string s = english?.Trim() ?? "";
            if (string.Equals(s, "ATK Percentage", StringComparison.OrdinalIgnoreCase)) return "ATK%";
            if (string.Equals(s, "DEF Percentage", StringComparison.OrdinalIgnoreCase)) return "DEF%";
            if (string.Equals(s, "HP Percentage", StringComparison.OrdinalIgnoreCase)) return "HP%";
            return english;
        }

        private static bool IsShortStat(string name) => name is "ATK%" or "DEF%" or "HP%";

        private static IReadOnlyList<string> GlossInputs(IReadOnlyList<string> english, IReadOnlyList<string> translated) =>
            english.Select((e, i) => IsShortStat(e) ? e : i < translated.Count ? translated[i] : e).ToList();

        internal static string GlossOf(IReadOnlyList<string> english, IReadOnlyList<string> translated, string separator)
        {
            bool differs = false;
            var parts = new List<string>();
            for (int i = 0; i < english.Count; i++)
            {
                string t = i < translated.Count && !string.IsNullOrWhiteSpace(translated[i]) ? translated[i] : english[i];
                differs |= TranslatesAWord(english[i], t);
                parts.Add(t);
            }
            return differs ? string.Join(separator, parts) : "";
        }

        // As on the site, reordering the same words does not warrant a translation line.
        internal static bool TranslatesAWord(string english, string translated)
        {
            if (string.IsNullOrWhiteSpace(translated)) return false;
            var words = new HashSet<string>(Words(english), StringComparer.OrdinalIgnoreCase);
            return Words(translated).Any(w => !words.Contains(w));
        }

        private static IEnumerable<string> Words(string s) =>
            System.Text.RegularExpressions.Regex.Matches(s ?? "", @"[\p{L}\p{N}]+").Cast<System.Text.RegularExpressions.Match>().Select(m => m.Value);

        internal static (string Title, string Subtitle) Names(string english, string translated)
        {
            string title = string.IsNullOrWhiteSpace(english) ? translated ?? "" : english;
            string sub = string.IsNullOrWhiteSpace(translated) || string.Equals(translated, title, StringComparison.OrdinalIgnoreCase)
                ? "" : translated;
            return (title, sub);
        }

        private static string InferGame(CharacterOverviewModel m)
        {
            var kinds = new HashSet<string>(m.Skills.Select(s => s.Kind ?? ""), StringComparer.OrdinalIgnoreCase);
            var slots = new HashSet<string>(m.MainStats.Select(s => s.Slot ?? ""), StringComparer.OrdinalIgnoreCase);
            if (kinds.Contains("constellation") || slots.Contains("sands") || slots.Contains("goblet")) return "genshin";
            if (kinds.Contains("eidolon") || kinds.Contains("technique") || slots.Contains("rope")) return "starrail";
            if (kinds.Contains("mindscape") || kinds.Contains("dodge") || slots.Contains("disc4")) return "zzz";
            if (kinds.Contains("sequence") || kinds.Contains("forte") || kinds.Contains("liberation")) return "wuwa";
            return "";
        }
    }

    public sealed class SectionLink : INotifyPropertyChanged
    {
        private bool _isActive;

        public SectionLink(string key, string labelKey)
        {
            Key = key;
            LabelKey = labelKey;
        }

        public string Key { get; }
        public string LabelKey { get; }

        public bool IsActive
        {
            get => _isActive;
            set
            {
                if (_isActive == value) return;
                _isActive = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActive)));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }

    public sealed class GuideBlock
    {
        public GuideBlock(string text, bool bullet)
        {
            Text = text ?? "";
            IsBullet = bullet;
        }

        public string Text { get; }
        public bool IsBullet { get; }

        // Blank lines separate paragraphs. A leading "- " marks a bullet.
        public static IReadOnlyList<GuideBlock> Parse(string body)
        {
            var blocks = new List<GuideBlock>();
            var paragraph = new StringBuilder();
            void Flush()
            {
                if (paragraph.Length > 0) blocks.Add(new GuideBlock(paragraph.ToString().Trim(), bullet: false));
                paragraph.Clear();
            }
            foreach (string raw in (body ?? "").Replace("\r\n", "\n").Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0) { Flush(); continue; }
                if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("• ", StringComparison.Ordinal))
                {
                    Flush();
                    blocks.Add(new GuideBlock(line.Substring(2).Trim(), bullet: true));
                    continue;
                }
                if (paragraph.Length > 0) paragraph.Append(' ');
                paragraph.Append(line);
            }
            Flush();
            return blocks;
        }
    }

    public sealed class FactTile
    {
        internal FactTile(string labelKey, string text, SkillRow skill)
        {
            LabelKey = labelKey;
            Text = text ?? "";
            IconPath = skill?.IconPath;
            Glyph = skill?.Glyph;
            HasSkill = skill != null;
        }

        public string LabelKey { get; }
        public string Text { get; }
        public string IconPath { get; }
        public Geometry Glyph { get; }
        public bool HasSkill { get; }
        public bool IsAi { get; internal set; }
    }

    public abstract class ExpandableRow : INotifyPropertyChanged
    {
        private bool _isExpanded;

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded == value) return;
                _isExpanded = value;
                Changed();
                OnExpandedChanged();
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        protected virtual void OnExpandedChanged() { }

        protected void Changed([CallerMemberName] string name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public sealed class SkillRow : ExpandableRow
    {
        private bool _previewIsDescription;

        public string Kind { get; private set; } = "";
        public string KindKey { get; private set; } = "";
        public bool ShowKind { get; private set; }
        public string Name { get; private set; } = "";
        public string Title { get; private set; } = "";
        public string Subtitle { get; private set; } = "";
        public string Marker { get; private set; } = "";
        public string IconPath { get; private set; }
        public Geometry Glyph { get; private set; }
        public string Preview { get; private set; } = "";
        public bool PreviewIsAi { get; private set; }
        public bool IsTeaser => _previewIsDescription;
        public string Description { get; private set; } = "";
        public bool CanExpand { get; private set; }
        public bool ShowPreview => Preview.Length > 0 && !(IsExpanded && _previewIsDescription);
        public bool ShowDescription => IsExpanded && Description.Length > 0;
        public bool IsUntranslated { get; private set; }
        // Mark English text only when no Polish preview replaces it.
        public bool ShowUntranslated => IsUntranslated && (IsExpanded || _previewIsDescription);

        internal static SkillRow From(OverviewSkill s, bool showKind)
        {
            string Flatten(string text) => CharacterOverviewViewModel.Flatten(text);
            string flat = Flatten(s.Description);
            bool ai = s.AiSummary.Length > 0;
            // Preserve game line breaks in full descriptions and flatten them in previews.
            string preview = ai ? Flatten(s.AiSummary) : s.Short.Length > 0 ? Flatten(s.Short) : flat;
            bool previewIsDescription = !ai && s.Short.Length == 0;
            var (title, subtitle) = CharacterOverviewViewModel.Names(s.EnglishName, s.Name);
            return new SkillRow
            {
                Kind = s.Kind ?? "",
                KindKey = s.KindKey,
                ShowKind = showKind,
                Name = s.Name,
                Title = title,
                Subtitle = subtitle,
                Marker = s.Marker ?? "",
                IconPath = s.IconPath,
                Glyph = SkillGlyphs.For(s.Kind),
                Preview = preview,
                PreviewIsAi = ai,
                Description = s.Description,
                IsUntranslated = s.DescriptionInEnglish,
                _previewIsDescription = previewIsDescription,
                // Always openable: whether a one-line teaser gets cut off depends on the width.
                CanExpand = s.Description.Length > 0,
            };
        }

        protected override void OnExpandedChanged()
        {
            Changed(nameof(ShowPreview));
            Changed(nameof(ShowDescription));
            Changed(nameof(ShowUntranslated));
        }
    }

    public sealed class ProgressionRow : ExpandableRow
    {
        public ProgressionRow(string numeral, string name, string description)
        {
            Numeral = numeral;
            Name = name ?? "";
            Title = Name;
            Subtitle = "";
            Description = description ?? "";
            Preview = CharacterOverviewViewModel.Flatten(Description);
        }

        internal ProgressionRow(string numeral, OverviewSkill skill, bool isFirst, bool isLast,
                                OverviewGuideRank guide = null, Func<AiLocalized, string> text = null)
            : this(numeral, skill.Name, skill.Description)
        {
            if (guide != null)
            {
                Verdict = guide.Verdict;
                Reason = text(guide.Text);
            }
            (Title, Subtitle) = CharacterOverviewViewModel.Names(skill.EnglishName, skill.Name);
            IconPath = skill.IconPath;
            IsUntranslated = skill.DescriptionInEnglish;
            IsFirst = isFirst;
            IsLast = isLast;
        }

        public string Numeral { get; }
        public string Name { get; }
        public bool IsUntranslated { get; }
        public bool ShowUntranslated => IsUntranslated;
        public string Title { get; }
        public string Subtitle { get; }
        public string IconPath { get; }
        public bool IsFirst { get; }
        public bool IsLast { get; }
        public string Preview { get; }
        public string Description { get; }
        /// <summary>The guide's "pick", "nice" or "skip"; "" without one.</summary>
        public string Verdict { get; } = "";
        public string VerdictKey => HasVerdict ? "Char_Guide_Rank_" + Verdict : "";
        public bool HasVerdict => Verdict.Length > 0;
        /// <summary>What the rank does for the player, in place of the start of the game's own text.</summary>
        public string Reason { get; } = "";
        public bool CanExpand => Description.Length > 0;
        public bool ShowPreview => !IsExpanded && Preview.Length > 0 && Reason.Length == 0;

        protected override void OnExpandedChanged() => Changed(nameof(ShowPreview));
    }

    public sealed class SetGroupRow
    {
        public string PiecesText { get; private set; } = "";
        public IReadOnlyList<SetOptionRow> Options { get; private set; } = Array.Empty<SetOptionRow>();

        internal static SetGroupRow From(OverviewSetGroup g) => new SetGroupRow
        {
            PiecesText = g.Combine ? string.Join("+", g.Options.Select(_ => g.Pieces)) : g.Pieces.ToString(),
            Options = g.Options.Select((o, i) => new SetOptionRow(o, i, g.Combine, g.Pieces)).ToList(),
        };
    }

    public sealed class SetOptionRow : ExpandableRow
    {
        internal SetOptionRow(OverviewSet set, int index, bool combine, int pieces = 0)
        {
            // Repeat counts for a 2+2 combination,
            // but show one count for alternative four-piece sets.
            PiecesLabel = pieces > 0 && (index == 0 || combine) ? $"{pieces} ×" : "";
            Name = string.IsNullOrWhiteSpace(set.EnglishName) ? set.Name : set.EnglishName;
            Gloss = CharacterOverviewViewModel.GlossOf(new[] { Name }, new[] { set.Name }, "");
            IconPath = set.IconPath;
            Initial = CharacterOverviewViewModel.InitialOf(Name);
            ShowOr = index > 0 && !combine;
            ShowPlus = index > 0 && combine;
            Bonuses = set.BonusItems.Count > 0
                ? set.BonusItems.Select(b => BonusLine.From(b.Pieces, b.Text)).ToList()
                : set.Bonuses.Select(BonusLine.Parse).ToList();
            BonusesText = string.Join(Environment.NewLine, (Gloss.Length > 0 ? new[] { Gloss } : Array.Empty<string>()).Concat(set.Bonuses));
        }

        public string Name { get; }
        public string Gloss { get; }
        public bool HasGloss => Gloss.Length > 0;
        public string PiecesLabel { get; }
        public bool HasPieces => PiecesLabel.Length > 0;
        public string IconPath { get; }
        public string Initial { get; }
        public bool ShowOr { get; }
        public bool ShowPlus { get; }
        public IReadOnlyList<BonusLine> Bonuses { get; }
        public string BonusesText { get; }
    }

    public sealed class BonusLine
    {
        public string Pieces { get; private set; } = "";
        public string Text { get; private set; } = "";

        internal static BonusLine From(int pieces, string text) =>
            new BonusLine { Pieces = pieces > 0 ? pieces.ToString() : "", Text = text ?? "" };

        // CharacterOverviewBuilder prefixes set bonuses with the piece count and a colon.
        internal static BonusLine Parse(string line)
        {
            line = line ?? "";
            int colon = line.IndexOf(": ", StringComparison.Ordinal);
            bool numbered = colon > 0 && colon <= 2 && line.Take(colon).All(char.IsDigit);
            return numbered
                ? new BonusLine { Pieces = line.Substring(0, colon), Text = line.Substring(colon + 2) }
                : new BonusLine { Text = line };
        }
    }

    public sealed class TipRow : ExpandableRow
    {
        internal TipRow(OverviewHighlight h, string game, OverviewBuildGuide guide = null, Func<AiLocalized, string> pick = null, string text = null)
        {
            LabelKey = h.LabelKey == "Char_Tip_Weapon" && game.Length > 0 ? "Char_Tip_Weapon_" + game : h.LabelKey;
            Text = text ?? h.Text;
            if (guide != null)
            {
                IEnumerable<GuideLineRow> lines = h.LabelKey switch
                {
                    "Char_Tip_Set" => [new GuideLineRow(pick(guide.SetWhy))],
                    "Char_Tip_Weapon" => [new GuideLineRow(pick(guide.WeaponWhy))],
                    "Char_Tip_Leveling" => [new GuideLineRow(pick(guide.Leveling))],
                    "Char_Tip_MainStats" => guide.StatFacts.Select(f => new GuideLineRow(pick(f.Text), pick(f.Label))).Prepend(new GuideLineRow(pick(guide.StatsLead))),
                    _ => [],
                };
                Reasons = lines.Where(r => r.Text.Length > 0).ToList();
                // Why this set and this weapon is what the player came for; the rest waits for a click.
                IsExpanded = CanExpand && h.LabelKey is "Char_Tip_Set" or "Char_Tip_Weapon";
            }
            Gloss = h.Gloss ?? "";
            IsAi = h.IsAi;
            IconPath = h.IconPath;
            HasIconSlot = h.IconUrl != null;
            Initial = CharacterOverviewViewModel.InitialOf(h.Text);
        }

        public string LabelKey { get; }
        public string Text { get; }
        /// <summary>The guide's reasons for this line; empty without one.</summary>
        public IReadOnlyList<GuideLineRow> Reasons { get; } = Array.Empty<GuideLineRow>();
        public bool CanExpand => Reasons.Count > 0;
        public string Gloss { get; }
        public bool HasGloss => Gloss.Length > 0;
        public bool IsAi { get; }
        public bool ShowAiTag { get; internal set; }
        public string IconPath { get; }
        public bool HasIconSlot { get; }
        public string Initial { get; }
    }

    public sealed class MaterialRow
    {
        internal MaterialRow(OverviewMaterial m)
        {
            Name = string.IsNullOrWhiteSpace(m.EnglishName) ? m.Name : m.EnglishName;
            Gloss = CharacterOverviewViewModel.GlossOf(new[] { Name }, new[] { m.Name }, "");
            CountText = "×" + m.Count.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
            IconPath = m.IconPath;
            Initial = CharacterOverviewViewModel.InitialOf(Name);
        }

        public string Name { get; }
        public string Gloss { get; }
        public bool HasGloss => Gloss.Length > 0;
        public string CountText { get; }
        public string IconPath { get; }
        public string Initial { get; }
    }

    public sealed class LinkRow
    {
        internal LinkRow(string label, string url, string iconKey = LinkHosts.Generic, string monogram = "")
        {
            Label = label ?? "";
            Url = url ?? "";
            IconKey = iconKey ?? LinkHosts.Generic;
            Monogram = monogram ?? "";
        }

        public string Label { get; }
        public string Url { get; }
        public string IconKey { get; }
        public string Monogram { get; }
        public bool HasMonogram => Monogram.Length > 0;
        public bool IsVideo => IconKey == LinkHosts.YouTube;
        public bool IsGeneric => !HasMonogram && !IsVideo;
    }

    public sealed class GuideRow : ExpandableRow
    {
        internal GuideRow(string heading, string body, bool expanded)
        {
            Heading = heading ?? "";
            Body = body ?? "";
            Blocks = GuideBlock.Parse(Body);
            IsExpanded = expanded;
        }

        public string Heading { get; }
        public string Body { get; }
        public IReadOnlyList<GuideBlock> Blocks { get; }
    }

    public sealed class TeamCardRow : ExpandableRow
    {
        internal TeamCardRow(OverviewTeam team, RotationWords words = null, GuideWayRow way = null)
        {
            Name = team.Name;
            Way = way;
            Why = way?.When ?? team.Why;
            Source = team.Source ?? "";
            IsOfficial = Source == "official";
            SlotKey = string.IsNullOrEmpty(team.Slot) ? "" : "Char_TeamSlot_" + team.Slot;
            IsAi = CharacterTeamIndex.IsUpdaterPick(Source); // "ai", "ai+sources", "ai+curated": no source label
            Members = team.Members.Select(m => new TeamMemberRow(m)).ToList();
            Rotations = (team.Rotations ?? Array.Empty<OverviewRotation>()).Where(r => r?.Steps?.Count > 0).Select(r => new RotationRow(r, words)).ToList();
        }

        public string Name { get; }
        /// <summary>Why the team works, or, where the guide has a way to play it, when to pick it.</summary>
        public string Why { get; }
        /// <summary>The guide's way to play this team; null for none.</summary>
        public GuideWayRow Way { get; }
        public bool HasWay => Way != null;
        public bool HasSwaps => Way?.Swaps.Count > 0;
        public bool CanExpand => HasWay;
        /// <summary>The provider's label as written in the data, for sources the app does not know.</summary>
        public string Source { get; }
        public bool IsOfficial { get; }
        public bool IsAi { get; }
        public bool IsOtherSource => !IsOfficial && !IsAi;
        public string SlotKey { get; }
        public IReadOnlyList<TeamMemberRow> Members { get; }
        public IReadOnlyList<RotationRow> Rotations { get; }
        public bool HasRotations => Rotations.Count > 0;
    }

    public sealed class RotationRow
    {
        internal RotationRow(OverviewRotation rotation, RotationWords words = null)
        {
            IsSuggested = rotation.IsSuggested;
            SourceUrl = RotationSource.Normalize(rotation.SourceUrl);
            SourceName = RotationSource.SiteName(SourceUrl);
            SourceHost = RotationSource.Host(SourceUrl);
            var w = words ?? RotationWords.English;
            var en = RotationWords.English;
            Heading = IsSuggested ? w.Suggested : w.Guide;
            SourceLink = HasSource ? RotationWords.Fill(w.Per, en.Per, SourceName) : "";
            HeadingTip = IsSuggested
                ? HasSource ? RotationWords.Fill(w.TipSuggestedFrom, en.TipSuggestedFrom, SourceName) : w.TipSuggested
                : HasSource ? RotationWords.Fill(w.TipGuideFrom, en.TipGuideFrom, SourceName) : w.TipGuide;
            Variant = rotation.Variant ?? "";
            VariantTakesZe = RotationNotation.TakesPolishZe(Variant);
            Steps = rotation.Steps.Select((s, i) => new RotationStepRow(s, showSeparator: i > 0, words)).ToList();
            // Combo footnotes use the same asterisks as their chips.
            Footnotes = (rotation.Combos ?? Array.Empty<OverviewRotationCombo>()).Select(c => c.Marker + " " + c.Text).ToList();
            Text = string.Join(" > ", Steps.Select(s => s.Text));
        }

        public bool IsSuggested { get; }
        // Label rotations inferred from kits as suggestions
        // so players can distinguish guide instructions.
        public string Heading { get; }
        public string HeadingTip { get; }
        public string SourceUrl { get; }
        public bool HasSource => SourceUrl.Length > 0;
        // Use the bare host for unrecognized guides.
        public string SourceName { get; }
        public string SourceHost { get; }
        public string SourceLink { get; }
        public string SourceSeparator => HasSource ? " \u00B7 " : "";
        public string SourceGlyph => HasSource ? " \u2197" : "";
        public string Variant { get; }
        public bool HasVariant => Variant.Length > 0;
        // Polish uses “ze” before names such as Skirk.
        public bool VariantTakesZe { get; }
        public IReadOnlyList<RotationStepRow> Steps { get; }
        public IReadOnlyList<string> Footnotes { get; }
        public bool HasFootnotes => Footnotes.Count > 0;
        public string Text { get; }
    }

    public sealed class RotationStepRow
    {
        internal RotationStepRow(OverviewRotationStep step, bool showSeparator, RotationWords words = null)
        {
            Name = step.MemberName ?? "";
            IconPath = step.IconPath;
            Initial = CharacterOverviewViewModel.InitialOf(Name);
            IsSelf = step.IsSelf;
            ShowName = step.IconUrl == null && step.IconPath == null;
            ShowSeparator = showSeparator;
            Chips = (step.Actions ?? Array.Empty<OverviewRotationAction>()).Select(a => new RotationChipRow(a, words)).ToList();
            Note = step.Note ?? "";
            Text = Name + ": " + string.Join(", ", Chips.Select(c => c.Text)) + (Note.Length > 0 ? " (" + Note + ")" : "");
        }

        public string Name { get; }
        public string IconPath { get; }
        public string Initial { get; }
        public bool IsSelf { get; }
        public bool ShowName { get; }
        public bool ShowSeparator { get; }
        public IReadOnlyList<RotationChipRow> Chips { get; }
        public string Note { get; }
        public bool HasNote => Note.Length > 0;
        public string Text { get; }
    }

    public sealed class RotationChipRow
    {
        internal RotationChipRow(OverviewRotationAction a, RotationWords words = null)
        {
            string alt = a.Alt ?? "";
            bool hasIcon = a.IconUrl != null || a.IconPath != null;
            bool altHasIcon = a.AltIconUrl != null || a.AltIconPath != null;
            IsChoice = alt.Length > 0;
            IsHeld = a.Hold;
            IsOptional = a.Optional;
            IsIcon = RotationNotation.HasIconSlot(a.Action, hasIcon, alt, altHasIcon);
            Label = RotationNotation.Label(a.Action, a.Count, IsIcon, alt);
            Letter = RotationNotation.Label(a.Action, 1, hasIcon: true);
            AltLetter = IsChoice ? RotationNotation.Label(alt, 1, hasIcon: true) : "";
            Count = RotationNotation.Count(a.Action, a.Count, IsIcon, alt);
            Marker = IsIcon ? "" : a.Marker ?? "";
            IconPath = IsIcon ? a.IconPath : null;
            AltIconPath = IsIcon && IsChoice ? a.AltIconPath : null;
            Text = RotationNotation.Text(a.Action, a.Count, IsIcon, Marker, IsHeld, alt, IsOptional);
            // Keep the skill name in English and localize the flags.
            Description = !string.IsNullOrEmpty(a.Name)
                ? RotationNotation.Describe(a.Name, a.AltName, a.Count, a.Marker, RotationNotation.Flags(IsChoice, IsHeld, IsOptional, words))
                : string.IsNullOrEmpty(a.Description) ? Text : a.Description;
        }

        public string Label { get; }
        public string Letter { get; }
        public string AltLetter { get; }
        public string Count { get; }
        public bool HasBadge => IsIcon && Count.Length > 0;
        public string InlineCount => !IsIcon && Count.Length > 0 ? " " + Count : "";
        public string Marker { get; }
        public bool IsIcon { get; }
        public bool IsText => !IsIcon;
        public bool IsDisc => IsIcon && !IsChoice;
        public bool IsPair => IsIcon && IsChoice;
        public string IconPath { get; }
        public string AltIconPath { get; }
        public bool IsChoice { get; }
        public bool IsHeld { get; }
        public bool HasHoldTag => IsIcon && IsHeld;
        public string HoldTag => RotationNotation.HoldTag;
        public string InlineHold => !IsIcon && IsHeld ? " " + RotationNotation.HoldWord : "";
        public bool IsOptional { get; }
        public string Text { get; }
        public string Description { get; }
    }

    public sealed class TeamMemberRow
    {
        internal TeamMemberRow(OverviewTeamMember m)
        {
            Name = m.Name;
            Role = m.Role;
            IconPath = m.IconPath;
            Initial = CharacterOverviewViewModel.InitialOf(m.Name);
            RankLabel = m.RankLabel ?? "";
        }

        public string Name { get; }
        public string Role { get; }
        public string IconPath { get; }
        public string Initial { get; }
        public string RankLabel { get; }
        public bool HasRank => RankLabel.Length > 0;
    }

    public sealed class TeamHostRow
    {
        internal TeamHostRow(OverviewTeamHost host)
        {
            HostId = host.HostId;
            HostName = host.HostName;
            IconPath = host.IconPath;
            Initial = CharacterOverviewViewModel.InitialOf(host.HostName);
            TeamName = host.TeamName;
            Role = host.Role;
            RankLabel = host.RankLabel ?? "";
        }

        public string HostId { get; }
        public string HostName { get; }
        public string IconPath { get; }
        public string Initial { get; }
        public string TeamName { get; }
        public string Role { get; }
        public string RankLabel { get; }
        public bool HasRank => RankLabel.Length > 0;
        public bool HasRoleLine => HasRank || !string.IsNullOrEmpty(Role);
        public string AutomationName => HasRank ? $"{HostName}, {RankLabel}" : HostName;
    }

    public sealed class StatGoalRow
    {
        private StatGoalRow(OverviewStatGoal goal, string value, string language, bool isFirst)
        {
            Stat = goal.Stat ?? "";
            Value = value;
            Note = goal.Note?.PickFor(language) ?? "";
            IsFirst = isFirst;
        }

        public string Stat { get; }
        public string Value { get; }
        public string Note { get; }
        public bool HasNote => Note.Length > 0;
        public bool IsFirst { get; }
        public string AutomationName => HasNote ? $"{Stat}: {Value}. {Note}" : $"{Stat}: {Value}";

        internal static IReadOnlyList<StatGoalRow> For(IReadOnlyList<OverviewStatGoal> goals, string language)
        {
            var rows = new List<StatGoalRow>();
            foreach (var g in goals ?? Array.Empty<OverviewStatGoal>())
            {
                string value = g?.ValueFor(language) ?? "";
                if (value.Length == 0 || string.IsNullOrWhiteSpace(g.Stat)) continue;
                rows.Add(new StatGoalRow(g, value, language, rows.Count == 0));
            }
            return rows;
        }
    }

    public sealed class TeammateChip
    {
        internal TeammateChip(string name, string iconPath)
        {
            Name = name ?? "";
            IconPath = iconPath;
            Initial = CharacterOverviewViewModel.InitialOf(Name);
        }

        public string Name { get; }
        public string IconPath { get; }
        public string Initial { get; }
    }

    public sealed class MainStatRow
    {
        public string SlotKey { get; set; } = "";
        public Geometry Icon { get; set; }
        public string Primary { get; set; } = "";
        public string Alternatives { get; set; } = "";
        public string Gloss { get; set; } = "";
        public bool HasGloss => Gloss.Length > 0;
    }

    public sealed class RankedStat
    {
        public int Rank { get; set; }
        public string Name { get; set; } = "";
        public string Gloss { get; set; } = "";
        public bool HasGloss => Gloss.Length > 0;
        public bool IsFirst => Rank == 1;
        public bool ShowSeparator => Rank > 1;
        // Include the implicit priority rank in the screen reader label.
        public string AutomationName => HasGloss ? $"{Rank}. {Name} ({Gloss})" : $"{Rank}. {Name}";
    }

    public sealed class WeaponRow : ExpandableRow
    {
        internal WeaponRow(OverviewWeapon w, string game)
        {
            RarityText = w.RarityText;
            RarityTier = CharacterOverviewViewModel.Tier(game, w.Rarity);
            IsRank = RarityText.Length == 1 && char.IsLetter(RarityText[0]);
            IconPath = w.IconPath;
            Name = string.IsNullOrWhiteSpace(w.EnglishName) ? w.Name : w.EnglishName;
            Gloss = CharacterOverviewViewModel.GlossOf(new[] { Name }, new[] { w.Name }, "");
            Initial = CharacterOverviewViewModel.InitialOf(Name);
            PassiveName = string.IsNullOrWhiteSpace(w.EnglishPassiveName) ? w.PassiveName : w.EnglishPassiveName;
            PassiveGloss = CharacterOverviewViewModel.GlossOf(new[] { PassiveName }, new[] { w.PassiveName }, "");
            Passive = w.Passive;
        }

        public string Name { get; }
        public string Gloss { get; }
        public string GlossSuffix => Gloss.Length > 0 ? " (" + Gloss + ")" : "";
        public string PassiveGloss { get; }
        public bool HasPassiveGloss => PassiveGloss.Length > 0;
        public string RarityText { get; }
        public string RarityTier { get; }
        public bool IsRank { get; }
        public bool ShowStars => RarityText.Length > 0 && !IsRank;
        public string IconPath { get; }
        public string Initial { get; }
        public string PassiveName { get; }
        public string Passive { get; }
        public bool CanExpand => Passive.Length > 0;
        public bool ShowPassive => IsExpanded && Passive.Length > 0;

        protected override void OnExpandedChanged() => Changed(nameof(ShowPassive));
    }
}
