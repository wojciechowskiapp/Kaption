using System;

namespace GI_Subtitles.Services.Diagnostics
{
    public enum PcVerdictKind { Fine = 0, MayLag = 1, CannotKeepUp = 2 }

    /// <summary>Why the PC check says what it says. The Start line and its advice are chosen by this.</summary>
    public enum PcReason
    {
        None = 0,
        /// <summary>Reads are slow and memory is not the visible cause.</summary>
        ReadingSlow,
        /// <summary>Many reads hit the live-frame limit.</summary>
        Timeouts,
        /// <summary>Reads are slow while Windows has little memory left.</summary>
        MemoryShort,
        /// <summary>Reads timed out even on the processor with the compatibility model.</summary>
        RecoveryExhausted,
        /// <summary>Before any measurement: under about 8 GB of memory.</summary>
        SmallMemory,
        /// <summary>Before any measurement: four or fewer logical cores and no graphics card the reader can use.</summary>
        FewCoresNoGpu,
    }

    public readonly record struct PcVerdict(PcVerdictKind Kind, PcReason Reason)
    {
        public static readonly PcVerdict Fine = new(PcVerdictKind.Fine, PcReason.None);
    }

    /// <summary>
    /// Pure rules of the PC check. Thresholds come from replaying six Genshin scenes with slower reads (benchmark
    /// OcrCostScale, 2026-12-21): a 42 ms median read painted 74 lines, 423 ms 54, 845 ms 44, 1.7 s 31, 3.4 s 20. Under
    /// about 0.8 s nothing is said; from 1.5 s a player misses over half the lines.
    /// </summary>
    public static class PcVerdicts
    {
        /// <summary>Median read from which some lines come late (845 ms painted 44 of 74 lines).</summary>
        public const double MayLagMedianMs = 800;

        /// <summary>Median read from which a player misses over half the lines (1.7 s painted 31 of 74).</summary>
        public const double CannotKeepUpMedianMs = 1500;

        /// <summary>Reads judged at once.</summary>
        public const int WindowReads = 40;

        /// <summary>
        /// Slowness is told only when every judgement over two full windows in a row said so (about two minutes at
        /// 1.5 s a read): a loading screen at the start of a run is slow on every PC and is shorter than that.
        /// </summary>
        public const int SustainedReads = 2 * WindowReads;

        /// <summary>A session is remembered as slow when at least this share of its judgements said so.</summary>
        public const double SessionShare = 0.5;

        /// <summary>No verdict on fewer reads of the current reader: a short session or a loading screen says nothing.</summary>
        public const int MinReads = 20;

        /// <summary>The first reads of a new reader build its shapes and are slow on every PC.</summary>
        public const int WarmUpReads = 3;

        /// <summary>A quarter of the window timing out: the reader stalls more than it reads.</summary>
        public const double TimeoutShare = 0.25;

        /// <summary>Under this much free memory while reads are slow, memory is the reason to name.</summary>
        public const ulong ShortFreeMemoryBytes = 1024UL * 1024 * 1024;

        /// <summary>A nominal 8 GB PC reports about 7.8 GB; 12 GB and up pass.</summary>
        public const ulong SmallMemoryBytes = 8704UL * 1024 * 1024;

        /// <summary>Four or fewer logical cores read slowly on the processor alone.</summary>
        public const int FewCores = 4;

        /// <summary>The verdict on a reader's newest reads, or null while there are too few to judge.</summary>
        public static PcVerdict? FromReads(ReadSummary recent, Func<ulong?> freeMemoryBytes)
        {
            if (recent.Reads < MinReads) return null;
            PcVerdictKind kind;
            bool timeouts = recent.Timeouts >= recent.Reads * TimeoutShare;
            if (timeouts || recent.MedianMs >= CannotKeepUpMedianMs) kind = PcVerdictKind.CannotKeepUp;
            else if (recent.MedianMs >= MayLagMedianMs) kind = PcVerdictKind.MayLag;
            else return PcVerdict.Fine;

            // A quarter of reads can time out while the median is still fast. Sample RAM on either kind of stall.
            PcReason reason = freeMemoryBytes() is { } free && free < ShortFreeMemoryBytes ? PcReason.MemoryShort
                : timeouts ? PcReason.Timeouts
                : PcReason.ReadingSlow;
            return new PcVerdict(kind, reason);
        }

        /// <summary>
        /// What a session is remembered as when it did not end slow (<see cref="PcCheck.EndSession"/> keeps that one): the
        /// share of its judgements, not its worst window, so a slow start followed by an hour of fast reads is Fine. Slow needs as many reads as the tray does, so a session that was only a
        /// loading screen keeps the older verdict. Null when there is nothing to remember.
        /// </summary>
        public static PcVerdict? FromSession(int reads, int judged, int slow, int lagging, PcReason slowReason, PcReason lagReason)
        {
            if (judged <= 0) return null;
            PcVerdict v = slow >= judged * SessionShare ? new PcVerdict(PcVerdictKind.CannotKeepUp, slowReason)
                : lagging >= judged * SessionShare ? new PcVerdict(PcVerdictKind.MayLag, lagReason)
                : PcVerdict.Fine;
            return v.Kind != PcVerdictKind.Fine && reads < SustainedReads ? null : v;
        }

        /// <summary>A mild hint from the specs alone, for a PC that has not been measured yet.</summary>
        public static PcVerdict FromSpecs(ulong totalMemoryBytes, int logicalCores, bool usableGpu)
        {
            if (totalMemoryBytes > 0 && totalMemoryBytes < SmallMemoryBytes) return new PcVerdict(PcVerdictKind.MayLag, PcReason.SmallMemory);
            if (logicalCores > 0 && logicalCores <= FewCores && !usableGpu) return new PcVerdict(PcVerdictKind.MayLag, PcReason.FewCoresNoGpu);
            return PcVerdict.Fine;
        }

    }

    /// <summary>Where the reader runs and what the player can change about it, for choosing advice that is true.</summary>
    public readonly record struct PcReaderState(bool OnGpu, bool UsableGpu, bool GpuSwitchedOff, bool GpuQuarantined);

    /// <summary>The Start line's text: a string key and its English fallback, chosen by reason and the reader's state.</summary>
    public static class PcAdvice
    {
        public static (string Key, string Fallback) LineFor(PcReason reason, PcReaderState state) => reason switch
        {
            PcReason.MemoryShort => ("PcCheck_Line_MemoryShort",
                "Your PC ran low on memory while you played, so subtitles came late. Closing the browser and other heavy programs helps."),
            PcReason.RecoveryExhausted or PcReason.Timeouts => ("PcCheck_Line_CannotKeepUp",
                "Subtitles couldn't keep up on this PC. Close the browser and other heavy programs, lower the game's graphics a little, then start subtitles again."),
            PcReason.ReadingSlow when state.OnGpu => ("PcCheck_Line_SlowOnGpu",
                "Reading the game's text was slow, so some lines came late. Lowering the game's graphics a little leaves more room for Kaption."),
            PcReason.ReadingSlow when state.UsableGpu && state.GpuSwitchedOff && !state.GpuQuarantined => ("PcCheck_Line_SlowGpuOff",
                "Reading the game's text was slow on the processor. Tick “Use GPU acceleration” under Help › Advanced to let the graphics card do it."),
            PcReason.ReadingSlow => ("PcCheck_Line_SlowOnCpu",
                "Reading the game's text was slow, so some lines came late. Closing other heavy programs and lowering the game's graphics a little helps."),
            PcReason.SmallMemory => ("PcCheck_Line_SmallMemory",
                "This PC has 8 GB of memory or less, so subtitles may come late while a game runs. Closing the browser helps."),
            PcReason.FewCoresNoGpu => ("PcCheck_Line_FewCores",
                "This PC has few processor cores and no graphics card Kaption can use, so subtitles may come late."),
            _ => (null, null),
        };
    }
}
