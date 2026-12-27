using System;
using System.Text;
using System.Text.RegularExpressions;

namespace GI_Subtitles.Services.Diagnostics
{
    /// <summary>
    /// Which log records hold the game's dialogue or a speaker's name. Kaption marks them where they are written
    /// (<see cref="Common.Logger.Dialogue"/>), so the diagnostic file can leave them out. Older versions wrote the same
    /// records without a mark, and their app.log is still on the disk after an update: those go by their first words.
    /// </summary>
    internal static partial class DialogueRecords
    {
        public const string Mark = "[dialogue] ";

        [GeneratedRegex(@"^(?:\[dialogue\] |HOT CACHE |Color-detected NPC=|Speaker row, not painted|Not dialogue, not painted|Convert ocrResult for |"
            + @"Predictive pre-display: |Faded read ignored: |Text classification \(|OCR Text: |OCR Content: |Pre-loaded \d+ first-lines for NPC | *sample\[\d\]: |"
            + @"(?:Dialogue evidence|Speaker row) check failed for """
            + @"|(?:PreloadForNpc|TryHotCacheMatch|FindClosestMatch|FindMatchWithHeaderSeparated) threw for ""|OnTextMatched threw for key="")",
            RegexOptions.CultureInvariant)]
        private static partial Regex DialogueMessage();

        /// <summary>app.log's layout (App.config): "[LEVEL] Time：… Content：message". Any other line continues the record above.</summary>
        [GeneratedRegex(@"^\[[A-Z]+ *\] Time：.*?Content：(?<message>.*)$", RegexOptions.CultureInvariant)]
        private static partial Regex RecordStart();

        public static bool Holds(string message) => message != null && DialogueMessage().IsMatch(message);

        /// <summary>
        /// The log without its dialogue records, the rows they run over included. <paramref name="startsMidway"/>: the
        /// text was cut at the front, so what stands before the first record may be the end of a dialogue line and goes too.
        /// </summary>
        public static string RemoveFrom(string log, bool startsMidway, out int removed)
        {
            removed = 0;
            var kept = new StringBuilder(log.Length);
            bool dropping = startsMidway;
            foreach (string line in log.Split('\n'))
            {
                var start = RecordStart().Match(line);
                if (start.Success)
                {
                    dropping = Holds(start.Groups["message"].Value);
                    if (dropping) removed++;
                }
                if (!dropping) kept.Append(line).Append('\n');
            }
            if (kept.Length > 0) kept.Length--;
            return kept.ToString();
        }
    }
}
