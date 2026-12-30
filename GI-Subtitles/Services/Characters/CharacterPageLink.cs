using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace GI_Subtitles.Services.Characters
{
    // Match the site's character URLs. Try the bundle,
    // then generate a roster slug, then search the hub.
    public static class CharacterPageLink
    {
        public const string Site = "https://kaption.one";

        // The site's own check for a slug, also applied to slugs that come with the bundle.
        private static readonly Regex ValidSlug = new Regex("^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex NotSlug = new Regex("[^a-z0-9]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex PagePath = new Regex("^/(?:pl/postacie|characters)/([a-z0-9-]+)/([a-z0-9-]+)/?$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // Slugs per catalog: the namesake rule needs the whole roster, and a catalog never changes once loaded.
        private static readonly ConditionalWeakTable<CharacterCatalog, IReadOnlyDictionary<string, string>> SlugsByCatalog =
            new ConditionalWeakTable<CharacterCatalog, IReadOnlyDictionary<string, string>>();

        public static string GameSlug(string game)
        {
            switch ((game ?? "").Trim().ToLowerInvariant())
            {
                case "genshin": return "genshin-impact";
                case "starrail": case "hsr": return "honkai-star-rail";
                case "zzz": case "zenless": return "zenless-zone-zero";
                case "wuwa": return "wuthering-waves";
                default: return "";
            }
        }

        public static bool IsPolish(string uiLanguage) =>
            uiLanguage != null && uiLanguage.StartsWith("pl", StringComparison.OrdinalIgnoreCase);

        public static string PageUrl(string gameSlug, string characterSlug, string uiLanguage) =>
            string.IsNullOrEmpty(gameSlug) || string.IsNullOrEmpty(characterSlug) ? ""
            : $"{Site}/{Section(uiLanguage)}/{gameSlug}/{characterSlug}/";

        public static string HubUrl(string gameSlug, string name, string uiLanguage) =>
            string.IsNullOrEmpty(gameSlug) ? ""
            : $"{Site}/{Section(uiLanguage)}/{gameSlug}/" + (string.IsNullOrWhiteSpace(name) ? "" : "?q=" + Uri.EscapeDataString(name));

        private static string Section(string uiLanguage) => IsPolish(uiLanguage) ? "pl/postacie" : "characters";

        public static string For(CharacterRecord record, CharacterCatalog catalog, string uiLanguage)
        {
            if (record == null) return "";
            string game = GameSlug(catalog?.Game);

            // A page URL from the bundle: its slug is canonical; the language follows the interface.
            if (TryParsePageUrl(record.PageUrl, out string urlGame, out string urlSlug))
                return PageUrl(urlGame, urlSlug, uiLanguage);
            if (IsSitePage(record.PageUrl)) return record.PageUrl;

            if (game.Length == 0) return "";
            string slug = SlugFor(record, catalog);
            return slug.Length > 0 ? PageUrl(game, slug, uiLanguage) : HubUrl(game, record.Name, uiLanguage);
        }

        public static string SlugFor(CharacterRecord record, CharacterCatalog catalog)
        {
            if (record == null) return "";
            if (IsValidSlug(record.Slug)) return record.Slug;
            if (catalog == null || catalog.Characters.Count == 0) return Fallback(record);
            var slugs = SlugsByCatalog.GetValue(catalog, c => AssignSlugs(c.Characters));
            return slugs.TryGetValue(record.Id ?? "", out string slug) ? slug : Fallback(record);
        }

        private static string Fallback(CharacterRecord record) =>
            Slugify(record.Name) is string s && s.Length > 0 ? s : Slugify(record.Id ?? "");

        public static bool IsValidSlug(string slug) => !string.IsNullOrEmpty(slug) && ValidSlug.IsMatch(slug);

        // Match site slugify by expanding ampersands to “and”
        // and folding accents and ligatures to ASCII.
        public static string Slugify(string name)
        {
            string s = (name ?? "").Replace("&", " and ").Normalize(NormalizationForm.FormKD);
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (c >= '̀' && c <= 'ͯ') continue; // combining marks the decomposition split off
                switch (c)
                {
                    case 'ł': case 'Ł': sb.Append('l'); break;
                    case 'ø': case 'Ø': sb.Append('o'); break;
                    case 'æ': case 'Æ': sb.Append("ae"); break;
                    case 'ß': sb.Append("ss"); break;
                    default: sb.Append(c); break;
                }
            }
            return NotSlug.Replace(sb.ToString().ToLowerInvariant(), "-").Trim('-');
        }

        // The lowest ID keeps the plain name. Disambiguate by weapon or path,
        // element, both, ID and finally numeric suffixes.
        public static IReadOnlyDictionary<string, string> AssignSlugs(IEnumerable<CharacterRecord> characters)
        {
            var ordered = (characters ?? Enumerable.Empty<CharacterRecord>()).Where(c => c != null).ToList();
            ordered.Sort(IdOrder); // List.Sort is not stable, but ids are unique, so equal keys never meet
            var groups = new List<KeyValuePair<string, List<CharacterRecord>>>();
            var index = new Dictionary<string, List<CharacterRecord>>(StringComparer.Ordinal);
            foreach (var c in ordered)
            {
                string slug = Slugify(c.Name);
                string baseSlug = slug.Length > 0 ? slug : "character-" + Slugify(c.Id ?? "");
                if (!index.TryGetValue(baseSlug, out var members))
                {
                    index[baseSlug] = members = new List<CharacterRecord>();
                    groups.Add(new KeyValuePair<string, List<CharacterRecord>>(baseSlug, members));
                }
                members.Add(c);
            }

            var taken = new HashSet<string>(StringComparer.Ordinal);
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var group in groups)
            {
                string b = group.Key;
                for (int i = 0; i < group.Value.Count; i++)
                {
                    var c = group.Value[i];
                    string[] tries = i == 0 ? new[] { b } : new[]
                    {
                        $"{b}-{Slugify(c.WeaponType)}",
                        $"{b}-{Slugify(c.Element)}",
                        $"{b}-{Slugify(c.WeaponType)}-{Slugify(c.Element)}",
                        $"{b}-{Slugify(c.Id ?? "")}",
                    };
                    string slug = tries.FirstOrDefault(s => s.Length > 0 && !s.EndsWith("-", StringComparison.Ordinal) && !taken.Contains(s));
                    for (int n = 2; slug == null; n++)
                        if (!taken.Contains($"{b}-{n}")) slug = $"{b}-{n}";
                    taken.Add(slug);
                    result[c.Id ?? ""] = slug;
                }
            }
            return result;
        }

        // The site's idOrder: numeric when both ids are numbers and differ, else plain code-unit order.
        private static int IdOrder(CharacterRecord a, CharacterRecord b)
        {
            bool na = double.TryParse(a.Id, NumberStyles.Float, CultureInfo.InvariantCulture, out double x);
            bool nb = double.TryParse(b.Id, NumberStyles.Float, CultureInfo.InvariantCulture, out double y);
            if (na && nb && x != y) return x < y ? -1 : 1;
            return string.CompareOrdinal(a.Id ?? "", b.Id ?? "");
        }

        /// <summary>An https URL on kaption.one (the only site the page link may open).</summary>
        public static bool IsSitePage(string url) =>
            Uri.TryCreate(url ?? "", UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps
            && (u.Host == "kaption.one" || u.Host.EndsWith(".kaption.one", StringComparison.Ordinal));

        public static bool TryParsePageUrl(string url, out string gameSlug, out string characterSlug)
        {
            gameSlug = characterSlug = "";
            if (!IsSitePage(url)) return false;
            var m = PagePath.Match(new Uri(url).AbsolutePath);
            if (!m.Success || !IsValidSlug(m.Groups[2].Value) || !IsValidSlug(m.Groups[1].Value)) return false;
            gameSlug = m.Groups[1].Value;
            characterSlug = m.Groups[2].Value;
            return true;
        }
    }
}
