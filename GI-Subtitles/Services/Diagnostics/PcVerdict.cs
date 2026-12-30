using System;

namespace GI_Subtitles.Services.Diagnostics
{
    public enum PcVerdictKind { Fine = 0, MayLag = 1, CannotKeepUp = 2 }

    public enum PcReason
    {
        None = 0,
        ReadingSlow,
        Timeouts,
        MemoryShort,
        /// <summary>Reads timed out even on the processor with the compatibility model.</summary>
        RecoveryExhausted,
        SmallMemory,
        FewCoresNoGpu,
    }

    public readonly record struct PcVerdict(PcVerdictKind Kind, PcReason Reason)
    {
        public static readonly PcVerdict Fine = new(PcVerdictKind.Fine, PcReason.None);
    }

    // Six Genshin scenes yielded 74, 54, 44, 31 and 20 lines at median reads of 42, 423, 845, 1,700 and 3,400 ms.
    // Warn near 0.8 s. By 1.5 s players can miss over half the lines.
    public static class PcVerdicts
    {
        public const double MayLagMedianMs = 800;

        public const double CannotKeepUpMedianMs = 1500;

        public const int WindowReads = 40;

        // Require two slow windows (about two minutes at 1.5 s per read) to ignore loading screens.
        public const int SustainedReads = 2 * WindowReads;

        public const double SessionShare = 0.5;

        /// <summary>No verdict on fewer reads of the current reader: a short session or a loading screen says nothing.</summary>
        public const int MinReads = 20;

        /// <summary>The first reads of a new reader build its shapes and are slow on every PC.</summary>
        public const int WarmUpReads = 3;

        public const double TimeoutShare = 0.25;

        public const ulong ShortFreeMemoryBytes = 1024UL * 1024 * 1024;

        /// <summary>A nominal 8 GB PC reports about 7.8 GB; 12 GB and up pass.</summary>
        public const ulong SmallMemoryBytes = 8704UL * 1024 * 1024;

        /// <summary>Four or fewer logical cores read slowly on the processor alone.</summary>
        public const int FewCores = 4;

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

        // Judge the share of slow windows so a brief slow start cannot outweigh an hour of fast reads.
        // Keep the prior verdict if the session was too short to judge.
        public static PcVerdict? FromSession(int reads, int judged, int slow, int lagging, PcReason slowReason, PcReason lagReason)
        {
            if (judged <= 0) return null;
            PcVerdict v = slow >= judged * SessionShare ? new PcVerdict(PcVerdictKind.CannotKeepUp, slowReason)
                : lagging >= judged * SessionShare ? new PcVerdict(PcVerdictKind.MayLag, lagReason)
                : PcVerdict.Fine;
            return v.Kind != PcVerdictKind.Fine && reads < SustainedReads ? null : v;
        }

        public static PcVerdict FromSpecs(ulong totalMemoryBytes, int logicalCores, bool usableGpu)
        {
            if (totalMemoryBytes > 0 && totalMemoryBytes < SmallMemoryBytes) return new PcVerdict(PcVerdictKind.MayLag, PcReason.SmallMemory);
            if (logicalCores > 0 && logicalCores <= FewCores && !usableGpu) return new PcVerdict(PcVerdictKind.MayLag, PcReason.FewCoresNoGpu);
            return PcVerdict.Fine;
        }

    }

    public readonly record struct PcReaderState(bool OnGpu, bool UsableGpu, bool GpuSwitchedOff, bool GpuQuarantined);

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
