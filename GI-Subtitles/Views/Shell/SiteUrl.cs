using System;
using System.Diagnostics;
using System.Linq;

namespace GI_Subtitles.Views.Shell
{
    /// <summary>Set the site's language for one visit, only when opening a page in the browser.</summary>
    internal static class SiteUrl
    {
        internal static bool IsWebAddress(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
            uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.IsWellFormedOriginalString();

        internal static void Open(string url)
        {
            if (!IsWebAddress(url)) throw new ArgumentException("Expected a web address.", nameof(url));
            Process.Start(new ProcessStartInfo(WithLanguage(url, UiLanguage.Current)) { UseShellExecute = true });
        }

        internal static string WithLanguage(string url, string uiLanguage)
        {
            string code = uiLanguage?.ToLowerInvariant() switch
            {
                "pl" or "pl-pl" => "pl",
                "en" or "en-us" => "en",
                _ => null
            };
            if (code == null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps || uri.Host != "kaption.one" ||
                !uri.IsDefaultPort || uri.UserInfo.Length != 0) return url;
            string route = Uri.UnescapeDataString(uri.AbsolutePath).ToLowerInvariant();
            if (route.StartsWith("/pl/", StringComparison.Ordinal)) route = route[3..];
            // Static pages end in a slash, with a few older links still using the short form.
            if (!route.EndsWith('/') && route is not ("/how-to/region" or "/referrals" or "/legal/eula" or "/legal/privacy"))
                return url;
            if (route.Split('/')[1] is "api" or "data" or "auth" or "login" or "download" or "download-return"
                or "pobierz" or "releases" or "discord") return url;

            // Keep the original query encoding, order and fragment. Remove stale hints before adding ours.
            int hash = url.IndexOf('#');
            string fragment = hash < 0 ? "" : url[hash..];
            string page = hash < 0 ? url : url[..hash];
            int question = page.IndexOf('?');
            string path = question < 0 ? page : page[..question];
            string query = question < 0 ? "" : page[(question + 1)..];
            var pairs = query.Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Where(pair => Uri.UnescapeDataString(pair.Split('=', 2)[0]) != "kaption_lang")
                .Append("kaption_lang=" + code);
            return path + "?" + string.Join("&", pairs) + fragment;
        }
    }
}
