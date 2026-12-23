using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using GI_Subtitles.Services.Capture;

namespace GI_Subtitles.Services.Diagnostics
{
    public sealed record GpuFact(string Name, ulong DedicatedMb, bool IsSoftware);

    /// <summary>The reader as it was built: where it runs, which model, how long its warm-up took.</summary>
    public sealed record ReaderFacts(string Provider, string Model, bool OnGpu, long WarmUpMs);

    /// <summary>
    /// What this PC is, read once off the UI thread at start (no WMI: Windows' memory call, CPUID and the DXGI list the
    /// GPU choice already makes). One Info line in app.log, one block in the diagnostic bundle, and the facts a crash
    /// report carries for players who agreed to the current consent text.
    /// </summary>
    public sealed record PcSnapshot(
        ulong TotalMemoryBytes, ulong FreeMemoryBytes, int LogicalCores, string CpuName, X86Level CpuLevel,
        IReadOnlyList<GpuFact> Gpus, string WindowsVersion)
    {
        private static PcSnapshot _current;
        private static ReaderFacts _reader;

        public static PcSnapshot Current => Volatile.Read(ref _current);
        public static ReaderFacts Reader => Volatile.Read(ref _reader);

        public bool HasUsableGpu => Gpus.Any(g => !g.IsSoftware);

        /// <summary>The graphics card a report names: the biggest hardware one.</summary>
        public GpuFact MainGpu => Gpus.Where(g => !g.IsSoftware).OrderByDescending(g => g.DedicatedMb).FirstOrDefault();

        /// <summary>Reads the PC and keeps it as <see cref="Current"/>. Never throws.</summary>
        public static PcSnapshot CaptureCurrent()
        {
            var snapshot = Capture();
            Volatile.Write(ref _current, snapshot);
            return snapshot;
        }

        internal static void SetCurrentForTests(PcSnapshot snapshot, ReaderFacts reader)
        {
            Volatile.Write(ref _current, snapshot);
            Volatile.Write(ref _reader, reader);
        }

        public static void SetReader(ReaderFacts reader) => Volatile.Write(ref _reader, reader);

        public static PcSnapshot Capture()
        {
            MemoryStatus? memory = null;
            try { memory = SystemMemory.Read(); } catch { /* the line says unknown */ }
            string cpu = "";
            X86Level level = X86Level.Unknown;
            try { cpu = CpuBaseline.ReadBrand(); level = CpuBaseline.ReadHardware()?.Level ?? X86Level.Unknown; } catch { }
            var gpus = new List<GpuFact>();
            try
            {
                foreach (GpuAdapterInfo a in DxgiScreenCapture.EnumerateAdapters())
                    gpus.Add(new GpuFact(a.Description ?? "", a.DedicatedMb, a.IsSoftware));
            }
            catch { /* none listed */ }
            return new PcSnapshot(memory?.TotalPhysical ?? 0, memory?.AvailablePhysical ?? 0, Environment.ProcessorCount,
                cpu, level, gpus, Environment.OSVersion.Version.ToString());
        }

        public static string Gb(ulong bytes) => (bytes / (1024.0 * 1024 * 1024)).ToString("0.0", CultureInfo.InvariantCulture);

        /// <summary>One line for app.log.</summary>
        public string Describe()
        {
            var sb = new StringBuilder("PC: ");
            sb.Append(TotalMemoryBytes > 0 ? $"{Gb(TotalMemoryBytes)} GB memory ({Gb(FreeMemoryBytes)} GB free)" : "memory unknown");
            sb.Append($", {LogicalCores} logical cores, ");
            sb.Append(string.IsNullOrWhiteSpace(CpuName) ? "(no CPU name)" : CpuName.Trim());
            sb.Append($" ({CpuBaseline.LevelName(CpuLevel)}); graphics: ");
            sb.Append(Gpus.Count == 0 ? "none listed"
                : string.Join(" · ", Gpus.Select(g => $"{g.Name} ({g.DedicatedMb} MB{(g.IsSoftware ? ", software" : "")})")));
            sb.Append($"; Windows {WindowsVersion}");
            return sb.ToString();
        }

        /// <summary>The diagnostic bundle's block, with the reader when it is known.</summary>
        public string DescribeBlock(ReaderFacts reader, PcVerdict? verdict)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Memory          : {Gb(TotalMemoryBytes)} GB ({Gb(FreeMemoryBytes)} GB free at start)");
            sb.AppendLine($"Logical cores   : {LogicalCores}");
            sb.AppendLine($"Processor       : {(string.IsNullOrWhiteSpace(CpuName) ? "(no name)" : CpuName.Trim())} ({CpuBaseline.LevelName(CpuLevel)})");
            foreach (var g in Gpus)
                sb.AppendLine($"Graphics card   : {g.Name} ({g.DedicatedMb} MB{(g.IsSoftware ? ", software" : "")})");
            if (Gpus.Count == 0) sb.AppendLine("Graphics card   : none listed");
            sb.AppendLine($"Windows         : {WindowsVersion}");
            if (reader != null)
                sb.AppendLine($"Reader          : {reader.Provider} / {reader.Model}, warm-up {reader.WarmUpMs} ms");
            if (verdict is { } v)
                sb.AppendLine($"PC check        : {v.Kind} ({v.Reason})");
            return sb.ToString();
        }
    }
}
