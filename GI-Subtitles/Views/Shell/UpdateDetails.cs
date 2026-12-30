using System;
using System.Collections.Generic;

namespace GI_Subtitles.Views.Shell
{
    // The startup sync summary contains one game/language pair per line.
    internal static class UpdateDetails
    {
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
