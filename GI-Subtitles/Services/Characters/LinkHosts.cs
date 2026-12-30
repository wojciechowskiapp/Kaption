using System;

namespace GI_Subtitles.Services.Characters
{
    // Draw marks locally so viewing a character makes no requests to external sites.
    public static class LinkHosts
    {
        public const string Generic = "link";
        public const string YouTube = "youtube";

        // Each host suffix maps to an icon key and a monogram, empty for drawn glyphs.
        private static readonly (string Suffix, string Key, string Monogram)[] Known =
        {
            ("game8.co", "game8", "8"),
            ("game8.jp", "game8", "8"),
            ("keqingmains.com", "kqm", "K"),
            ("fandom.com", "fandom", "F"),
            ("hoyolab.com", "hoyolab", "H"),
            ("prydwen.gg", "prydwen", "P"),
            ("reddit.com", "reddit", "r"),
            ("youtube.com", YouTube, ""),
            ("youtu.be", YouTube, ""),
        };

        public static string KeyFor(string url) => Find(url).Key;

        public static string MonogramFor(string url) => Find(url).Monogram;

        private static (string Key, string Monogram) Find(string url)
        {
            if (!Uri.TryCreate(url ?? "", UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
                return (Generic, "");
            string host = uri.Host.ToLowerInvariant();
            foreach (var (suffix, key, monogram) in Known)
            {
                // Whole labels only: "fandom.com" and "x.fandom.com", never "notfandom.com".
                if (host == suffix || host.EndsWith("." + suffix, StringComparison.Ordinal)) return (key, monogram);
            }
            return (Generic, "");
        }
    }
}
