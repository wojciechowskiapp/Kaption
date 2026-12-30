using System;
using System.Collections.Generic;
using System.Linq;
using GI_Subtitles.Core.Config;

namespace GI_Subtitles.Services.OCR
{
    // The graphics card reads a row fast only in a session of its width, and building one holds the reader in the middle of a line.
    // Remember the widths a game's dialogue used, so the next start has them before the first line and loads no others.
    internal static class RowWidths
    {
        // About a minute of dialogue. Less says little about the game.
        internal const int EnoughRows = 100;

        // Rarer widths are a banner or a stray detection, not worth 0.1 to 0.2 GB before anything needs them.
        private const double WorthPreparing = 0.03;

        private static string Key(string game) => "ReaderRowWidths." + game;

        /// <summary>The most used width first. Empty until the game has been read once.</summary>
        internal static IReadOnlyList<int> For(string game) =>
            Config.Get(Key(game), "").Split(',')
                .Select(part => int.TryParse(part, out int width) ? width : 0).Where(width => width > 0).ToList();

        internal static void Learn(string game, IReadOnlyDictionary<int, int> rows)
        {
            int all = rows.Values.Sum();
            if (all < EnoughRows) return;
            string widths = string.Join(",", rows.Where(row => row.Value >= all * WorthPreparing)
                .OrderByDescending(row => row.Value).Select(row => row.Key));
            if (widths != Config.Get(Key(game), "")) Config.Set(Key(game), widths);
        }
    }
}
