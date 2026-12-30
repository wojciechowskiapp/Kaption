using System;

namespace GI_Subtitles.Services.OCR;

public enum OcrGpuStatus
{
    Ok,
    Quarantined,
    /// <summary>
    /// Unsupported hardware, old drivers or missing DirectML.dll can all prevent startup.
    /// </summary>
    Unavailable,
    /// <summary>
    /// A single failure switches only this session to CPU. Retry DirectML next launch.
    /// </summary>
    RetryNextLaunch,
}

/// <summary>
/// Other workloads can slow kernel compilation.
/// Time a compiled pass to estimate actual frame cost.
/// </summary>
public static class OcrGpuFitness
{
    /// <summary>Includes device initialization and two shape compilations.</summary>
    public static readonly TimeSpan WarmUpBudget = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Beyond this time a compiled detection and recognition pass offers no advantage over CPU.
    /// </summary>
    public static readonly TimeSpan SteadyStateBudget = TimeSpan.FromMilliseconds(250);

    public static bool NeedsSteadyStateProbe(bool usingGpu, TimeSpan warmUp) => usingGpu && warmUp > WarmUpBudget;

    public static bool IsUnfit(TimeSpan warmUp, TimeSpan steadyState) =>
        warmUp > WarmUpBudget && steadyState > SteadyStateBudget;

    /// <summary>Quarantine requires two consecutive strikes on the same build.</summary>
    public static bool QuarantineAfterStrike(int strikesBefore) => strikesBefore >= 1;

    public static OcrGpuStatus Status(bool gpuRequested, bool quarantined, bool engineReady, bool engineUsesGpu,
        bool strikeThisSession = false) =>
        !gpuRequested ? OcrGpuStatus.Ok
        : quarantined ? OcrGpuStatus.Quarantined
        : !engineReady || engineUsesGpu ? OcrGpuStatus.Ok
        : strikeThisSession ? OcrGpuStatus.RetryNextLaunch
        : OcrGpuStatus.Unavailable;
}
