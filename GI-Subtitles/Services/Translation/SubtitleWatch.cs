using System;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Common;

namespace GI_Subtitles.Services.Translation;

/// <summary>
/// When a running Kaption looks for new subtitles: every few hours, sooner after a pass that could not ask everything, and
/// never while the player reads (a download, a build or a swap then could be noticed). Runs on the caller's context.
/// </summary>
/// <param name="reading">Subtitles are on right now.</param>
/// <param name="pass">One look, forced after a failure; false when something did not answer.</param>
internal sealed class SubtitleWatch(Func<bool> reading, Func<bool, CancellationToken, Task<bool>> pass)
{
    public const string IntervalMinutesKey = "SubtitleCheck.IntervalMinutes";

    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(Math.Clamp(Core.Config.Config.Get(IntervalMinutesKey, 180), 30, 1440));
    /// <summary>After the 1st, 2nd and later failures in a row; then the usual interval again.</summary>
    public TimeSpan[] Retry { get; init; } = [TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30)];
    /// <summary>How often it looks whether reading has stopped.</summary>
    public TimeSpan ReadingPoll { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The connection is announced before names resolve.</summary>
    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(4);

    private TaskCompletionSource _wake = new();
    private int _failures;

    /// <summary>The connection is back: a failed pass does not wait out its time.</summary>
    public void BackOnline()
    {
        if (_failures > 0) _wake.TrySetResult();
    }

    /// <summary>Returns once the player has stopped reading.</summary>
    public async Task ReadingStopsAsync(CancellationToken ct)
    {
        while (reading()) await Task.Delay(ReadingPoll, ct);
    }

    /// <param name="startComplete">Whether the start's own look got every answer.</param>
    public async Task RunAsync(bool startComplete, CancellationToken ct)
    {
        _failures = startComplete ? 0 : 1;
        while (true)
        {
            _wake = new TaskCompletionSource();
            await Task.WhenAny(Task.Delay(_failures > 0 && _failures <= Retry.Length ? Retry[_failures - 1] : Interval, ct), _wake.Task);
            if (_wake.Task.IsCompleted) await Task.Delay(Settle, ct);
            await ReadingStopsAsync(ct);
            ct.ThrowIfCancellationRequested();
            bool complete = false;
            try { complete = await pass(_failures > 0, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                Logger.Log.Warn($"Subtitle check failed, the next one tries again: {ex.Message}");
            }
            _failures = complete ? 0 : _failures + 1;
        }
    }
}
