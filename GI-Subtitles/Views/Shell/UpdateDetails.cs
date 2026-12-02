using System;
using System.Collections.Generic;

namespace GI_Subtitles.Views.Shell
{
    /// <summary>Reads what the start's sync replaced: one "game/language" per line.</summary>
    internal static class UpdateDetails
    {
        /// <summary>Reads the start's summary: one "game/language" per line.</summary>
        public static IEnumerable<(string Game, string Language)> ParseSummary(string summary)
        {
            if (string.IsNullOrWhiteSpace(summary)) yield break;
            foreach (string row in summary.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int slash = row.IndexOf('/');
                if (slash > 0) yield return (row.Substring(0, slash).Trim(), row.Substring(slash + 1).Trim());
            }
        }
    }
}
