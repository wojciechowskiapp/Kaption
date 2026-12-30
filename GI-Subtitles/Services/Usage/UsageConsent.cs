using System;
using GI_Subtitles.Core.Settings;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Usage;

/// <summary>
/// The one owner of "Send usage counts": off until the player switches it on, on its own (crash reports, chat statistics
/// and Learn have their own switches). Setup, the privacy question and Help › Privacy all answer here. Asked once: an
/// answer or a closed question is never asked again. One exception: a new player who left it off in the first setup had
/// not seen Kaption work yet, so Start asks once more after a good session (Services/Notices/AfterPlay.cs).
/// </summary>
public sealed class UsageConsent
{
    public const string EnabledKey = "SendUsageCounts";
    public const string AskedKey = "SendUsageCountsAsked";
    public const string AskAfterPlayKey = "SendUsageCountsAskAfterPlay";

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

    public bool QuestionOwed => !Enabled && !_store.Get(AskedKey, false);

    /// <summary>The one more question is still open. Any answer after the first setup ends it.</summary>
    public bool MayAskAgain => !Enabled && _store.Get(AskAfterPlayKey, false);

    /// <summary>The answer changed, or the question is closed.</summary>
    public event Action Changed;

    /// <summary>
    /// A setup step with the box. Its first answer in the first setup, when that is no, may be asked about once more. Going
    /// back and changing it, or running the setup again, is the player's last word.
    /// </summary>
    public void AnswerInSetup(bool send, bool firstRun)
    {
        bool first = firstRun && QuestionOwed;
        if (first || send != Enabled) Answer(send, "setup");
        else if (!firstRun) QuestionClosed(); // left as it was: they have seen it, so nobody asks again
        if (first && !send) _store.Set(AskAfterPlayKey, true);
    }

    /// <summary>The player's answer, from any door. Takes effect at once; off also deletes what was waiting.</summary>
    public void Answer(bool send, string where)
    {
        _store.Set(EnabledKey, send);
        _store.Set(AskedKey, true);
        ForgetToAskAgain();
        _counters().Switch(send);
        Logger.Log.Info($"Usage counts {(send ? "on" : "off")} ({where}).");
        Changed?.Invoke();
    }

    /// <summary>The question was closed without an answer: it stays off and is not asked again.</summary>
    public void QuestionClosed()
    {
        _store.Set(AskedKey, true);
        ForgetToAskAgain();
        Changed?.Invoke();
    }

    private void ForgetToAskAgain()
    {
        if (_store.Get(AskAfterPlayKey, false)) _store.Set(AskAfterPlayKey, false);
    }
}
