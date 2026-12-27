using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using GI_Subtitles.Services.Community;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Views.Shell;

/// <summary>One local recommendation. Only public course codes can reach the browser.</summary>
internal sealed class LearnPlan
{
    internal const string TrackKey = "Learn.Track", MinutesKey = "Learn.Minutes";
    // Keep a short break in the same session. A later visit without new
    // dialogue should start with the game's general lesson again.
    private static readonly TimeSpan RecentSession = TimeSpan.FromHours(2);
    internal string Track { get; }
    internal string Topic { get; }
    internal int Minutes { get; }

    internal static string Preference(string track) => track switch
    {
        "archive" or "technology" or "math" or "business" or "daily" or "stories" or "practice"
            or "genshin" or "starrail" or "wuwa" or "zzz" or "endfield" => track,
        _ => "auto"
    };

    internal static int Duration(int minutes) => minutes is 30 or 40 ? minutes : 20;

    internal LearnPlan(string track, int minutes, string game, IReadOnlyList<ShownLine> lines, DateTime utcNow)
    {
        Minutes = Duration(minutes);
        Track = Preference(track);
        Topic = "general";
        if (Track != "auto") return;
        var current = GameRegistry.Current.Find(game);
        Track = current?.Id is "genshin" or "starrail" or "wuwa" or "zzz" or "endfield" ? current.Id : "archive";
        if (Track == "archive" || lines == null) return;

        // The fix-line ring is already in RAM, oldest first. Count at most one
        // vote per line and use recency to break ties. Never keep any line.
        var votes = new Dictionary<string, int>();
        int best = 0;
        bool talked = false;
        foreach (var line in lines)
        {
            if (line.IsEmpty || GameRegistry.Current.Find(line.Game)?.Id != Track || line.At > utcNow ||
                utcNow - line.At > RecentSession) continue;
            string topic = Classify(line.EnKey);
            if (topic == null) continue;
            // A "please" is in almost every scene, so it says something only when nothing else does.
            if (topic == "dialogue")
            {
                talked = true;
                continue;
            }
            int score = votes[topic] = votes.GetValueOrDefault(topic) + 1;
            if (score < best) continue;
            best = score;
            Topic = topic;
        }
        if (best == 0 && talked) Topic = "dialogue";
    }

    private static string Classify(string packKey)
    {
        bool conversation = false;
        foreach (Match word in Regex.Matches(packKey, "[A-Za-z]+"))
        {
            switch (word.Value.ToLowerInvariant())
            {
                case "map" or "route" or "path" or "journey" or "travel" or "explore" or "destination" or "waypoint":
                    return "exploration";
                case "fight" or "attack" or "enemy" or "enemies" or "defeat" or "battle" or "weapon" or "shield":
                    return "combat";
                case "buy" or "sell" or "merchant" or "trade" or "price" or "discount" or "shop" or "coins":
                    return "trade";
                case "riddle" or "puzzle" or "solve" or "clue" or "clues" or "mechanism" or "pattern":
                    return "puzzles";
                case "hello" or "thanks" or "sorry" or "please" or "listen" or "explain" or "tell" or "ask" or "talk":
                    conversation = true;
                    break;
            }
        }
        return conversation ? "dialogue" : null;
    }

    internal string Url(string language)
    {
        string page = UiLanguage.Normalize(language) == UiLanguage.Polish ? "pl/" : "";
        // Variation is unrelated to the player, device, timing or captured words.
        return FormattableString.Invariant($"https://learn.kaption.one/{page}#study={Track}&minutes={Minutes}&topic={Topic}&pick={Random.Shared.Next(100)}");
    }
}
