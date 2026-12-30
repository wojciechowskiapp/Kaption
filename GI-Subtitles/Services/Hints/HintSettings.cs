using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Notices;
using GI_Subtitles.Services.QuickTranslate;

namespace GI_Subtitles.Services.Hints
{
    // Hint settings stay on this PC.
    public static class HintSettings
    {
        /// <summary>The card shows on its own. An absent key means on, and nothing writes it until the player chooses.</summary>
        public const string EnabledKey = "Hints.Enabled";
        public const bool DefaultEnabled = true;
        public const string PinnedKey = "Hints.Pinned";
        /// <summary>Per game (wire id): "left" or "top", the place the player moved the card to.</summary>
        public const string PlaceKeyPrefix = "Hints.Place.";
        public const string StateKey = "Hints.State";
        /// <summary>Lets the card out in the end-to-end test mode, where it is otherwise silent.</summary>
        public const string InE2EKey = "Hints.InE2E";

        // Changes arrive on the writing thread. Cache the values so the timer never reads Config.
        public static event Action Changed;

        public static bool Enabled
        {
            get => Resolve(Config.Has(EnabledKey) ? Config.Get(EnabledKey, DefaultEnabled) : null);
            set
            {
                if (Enabled == value) return;
                Config.Set(EnabledKey, value);
                Changed?.Invoke();
            }
        }

        public static bool Resolve(bool? saved) => saved ?? DefaultEnabled;

        public static bool Pinned
        {
            get => Config.Get(PinnedKey, false);
            set
            {
                if (Pinned == value) return;
                Config.Set(PinnedKey, value);
                Changed?.Invoke();
            }
        }

        public static HintPlace Place(string wireId) =>
            string.IsNullOrEmpty(wireId) ? HintPlace.Left : HintPlacement.ParsePlace(Config.Get<string>(PlaceKeyPrefix + wireId, null));

        public static void SetPlace(string wireId, HintPlace place)
        {
            if (string.IsNullOrEmpty(wireId) || Place(wireId) == place) return;
            Config.Set(PlaceKeyPrefix + wireId, HintPlacement.NameOf(place));
            Changed?.Invoke();
        }

        public static bool AllowedInThisMode => !E2EMode.IsActive || Config.Get(InE2EKey, false);

        // Save initial state immediately. Only completed setup with no subtitle
        // ever shown distinguishes a new install here.
        public static HintState LoadState(bool newInstall, DateTimeOffset now)
        {
            // Read as a node: a value of the wrong kind is then nothing, not a failed read for Sentry.
            HintState state = HintState.FromJson(Config.Get<JsonNode>(StateKey, null));
            if (state != null) return state;
            state = HintState.Create(NoticeGate.DayOf(now), newInstall, KeysUsedBefore());
            SaveState(state);
            return state;
        }

        public static void SaveState(HintState state)
        {
            if (state != null) Config.Set<JsonNode>(StateKey, state.ToJson());
        }

        /// <summary>The shortcuts an older version left a trace of: a saved Ctrl+Q area, a file of the player's own fixes.</summary>
        private static List<int> KeysUsedBefore()
        {
            var used = new List<int>(2);
            if (Config.Has(QuickTranslateArea.ConfigKey)) used.Add(HintCatalog.KeyQuickTranslate);
            if (AnyOwnFixes()) used.Add(HintCatalog.KeyFixLine);
            return used;
        }

        private static bool AnyOwnFixes()
        {
            try
            {
                foreach (GameManifest game in GameRegistry.Current.Listed)
                {
                    string dir = GameDataPaths.GameDir(game.GameId);
                    if (Directory.Exists(dir) && Directory.EnumerateFiles(dir, "overrides.*.json").Any()) return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
            return false;
        }
    }
}
