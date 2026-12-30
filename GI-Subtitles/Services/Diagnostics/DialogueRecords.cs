using System;
using System.Text;
using System.Text.RegularExpressions;

namespace GI_Subtitles.Services.Diagnostics
{
    // Exclude marked dialogue and speaker names.
    // Match older unmarked records by prefix because logs survive updates.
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

        // Remove continuation lines too. A truncated log can begin partway through a dialogue record.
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
