using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Cards;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Stamina;

namespace GI_Subtitles.Services.Today
{
    public sealed record TodayServerChoice(string Id, string Name);

    // Games share the switch and server choice. Track automatic displays separately for each game.
    public static class TodayCardSettings
    {
        // TodayCard.LastShownDay.<wire id> records the game day of automatic display.
        public const string LastShownDayPrefix = "TodayCard.LastShownDay.";

        public static GameManifest ActiveGame() => GameRegistry.Current.Find(Config.Get<string>("Game", "Genshin"));

        // Prefer an explicit server, then infer from UID.
        // Fall back to the game's first server when unavailable.
        public static string ServerId => Config.Get<string>(FarmCardSettings.RegionKey, null) is { Length: > 0 } chosen ? chosen
            : BuildCardMemory.All().Select(u => GameRegistry.Current.Find(u.GameId)?.Resets?.ServerOfUid(u.Uid)?.Id).FirstOrDefault(id => id != null);

        /// <summary>Saves the server choice; an id that is not a server's shape is not written.</summary>
        public static bool SetServer(string id)
        {
            id = id?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(id) || id.Length > 16 || !id.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9'))) return false;
            Config.Set(FarmCardSettings.RegionKey, id);
            return true;
        }

        // Use the manifest's English name when a server lacks a localized label.
        public static IReadOnlyList<TodayServerChoice> Servers(GameManifest game, Func<string, string, string> l)
        {
            var servers = game?.Resets?.Servers;
            if (servers == null) return Array.Empty<TodayServerChoice>();
            return servers.Where(s => !string.IsNullOrWhiteSpace(s?.Id)).Select(s =>
            {
                string key = "FarmBlock_Region_" + char.ToUpperInvariant(s.Id[0]) + s.Id.Substring(1).ToLowerInvariant();
                return new TodayServerChoice(s.Id, l?.Invoke(key, s.Name ?? s.Id) ?? s.Name ?? s.Id);
            }).ToList();
        }

        // Ending events supplement a game with stamina, resets or rotating domains.
        // They cannot enable a card alone.
        public static bool HasCard(GameManifest game) =>
            game != null && game.IsListed && (game.Resets != null || StaminaCardModel.Supports(game) || FarmCardSettings.IsGame(game.GameId));

        // Use the local date only for games without reset data.
        public static string DayKey(GameManifest game, DateTimeOffset now, string serverId)
        {
            GameResetServer server = game?.Resets?.Server(serverId);
            return server != null
                ? ServerDay.At(now, game.Resets, server).Key(server.UtcOffset, game.Resets.DailyHour)
                : now.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        /// <summary>The day this game's card last showed by itself. Genshin's falls back to the farm card's old key.</summary>
        public static string LastShownDay(GameManifest game)
        {
            if (game == null) return null;
            string own = Config.Get<string>(LastShownDayPrefix + game.Id, null);
            return own ?? (FarmCardSettings.IsGame(game.GameId) ? FarmCardSettings.LastShownDay : null);
        }

        public static void SetLastShownDay(GameManifest game, string day)
        {
            if (game == null) return;
            // An empty day (never shown) is written as such, not removed: Genshin would fall back to the old key.
            Config.Set(LastShownDayPrefix + game.Id, day ?? "");
        }
    }
}
