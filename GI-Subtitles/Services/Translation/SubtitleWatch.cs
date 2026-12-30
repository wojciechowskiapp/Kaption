using System;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Common;

namespace GI_Subtitles.Services.Translation;

// Run on the caller's context.
// Wait until reading stops so players never feel a download or matcher swap.
internal sealed class SubtitleWatch(Func<bool> reading, Func<bool, CancellationToken, Task<bool>> pass)
{
    public const string IntervalMinutesKey = "SubtitleCheck.IntervalMinutes";

    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(Math.Clamp(Core.Config.Config.Get(IntervalMinutesKey, 180), 30, 1440));
    /// <summary>After repeated failures return to the normal interval.</summary>
    public TimeSpan[] Retry { get; init; } = [TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30)];
    public TimeSpan ReadingPoll { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The connection is announced before names resolve.</summary>
    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(4);

    private TaskCompletionSource _wake = new();
    private int _failures;

    /// <summary>A restored connection can end the retry delay early.</summary>
    public void BackOnline()
    {
        if (_failures > 0) _wake.TrySetResult();
    }

    public async Task ReadingStopsAsync(CancellationToken ct)
    {
        while (reading()) await Task.Delay(ReadingPoll, ct);
    }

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
