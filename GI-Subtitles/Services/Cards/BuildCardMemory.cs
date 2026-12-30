using System.Collections.Generic;
using System.Linq;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Today;

namespace GI_Subtitles.Services.Cards
{
    // Save one UID per game in Config.json. Never send a malformed saved value.
    public static class BuildCardMemory
    {
        public const string KeyPrefix = "BuildCard.Uid.";

        // Fold aliases into the same profile key.
        public static string KeyFor(string gameId) =>
            BuildCardLink.CardGame(gameId) == null ? null : KeyPrefix + GameRegionProfile.Get(gameId).GameId;

        // A typed Genshin farm UID takes precedence over a screen reading.
        public static string Recall(string gameId)
        {
            string key = KeyFor(gameId);
            if (key == null) return null;
            if (FarmCardSettings.IsGame(gameId) && FarmCardSettings.Uid is string typed) return typed;
            string uid = Config.Get<string>(key, null)?.Trim();
            return BuildCardLink.IsUid(uid) ? uid : null;
        }

        public static bool Remember(string gameId, string uid)
        {
            string key = KeyFor(gameId);
            if (key == null || !BuildCardLink.IsUid(uid)) return false;
            if (Config.Get<string>(key, null) != uid) Config.Set(key, uid);
            return true;
        }

        public static IReadOnlyList<(string GameId, string Uid)> All()
        {
            var all = new List<(string, string)>();
            foreach (var profile in GameRegionProfile.RegisteredProfiles)
                if (Recall(profile.GameId) is string uid) all.Add((profile.GameId, uid));
            return all;
        }

        // Forget every game's UID and the associated Genshin showcase.
        public static int ForgetAll() => ForgetAll(out _);

        private static bool _removalOwed;

        // Keep deletion available while any data remains on disk.
        public static bool RemovalOwed => _removalOwed || FarmTodayData.RemovalOwed;

        public static int ForgetAll(out bool gone)
        {
            string farm = KeyFor(FarmCardSettings.GameId);
            string[] keys = GameRegionProfile.RegisteredProfiles.Select(p => KeyFor(p.GameId)).Where(k => k != null).ToArray();
            int forgotten = keys.Count(k => Config.Has(k) || k == farm && FarmCardSettings.Uid != null);
            gone = Config.Erase(keys) & FarmTodayData.ForgetPlayer();
            _removalOwed = !gone;
            return forgotten;
        }
    }
}
