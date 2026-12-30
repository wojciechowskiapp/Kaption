using System;
using GI_Subtitles.Core.Settings;
using GI_Subtitles.Services.Chat;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Usage;

/// <summary>
/// "Play statistics on my account" is on by default (owner, 2026-12-29), so the player is told first: until its line in
/// the privacy question or its entry in "New in Kaption" was on screen, nothing is counted or sent for the account.
/// The release level What's new remembers cannot say that: a new install starts from it without seeing the card.
/// </summary>
internal sealed class PlayStatsNotice(ISettingsStore store)
{
    internal const string ToldKey = "PlayStats.Told";
    /// <summary>Its What's new entry, whatever release it is filed under.</summary>
    private const string EntryPrefix = "play-stats-";

    internal static PlayStatsNotice Default { get; } = new(ConfigSettingsStore.Instance);

    private bool On => store.Get(PlayerChatClient.TrackUsageKey, true);
    private bool Told => store.Get(ToldKey, false);

    internal bool Allowed => On && Told;

    /// <summary>A player who has it off is told nothing: nothing is sent.</summary>
    internal bool QuestionOwed => On && !Told;

    internal static bool IsEntry(string whatsNewId) => whatsNewId.StartsWith(EntryPrefix, StringComparison.Ordinal);

    internal void Shown(string where)
    {
        if (Told) return;
        store.Set(ToldKey, true);
        Logger.Log.Info($"Play statistics: the player was told ({where}), {(On ? "on" : "off")}.");
    }

    internal void Answer(bool on)
    {
        store.Set(PlayerChatClient.TrackUsageKey, on);
        Shown("privacy question");
    }
}
