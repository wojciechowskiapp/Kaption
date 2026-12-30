using System;
using System.Collections.Generic;

namespace GI_Subtitles.Services.Characters
{
    // Only accept absolute HTTPS guide URLs without user info.
    // Keep host labels in sync with the website.
    public static class RotationSource
    {
        public const int MaxLength = 512;

        private static readonly Dictionary<string, string> Names = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["keqingmains.com"] = "KQM",
            ["game8.co"] = "Game8",
            ["gamewith.net"] = "GameWith",
            ["mobalytics.gg"] = "Mobalytics",
            ["reddit.com"] = "Reddit",
            ["hoyolab.com"] = "HoYoLAB",
            ["prydwen.gg"] = "Prydwen",
            ["icy-veins.com"] = "Icy Veins",
            ["genshin.gg"] = "genshin.gg",
            ["genshin-builds.com"] = "Genshin Builds",
        };

        // An invalid source removes the link without dropping the rotation.
        public static string Normalize(string url)
        {
            url = (url ?? "").Trim();
            if (url.Length == 0 || url.Length > MaxLength) return "";
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return "";
            if (uri.UserInfo.Length > 0 || uri.Host.Length == 0) return "";
            return url;
        }

        public static string Host(string url) =>
            Normalize(url) is string u && u.Length > 0 ? new Uri(u).Host.ToLowerInvariant() : "";

        public static string SiteName(string url)
        {
            string host = Host(url);
            if (host.StartsWith("www.", StringComparison.Ordinal)) host = host.Substring(4);
            else if (host.StartsWith("old.", StringComparison.Ordinal)) host = host.Substring(4);
            return Names.TryGetValue(host, out string name) ? name : host;
        }
    }
}
