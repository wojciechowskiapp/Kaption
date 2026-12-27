using System;
using System.Net;
using GI_Subtitles.Views.Shell;

namespace GI_Subtitles.Services.Security;

/// <summary>
/// The last page of a sign-in, shown by the browser from this PC: one for done, one for every failure. Its words come
/// only from the app's own strings, never from the address, and it loads nothing from anywhere.
/// </summary>
internal static class SignInPage
{
    /// <summary>Sent with the page, so the browser itself refuses scripts and outside files.</summary>
    internal const string ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; img-src data:; frame-ancestors 'none'";

    internal static string Done() => Html(UiLanguage.Current,
        L("Login_Page_Done_Title", "You're signed in"),
        L("Login_Page_Done_Next", "Close this tab and go back to Kaption."));

    internal static string Failed() => Html(UiLanguage.Current,
        L("Login_Error_Title_Generic", "Sign-in didn't go through"),
        L("Login_Page_Failed_Next", "Go back to Kaption and sign in again."));

    internal static string Html(string culture, string title, string next)
    {
        string logo = "data:image/svg+xml," + Uri.EscapeDataString(Logo);
        string heading = WebUtility.HtmlEncode(title);
        return $$"""
            <!DOCTYPE html>
            <html lang="{{culture[..2]}}">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{{heading}} | Kaption</title>
            <link rel="icon" href="{{logo}}">
            <style>
              :root { color-scheme: dark; }
              body { margin: 0; min-height: 100vh; display: grid; place-content: center; justify-items: center; box-sizing: border-box; padding: 24px 24px 12vh;
                     background: #0B0D17; color: #D1D5DB; font: 18px/1.6 -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif; text-align: center; }
              img { width: 64px; height: 64px; }
              h1 { margin: 24px 0 8px; color: #FFF; font-size: 30px; line-height: 1.2; font-weight: 700; letter-spacing: -.02em; text-wrap: balance; }
              p { margin: 0; }
            </style>
            </head>
            <body>
            <img src="{{logo}}" alt="Kaption">
            <h1>{{heading}}</h1>
            <p>{{WebUtility.HtmlEncode(next)}}</p>
            </body>
            </html>
            """;
    }

    private static string L(string key, string fallback) =>
        System.Windows.Application.Current?.TryFindResource(key) as string ?? fallback;

    /// <summary>The site's mark (landing/public/favicon.svg) without its light effects.</summary>
    private const string Logo = """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><defs>
        <linearGradient id="n" x1="13" y1="0" x2="46" y2="64" gradientUnits="userSpaceOnUse"><stop stop-color="#1D66FB"/><stop offset=".46" stop-color="#2A35B8"/><stop offset="1" stop-color="#7834FF"/></linearGradient>
        <linearGradient id="l" x1="17" y1="12" x2="26" y2="36" gradientUnits="userSpaceOnUse"><stop stop-color="#FFF"/><stop offset=".28" stop-color="#DEFBFF"/><stop offset=".6" stop-color="#89C8FF"/><stop offset=".9" stop-color="#406EDE"/><stop offset="1" stop-color="#303AAA"/></linearGradient>
        <linearGradient id="f" x1="31" y1="33" x2="45" y2="52" gradientUnits="userSpaceOnUse"><stop stop-color="#4130A8"/><stop offset=".2" stop-color="#9077EB"/><stop offset=".47" stop-color="#CCC2FF"/><stop offset=".84" stop-color="#FAF7FF"/><stop offset="1" stop-color="#D8D5FF"/></linearGradient>
        </defs><path fill="url(#n)" d="M20 0H44C58 0 64 6 64 20V44C64 58 58 64 44 64H20C6 64 0 58 0 44V20C0 6 6 0 20 0Z"/>
        <path fill="url(#l)" d="M10.9 45.4 14 21.1C14.9 14.4 18.9 11 24.7 11 27.1 11 28 12.5 27.6 15.3L24.1 42.8 18 51.3C12.8 52.3 10.3 50.1 10.9 45.4Z"/>
        <path fill="url(#f)" d="M24.6 36.2 34.8 26.4C39.5 34 44.1 40.2 50.5 46.7 53.8 50 52.8 52.6 48.8 52.9 41.9 53.5 37.2 51.5 33.2 46.5Z"/>
        <path fill="#F4F8FF" d="M10.9 45.4C11.3 42.1 14.7 40.9 18.6 37.2 25.9 30.3 30.6 23.2 38.8 15.5 42.3 12.2 46.3 10.8 50.9 11.2 54.6 11.5 55.8 14.1 53.1 17.1 43.1 27.7 33.8 38.8 24.1 49.1 21.8 51.6 19.3 53 16.5 53 12.1 53 10.3 50.1 10.9 45.4Z"/></svg>
        """;
}
