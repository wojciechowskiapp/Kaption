using System.Collections.Generic;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Cards;
using GI_Subtitles.Services.Detection;

namespace GI_Subtitles.Services.Today
{
    // Farm and build cards share one UID per profile ID. Store or send only valid UID values.
    public static class FarmCardSettings
    {
        public const string EnabledKey = "FarmCardEnabled";
        public const string RegionKey = "FarmCardRegion";
        public const string LastShownDayKey = "FarmCardLastShownDay";
        public const string UidKeyPrefix = "ShowcaseUid_";

        /// <summary>Only Genshin rotates its domains by weekday.</summary>
        public static string GameId => GameRegionProfile.Get("Genshin").GameId;

        public static bool IsActiveGame() => IsGame(Config.Get<string>("Game", "Genshin"));

        public static bool IsGame(string game) =>
            !string.IsNullOrWhiteSpace(game) && string.Equals(GameRegionProfile.Get(game).GameId, GameId, System.StringComparison.Ordinal);

        public static bool Enabled
        {
            get => Config.Get(EnabledKey, true);
            set => Config.Set(EnabledKey, value);
        }

        /// <summary>The server the player chose, else the one the UID is on, else Europe.</summary>
        public static FarmServer Region
        {
            get => ServerDay.Parse(TodayCardSettings.ServerId);
            set => Config.Set(RegionKey, ServerDay.Id(value));
        }

        public static string LastShownDay
        {
            get => Config.Get<string>(LastShownDayKey, null);
            set => Config.Set(LastShownDayKey, value);
        }

        public static string UidKey(string gameId) => UidKeyPrefix + GameRegionProfile.Get(gameId).GameId;

        public static string Uid
        {
            get
            {
                string uid = Config.Get<string>(UidKey(GameId), null)?.Trim();
                return BuildCardLink.IsUid(uid) ? uid : null;
            }
        }

        public static bool SaveUid(string uid)
        {
            uid = uid?.Trim();
            if (!BuildCardLink.IsUid(uid)) return false;
            // In one write: a UID read off the screen earlier, maybe a misread one, goes.
            Config.SetMany(new Dictionary<string, object> { [UidKey(GameId)] = uid, [BuildCardMemory.KeyFor(GameId)] = null });
            return true;
        }

        /// <summary>Forgets the typed UID and the one read off the screen; false when one is still on the disk.</summary>
        public static bool ForgetUid() => Config.Erase(UidKey(GameId), BuildCardMemory.KeyFor(GameId));

        // Suggest a scanned UID but save it here only on the player's click.
        public static string SuggestedUid => Uid == null ? BuildCardMemory.Recall(GameId) : null;
    }
}
