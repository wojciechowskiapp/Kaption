using System;
using System.Collections.Generic;
using System.Linq;
using GI_Subtitles.Core.Config;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views.Shell;

/// <summary>
/// The first-visit cards this player is done with. No key means Kaption was set up before the cards existed: that
/// player knows Characters already and can still get the one about lessons.
/// </summary>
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

    /// <summary>A first setup has just finished. A list from an earlier one stays: a card that was closed never comes back.</summary>
    public static void NewPlayer()
    {
        if (!Config.Has(Key)) Config.Set(Key, Array.Empty<string>());
    }
}
