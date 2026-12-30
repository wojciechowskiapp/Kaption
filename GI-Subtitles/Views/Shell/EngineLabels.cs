using System;
using System.Globalization;

namespace GI_Subtitles.Views.Shell
{
    // Keep model names, counts and driver details in diagnostics.
    // The status bar shows only the processor and readiness.
    public static class EngineLabels
    {
        public static string ProductName(string adapterDescription)
        {
            if (string.IsNullOrWhiteSpace(adapterDescription)) return null;
            string a = adapterDescription.Trim();
            int details = a.IndexOf(" (vendor", StringComparison.OrdinalIgnoreCase);
            if (details > 0) a = a[..details];
            return a.Trim();
        }

        public static string Chip(bool onGpu, Func<string, string, string> L) =>
            onGpu ? L("shell_Chip_Gpu", "GPU") : L("shell_Chip_Cpu", "CPU");

        // A beta game without a published pack is still waiting for release.
        public static string SubtitlesChip(bool loaded, bool packMissing, bool packComing, Func<string, string, string> L)
        {
            if (loaded) return L("shell_Chip_Subtitles", "Subtitles ready");
            if (packMissing && packComing) return L("shell_Chip_DictComing", "Subtitles on the way");
            if (packMissing) return L("Dash_Status_TranslationDataMissing", "Translation data missing");
            return L("shell_Chip_SubtitlesLoading", "Loading subtitles");
        }

        // Use the game's display name. Only advanced mode includes line and index counts.
        public static string SubtitlesTip(string gameDisplayName, string language, bool advanced, int lines, int indexEntries, CultureInfo culture,
                                          Func<string, string, string> L)
        {
            string tip = $"{gameDisplayName} · {language}";
            if (!advanced) return tip;
            return tip + "\n" + string.Format(culture, L("shell_Chip_Subtitles_AdvancedTip_Format", "{0:N0} lines · {1:N0} index entries"), lines, indexEntries);
        }
    }
}
