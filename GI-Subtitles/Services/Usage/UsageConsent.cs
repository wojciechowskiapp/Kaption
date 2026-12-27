using System;
using GI_Subtitles.Core.Settings;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Usage;

/// <summary>
/// The one owner of "Send usage counts": off until the player switches it on, on its own (crash reports, chat statistics
/// and Learn have their own switches). Setup, the privacy question and Help › Privacy all answer here. Asked once: an
/// answer or a closed question is never asked again.
/// </summary>
public sealed class UsageConsent
{
    public const string EnabledKey = "SendUsageCounts";
    public const string AskedKey = "SendUsageCountsAsked";

    public static UsageConsent Default { get; } = new(ConfigSettingsStore.Instance, () => UsageCounters.Default);

    private readonly ISettingsStore _store;
    private readonly Func<UsageCounters> _counters;

    public UsageConsent(ISettingsStore store, Func<UsageCounters> counters)
    {
        _store = store;
        _counters = counters;
    }

    public static bool IsOn(ISettingsStore store) => store.Get(EnabledKey, false);

    public bool Enabled => IsOn(_store);

    /// <summary>The player has not been asked yet.</summary>
    public bool QuestionOwed => !Enabled && !_store.Get(AskedKey, false);

    /// <summary>The player's answer, from any door. Takes effect at once; off also deletes what was waiting.</summary>
    public void Answer(bool send, string where)
    {
        _store.Set(EnabledKey, send);
        _store.Set(AskedKey, true);
        _counters().Switch(send);
        Logger.Log.Info($"Usage counts {(send ? "on" : "off")} ({where}).");
    }

    /// <summary>The question was closed without an answer: it stays off and is not asked again.</summary>
    public void QuestionClosed() => _store.Set(AskedKey, true);
}
