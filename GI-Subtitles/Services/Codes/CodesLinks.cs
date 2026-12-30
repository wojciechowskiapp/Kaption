using System;
using System.Collections.Generic;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Services.Codes
{
    // Match the site's news.codes contract. HoYoLAB needs a redeem address
    // and in-game redemption needs a menu path.
    public static class CodesLinks
    {
        public static bool IsHoyolab(GameManifest game) =>
            game?.News?.Codes is { Kind: GameCodes.KindHoyolab } c && IsRedeemTemplate(c.RedeemUrl);

        public static bool IsInGame(GameManifest game) =>
            game?.News?.Codes is { Kind: GameCodes.KindInGame, RedeemHow.Path.Length: > 0 };

        public static bool HasCodesPage(GameManifest game) =>
            !string.IsNullOrWhiteSpace(game?.Site?.Hub) && (IsHoyolab(game) || IsInGame(game));

        public static string AllCodesUrl(GameManifest game, string uiLanguage) =>
            HasCodesPage(game)
                ? $"{CharacterPageLink.Site}/{(CharacterPageLink.IsPolish(uiLanguage) ? "pl/kody" : "codes")}/{game.Site.Hub.Trim()}/"
                : null;

        public static string RedeemUrl(GameManifest game, string code) =>
            IsHoyolab(game) && !string.IsNullOrEmpty(code)
                ? game.News.Codes.RedeemUrl.Replace(GameCodes.CodePlaceholder, Uri.EscapeDataString(code), StringComparison.Ordinal)
                : null;

        public static IReadOnlyList<string> InGamePath(GameManifest game) => IsInGame(game) ? game.News.Codes.RedeemHow.Path : null;

        public static string InGameUnlock(GameManifest game) =>
            IsInGame(game) && !string.IsNullOrWhiteSpace(game.News.Codes.RedeemHow.Unlock) ? game.News.Codes.RedeemHow.Unlock.Trim() : null;

        // games/game.schema.json: ^https://[^\s]*\{code\}[^\s]*$
        private static bool IsRedeemTemplate(string url) =>
            url != null && url.StartsWith("https://", StringComparison.Ordinal)
            && url.Contains(GameCodes.CodePlaceholder, StringComparison.Ordinal) && !url.AsSpan().ContainsAny(" \t\r\n");
    }
}
