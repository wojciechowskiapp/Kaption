using System;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Capture;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Diagnostics;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Observability;
using GI_Subtitles.Services.OCR;
using GI_Subtitles.Services.Rendering;
using GI_Subtitles.Services.Startup;
using GI_Subtitles.Services.Usage;
using GI_Subtitles.Views.Shell;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views;

/// <summary>
/// What the overlay's side of the app gives the usage counts (Services/Usage/UsageCounters.cs), all of it nothing while the
/// player has them off: the time and lines of play, the facts of the day, the start's gates.
/// </summary>
public partial class MainWindow
{
    private long _playCountedAt;
    private bool _usageFactsFailed;

    private static void Count(UsageItem item) => UsageCounters.Default.Add(item);

    private void InitUsageCounts() => UsageCounters.Default.SetGame(GameRegistry.Current.Find(Game)?.Id);

    /// <summary>Translation runs, subtitles are shown and the game is in front.</summary>
    private bool PlayingWithSubtitles() =>
        OCRTimer.IsEnabled && ShowText && ClassifyForegroundWindow(GetForegroundWindow()) == ForegroundTarget.Game;

    /// <summary>Once per new line, on the read path: a flag check and an interlocked add.</summary>
    private static void CountLineShown()
    {
        UsageCounters.Default.Add(UsageItems.LinesShown);
        UsageCounters.Default.AddFirstRun(UsageItems.FirstRunLine);
    }

    /// <summary>Every ten seconds, with the subtitle time. Facts are counted once a day whatever the number of ticks.</summary>
    private void CountPlayAndFacts()
    {
        UsageCounters counts = UsageCounters.Default;
        if (!counts.On || _usageFactsFailed) { _playCountedAt = 0; return; }
        try
        {
            long now = Environment.TickCount64;
            if (PlayingWithSubtitles())
            {
                // Same rule as SubtitleUsage: a longer gap was sleep or a frozen window, not play.
                long since = now - _playCountedAt;
                if (_playCountedAt > 0 && since is >= 1_000 and <= 20_000)
                {
                    counts.Add(UsageItems.PlaySeconds, (int)(since / 1000));
                    counts.AddDaily(UsageItems.PlayHour(DateTime.Now));
                }
                _playCountedAt = now;
            }
            else _playCountedAt = 0;

            counts.AddDaily(UsageItems.AppDay);
            counts.AddDaily(UiLanguage.Current == UiLanguage.Polish ? UsageItems.UiPolish : UsageItems.UiEnglish);
            if (PcSnapshot.Current is { } pc)
            {
                counts.AddDaily(UsageItems.PcMemory(pc.TotalMemoryBytes));
                counts.AddDaily(UsageItems.PcCores(pc.LogicalCores));
            }
            if (StartWithWindowsSwitch.Default.IsOn) counts.AddDaily(UsageItems.AutostartOn);
            if (CrashConsent.Default.Enabled) counts.AddDaily(UsageItems.CrashReportsOn);
            if (CaptureVisibility.ShowInRecordings) counts.AddDaily(UsageItems.ShowInRecordingsOn);
            if (Config.Get(OverlayStyle.MarkKey, false)) counts.AddDaily(UsageItems.OverlayMarkOn);
            CountReader(counts);

            if (App.LicenseService?.IsActivated == true) counts.AddFirstRun(UsageItems.FirstRunSignedIn);
            if (data?.IsMatcherReady == true) counts.AddFirstRun(UsageItems.FirstRunPack);
            if (HasConfiguredRegion()) counts.AddFirstRun(UsageItems.FirstRunRegion);
        }
        catch (Exception error)
        {
            _usageFactsFailed = true; // counting is never worth a line every ten seconds
            Logger.Log.Warn($"Usage counts: the facts of the day stopped until the next start ({error.GetType().Name}).");
        }
    }

    private void CountReader(UsageCounters counts)
    {
        if (data == null) return;
        if (data.Engine == SettingsWindow.EngineStatus.Failed && data.LastEngineError is OcrRuntimeUnavailableException)
            counts.AddDaily(UsageItems.ReaderNoRuntime);
        if (data.Engine != SettingsWindow.EngineStatus.Ready) return;
        PcReaderState reader = data.CurrentReaderState();
        counts.AddDaily(reader.OnGpu ? UsageItems.ReaderGpu
            : reader.GpuSwitchedOff || !reader.UsableGpu ? UsageItems.ReaderCpu
            : reader.GpuQuarantined ? UsageItems.ReaderQuarantined
            : UsageItems.ReaderCpuAfterGpu);
    }

    /// <summary>
    /// The eight checks before translation may start, in their order; each says in its own dialog why it stopped the start.
    /// Every start by the player goes through here (.claude/rules/ocr-start-gates.md).
    /// </summary>
    private bool PassStartGates(Action onceRenewed)
    {
        // A game switch waiting for its restart is the same first check, but it says nothing about the sign-in.
        bool switching = GameSwitchPending();
        if (!TryGateOcrStart(onceRenewed)) return switching ? false : Blocked(UsageItems.BlockedLicence);
        if (!TryGateInitialDictionarySync()) return Blocked(UsageItems.BlockedSync);
        if (!TryGateEngineReady()) return Blocked(UsageItems.BlockedEngine);
        if (!TryGateMatcherReady()) return Blocked(UsageItems.BlockedMatcher);
        if (!TryGateRegionConfigured()) return Blocked(UsageItems.BlockedRegion);
        if (!TryGateGameRunning()) return Blocked(UsageItems.BlockedNoGame);
        if (!TryGateFullscreenTip()) return Blocked(UsageItems.BlockedDisplayTip);
        if (!TryGateOverlayNotInRegion()) return Blocked(UsageItems.BlockedOverlay);
        // The first line ends the first run, and it can come before the ten-second look at these three.
        UsageCounters.Default.AddFirstRun(UsageItems.FirstRunSignedIn);
        UsageCounters.Default.AddFirstRun(UsageItems.FirstRunPack);
        UsageCounters.Default.AddFirstRun(UsageItems.FirstRunRegion);
        return true;

        static bool Blocked(UsageItem why)
        {
            Count(why);
            return false;
        }
    }
}
