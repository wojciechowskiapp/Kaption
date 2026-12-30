using System;
using System.Collections.Generic;
using System.Linq;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Assist;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Services.Experiments
{
    public sealed record ExperimentRow(string Id, string Title, string Sentence, string Ask, string Icon);

    // Each experiment requires its own opt-in. Ask once and keep disabled features hidden and inactive.
    public static class ExperimentSwitches
    {
        /// <summary>Read game screen on Characters: names for the roster, the quest log for its guide (GuideScanView).</summary>
        public const string ScreenScan = "screen-scan";
        // Experimental reader.<id> uses Assist.Reader.<id>.
        public const string ReaderPrefix = "reader.";

        public const string ScreenScanKey = "Experiments.ScreenScan";
        public const string AgreedKey = "Experiments.Agreed";

        /// <summary>Raised after a switch changes, with the experiment's id, from the thread that changed it.</summary>
        public static event Action<string> Changed;

        public static bool ScreenScanOn => IsOn(ScreenScan);

        public static bool IsOn(string id) => id switch
        {
            ScreenScan => Config.Get(ScreenScanKey, false),
            _ => ReaderOf(id) is { } reader && AssistSettings.IsOn(reader),
        };

        public static void SetOn(string id, bool on)
        {
            if (IsOn(id) == on) return;
            if (id == ScreenScan) Config.Set(ScreenScanKey, on);
            else if (ReaderOf(id) is { } reader) AssistSettings.SetOn(reader, on);
            else return;
            Changed?.Invoke(id);
        }

        public static bool HasAgreed(string id) =>
            !string.IsNullOrEmpty(id) && (Config.Get<string[]>(AgreedKey, null) ?? []).Contains(id, StringComparer.Ordinal);

        public static void Agree(string id)
        {
            if (string.IsNullOrEmpty(id) || HasAgreed(id)) return;
            Config.Set(AgreedKey, (Config.Get<string[]>(AgreedKey, null) ?? []).Append(id).ToArray());
        }

        public static string ReaderOf(string id) =>
            id != null && id.Length > ReaderPrefix.Length && id.StartsWith(ReaderPrefix, StringComparison.Ordinal) ? id[ReaderPrefix.Length..] : null;

        // List experimental readers here only, outside the regular helper card.
        public static IReadOnlyList<ExperimentRow> Rows(GameManifest game, Func<string, string, string> l)
        {
            var rows = new List<ExperimentRow>
            {
                new(ScreenScan,
                    l("Experiment_ScreenScan_Title", "Read game screen"),
                    l("Experiment_ScreenScan_Body", "Reads the character names on your game screen, and in Genshin Impact your quest log, only when you start a read on Characters, and never presses anything in the game or keeps the picture."),
                    l("Experiment_ScreenScan_Ask", "A Read game screen button will show up on Characters. Kaption looks at the game only when you start a read there, forgets the picture straight away and saves only the characters you confirm. Turn it on?"),
                    "screen"),
            };
            var readers = game?.Desktop?.Assist?.Readers;
            if (readers == null) return rows;
            foreach (string id in readers.Where(r => r.Value?.Experimental == true).Select(r => r.Key).OrderBy(k => k, StringComparer.Ordinal))
                rows.Add(new(ReaderPrefix + id, l("Assist_Reader_" + id + "_Title", id), l("Assist_Reader_" + id + "_Body", ""),
                    l("Experiments_AskReader", "Kaption will read this off the game screen while subtitles run and keep what it reads on this PC. Turn it on?"),
                    "spark"));
            return rows;
        }
    }
}
