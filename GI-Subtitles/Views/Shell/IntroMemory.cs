using System;
using System.Collections.Generic;
using System.Linq;
using GI_Subtitles.Core.Config;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views.Shell;

// Missing state means an existing player who already knows Characters
// but can still receive the lesson introduction.
internal static class IntroMemory
{
    public const string Key = "Ui.IntrosSeen";
    public const string Learn = "Learn", Characters = "Characters", LessonBadge = "LessonBadge";

    private static IReadOnlyList<string> Load() => Config.Get<string[]>(Key, null) ?? [Characters];

    public static bool Seen(string id) => Load().Contains(id, StringComparer.Ordinal);

    public static void Add(string id, string why)
    {
        if (Seen(id)) return;
        Config.Set(Key, Load().Append(id).ToArray());
        Logger.Log.Info($"Intro {id}: {why}.");
    }

    // Repeating setup must not restore dismissed introductions.
    public static void NewPlayer()
    {
        if (!Config.Has(Key)) Config.Set(Key, Array.Empty<string>());
    }
}
