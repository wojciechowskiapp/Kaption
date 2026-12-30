using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using GI_Subtitles.Services.Detection;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Games
{
    // Build the desktop game registry from embedded manifests.
    public sealed class GameRegistry
    {
        private static readonly Lazy<GameRegistry> Embedded =
            new Lazy<GameRegistry>(() => FromManifests(GameManifestLoader.LoadEmbedded()), LazyThreadSafetyMode.ExecutionAndPublication);
        private static GameRegistry _override;

        public static GameRegistry Current => Volatile.Read(ref _override) ?? Embedded.Value;

        // Dispose the test override to restore the previous registry.
        public static IDisposable Use(GameRegistry registry)
        {
            GameRegistry previous = Interlocked.Exchange(ref _override, registry);
            return new Restore(previous);
        }

        private sealed class Restore : IDisposable
        {
            private readonly GameRegistry _previous;
            private int _done;
            public Restore(GameRegistry previous) => _previous = previous;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _done, 1) == 0) Volatile.Write(ref _override, _previous);
            }
        }

        private readonly Dictionary<string, int> _bySpelling = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _byWireId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _byLooseName = new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>Every valid manifest, whatever its status, in UI order.</summary>
        public IReadOnlyList<GameManifest> Manifests { get; }

        /// <summary>Beta and live games in UI order: what the app offers.</summary>
        public IReadOnlyList<GameManifest> Listed { get; }

        public IReadOnlyList<GameRegionProfile> Profiles { get; }

        private GameRegistry(IReadOnlyList<GameManifest> manifests)
        {
            Manifests = manifests;
            var listed = new List<GameManifest>();
            var profiles = new List<GameRegionProfile>();
            foreach (GameManifest m in manifests.Where(m => m.IsListed))
            {
                if (_byWireId.ContainsKey(m.Id))
                {
                    Logger.Log.Error($"Game manifest {m.Id} is listed twice; the first one is used.");
                    continue;
                }
                int index = listed.Count;
                listed.Add(m);
                profiles.Add(GameProfileBuilder.Build(m));
                _byWireId[m.Id] = index;
                foreach (string spelling in new[] { m.GameId }.Concat(m.Aliases ?? Array.Empty<string>()))
                    Claim(_bySpelling, spelling, index, m, "spelling");
                foreach (string name in new[] { m.Id, m.GameId, m.Name, m.ShortName }
                             .Concat(m.Aliases ?? Array.Empty<string>()).Concat(m.LegacyIds ?? Array.Empty<string>()))
                    Claim(_byLooseName, LooseKey(name), index, m, "loose name");
            }
            Listed = listed;
            Profiles = profiles;
            CommunityLanguages = new HashSet<string>(
                listed.Where(m => m.Translation?.Sources?.Contains(GameTranslation.SourceCommunity, StringComparer.Ordinal) == true)
                      .SelectMany(m => m.Translation.Targets ?? Array.Empty<string>()),
                StringComparer.Ordinal);
        }

        private static void Claim(Dictionary<string, int> map, string key, int index, GameManifest m, string what)
        {
            if (string.IsNullOrWhiteSpace(key)) return;
            if (map.TryGetValue(key, out int owner) && owner != index)
                Logger.Log.Error($"Game manifest {m.Id}: {what} \"{key}\" already belongs to another game; ignored.");
            else map[key] = index;
        }

        public static GameRegistry FromManifests(IEnumerable<GameManifest> manifests) =>
            new GameRegistry(manifests.Where(m => m != null).OrderBy(m => m.Order).ThenBy(m => m.Id, StringComparer.Ordinal).ToList());

        /// <summary>Lower-case letters and digits only, as the manifest validator compares loose names.</summary>
        public static string LooseKey(string name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;
            var sb = new StringBuilder(name.Length);
            foreach (char c in name)
            {
                char l = char.ToLowerInvariant(c);
                if ((l >= 'a' && l <= 'z') || (l >= '0' && l <= '9')) sb.Append(l);
            }
            return sb.ToString();
        }

        /// <summary>The profile for an exact GameId or alias (any case, no trimming); null when unknown.</summary>
        public GameRegionProfile ProfileOf(string gameIdOrAlias) =>
            gameIdOrAlias != null && _bySpelling.TryGetValue(gameIdOrAlias, out int i) ? Profiles[i] : null;

        /// <summary>The listed game for a Config["Game"] value: GameId or alias, any case, padding ignored.</summary>
        public GameManifest Find(string gameIdOrAlias)
        {
            string key = gameIdOrAlias?.Trim();
            return !string.IsNullOrEmpty(key) && _bySpelling.TryGetValue(key, out int i) ? Listed[i] : null;
        }

        public GameManifest FindByWireId(string wireId) =>
            wireId != null && _byWireId.TryGetValue(wireId, out int i) ? Listed[i] : null;

        // Loose matching includes alternate names and older IDs.
        // Use it only for art and colours, never game data.
        public GameManifest FindLoose(string name)
        {
            string key = LooseKey(name);
            return key.Length > 0 && _byLooseName.TryGetValue(key, out int i) ? Listed[i] : null;
        }

        /// <summary>The first listed game: what an unknown game borrows its art and colours from.</summary>
        public GameManifest Default => Listed.Count > 0 ? Listed[0] : null;

        /// <summary>Languages some listed game takes community fixes in (the backend's COMMUNITY_LANGS).</summary>
        public IReadOnlyCollection<string> CommunityLanguages { get; }

        // Match COMMUNITY_TARGETS using the exact wire ID, community source and target language.
        public bool TakesCommunityFixes(string wireId, string lang)
        {
            GameManifest m = FindByWireId(wireId);
            return m != null && string.Equals(m.Id, wireId, StringComparison.Ordinal) && m.Translation?.TakesCommunityFixes(lang) == true;
        }

        public IEnumerable<string> WireIds => Listed.Select(m => m.Id);

        public static bool ShowsDisplayModeTip(string game) => Current.Find(game)?.Desktop?.DisplayModeTip == true;

        // Guide links require both the capability and a site hub.
        public static GameManifest EndgameTeamsGame(string wireId) =>
            Current.FindByWireId(wireId) is { Desktop.EndgameTeams: true, Site.Hub: { Length: > 0 } } m ? m : null;

        public static GameManifest QuestGuidesGame(string wireId) =>
            Current.FindByWireId(wireId) is { Desktop.QuestGuides: true, Site.Hub: { Length: > 0 } } m ? m : null;

        // Unknown games or missing name tokens fall back to Traveler.
        public static IReadOnlyList<string> PlayerNameTokens(string game)
        {
            string[] tokens = Current.Find(game)?.Desktop?.PlayerNameTokens;
            if (tokens == null || tokens.Length == 0) return GameDesktop.DefaultPlayerNameTokens;
            // A name the game prints comes off the screen. The one saved in Settings can belong to another game.
            return Array.FindAll(tokens, t => !Array.Exists(PrintedNames(game), p => p.Token == t));
        }

        // Pack keys use the manifest's name or the builders' {NICKNAME} placeholder.
        public static string PackNameToken(string game) =>
            Current.Find(game)?.Desktop?.PlayerNameTokens is { Length: > 0 } tokens ? tokens[0] : GameDesktop.DefaultPackNameToken;

        public static GamePrintedName[] PrintedNames(string game) => Current.Find(game)?.Desktop?.PrintedNames ?? [];

        // What the pack holds where the game prints a name of any length.
        public static string[] NameStandIns(string game) =>
            PrintedNames(game).Select(p => p.Token).Prepend(PackNameToken(game)).Distinct(StringComparer.Ordinal).ToArray();

        public static GameSampleLine SampleLine(string game) =>
            Current.Find(game)?.Desktop?.Sample is { IsComplete: true } sample ? sample : null;

        // Beta games can be listed before their first pack is available.
        public static bool IsBeta(string game) => Current.Find(game)?.Status == GameManifest.StatusBeta;
    }
}
