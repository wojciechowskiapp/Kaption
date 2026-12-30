using System.Text;
using System.Text.RegularExpressions;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Detection;

namespace GI_Subtitles.Services.Cards
{
    // The site accepts game and uid query parameters.
    // Without a valid UID it opens the selected game's form.
    public static class BuildCardLink
    {
        public const string PolishPath = "/pl/moj-build/";
        public const string EnglishPath = "/my-build/";

        private static readonly Regex UidShape = new Regex("^[1-9][0-9]{8,9}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>A UID as the reader and the page take it: 9 or 10 ASCII digits, no leading zero.</summary>
        public static bool IsUid(string uid) => uid != null && UidShape.IsMatch(uid);

        // Resolve aliases to site IDs. Unsupported games have no card.
        public static string CardGame(string gameId)
        {
            if (string.IsNullOrWhiteSpace(gameId)) return null;
            return GameRegionProfile.Get(gameId).GameId?.ToLowerInvariant() switch
            {
                "genshin" => "genshin",
                "starrail" => "starrail",
                "zzz" => "zzz",
                _ => null,
            };
        }

        public static string Url(string cardGame, string uid, string uiLanguage)
        {
            var url = new StringBuilder(CharacterPageLink.Site)
                .Append(CharacterPageLink.IsPolish(uiLanguage) ? PolishPath : EnglishPath);
            char separator = '?';
            if (cardGame is "genshin" or "starrail" or "zzz")
            {
                url.Append(separator).Append("game=").Append(cardGame);
                separator = '&';
            }
            if (IsUid(uid)) url.Append(separator).Append("uid=").Append(uid);
            return url.ToString();
        }
    }
}
