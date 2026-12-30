// Scrub every text file and exclude screenshots and player names. List any new content in Logs_ReportProblem_Contents.
// Save locally before upload so players can share the file manually when the network or licence fails.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Core.Logging;
using GI_Subtitles.Core.Monitors;
using GI_Subtitles.Services.Data;

namespace GI_Subtitles.Services.Diagnostics
{
    public sealed class DiagnosticBundleResult
    {
        public string FilePath { get; set; }
        public string SupportId { get; set; }
        public long SizeBytes { get; set; }
        public List<string> Notes { get; } = new List<string>();
    }

    public static partial class DiagnosticBundle
    {
        // Bump when the archive layout changes.
        private const int BundleFormatVersion = 3;

        // Keep the tail of large logs because it contains the most recent failure.
        private const long MaxSingleFileBytes = 4L * 1024 * 1024;

        /// <summary>The dialogue history the player may add: the last two days of it.</summary>
        private const int DialogueLogDays = 2;

        private static readonly Dictionary<string, Func<string>> StateProviders =
            new Dictionary<string, Func<string>>(StringComparer.OrdinalIgnoreCase);

        private static readonly object ProvidersGate = new object();

        public static void RegisterStateProvider(string label, Func<string> provider)
        {
            if (string.IsNullOrWhiteSpace(label) || provider == null) return;
            lock (ProvidersGate) StateProviders[label] = provider;
        }

        // Isolate test logs and output from the player's profile.
        public static string RootOverride { get; set; }

        private static string DataRoot => RootOverride ?? GameDataPaths.Root;

        private const int KeptBundles = 5;
        public static string OutputDirectory => Path.Combine(DataRoot, "diagnostics");

        // Build off the UI thread. Dialogue consent applies only to this archive.
        public static Task<DiagnosticBundleResult> CreateAsync(
            string userNote, bool includeDialogue = false, CancellationToken ct = default)
        {
            return Task.Run(() => Create(userNote, includeDialogue, ct), ct);
        }

        // A player may keep a renamed or hand-made archive in the same folder.
        [GeneratedRegex(@"^Kaption-diagnostics-\d{8}-\d{4}-KAP-[0-9A-F]{4}-[0-9A-F]{4}\.zip$", RegexOptions.CultureInvariant)]
        private static partial Regex OwnName();

        private static DiagnosticBundleResult Create(string userNote, bool includeDialogue, CancellationToken ct)
        {
            var result = new DiagnosticBundleResult { SupportId = NewSupportId() };

            string staging = Path.Combine(
                Path.GetTempPath(), "kaption-diag-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(staging);

            try
            {
                CollectAll(staging, userNote, includeDialogue, result, ct);
                MaskPlayerName(staging); // not a collector: a file it could not check is never packed

                Directory.CreateDirectory(OutputDirectory);
                string zipPath = Path.Combine(
                    OutputDirectory,
                    string.Format(CultureInfo.InvariantCulture, "Kaption-diagnostics-{0}-{1}.zip",
                        DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture),
                        result.SupportId));

                if (File.Exists(zipPath)) File.Delete(zipPath);
                ZipFile.CreateFromDirectory(staging, zipPath, CompressionLevel.Optimal, false);

                try
                {
                    foreach (var old in new DirectoryInfo(OutputDirectory).GetFiles("Kaption-diagnostics-*.zip")
                        .Where(file => file.FullName != zipPath && OwnName().IsMatch(file.Name)).OrderByDescending(file => file.LastWriteTimeUtc).Skip(KeptBundles - 1))
                        try { old.Delete(); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // open in another program: next time
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

                result.FilePath = zipPath;
                result.SizeBytes = new FileInfo(zipPath).Length;
                Logger.Log.Info(
                    $"Diagnostics: bundle {result.SupportId} written to {zipPath} ({result.SizeBytes / 1024} KB).");
                return result;
            }
            finally
            {
                TryDeleteDirectory(staging);
            }
        }

        private static void CollectAll(
            string staging, string userNote, bool includeDialogue, DiagnosticBundleResult result, CancellationToken ct)
        {
            Collect(result, "manifest", () => WriteText(
                Path.Combine(staging, "manifest.txt"), BuildManifest(result, includeDialogue)));

            Collect(result, "note", () => WriteText(
                Path.Combine(staging, "user-note.txt"),
                string.IsNullOrWhiteSpace(userNote) ? "(the user did not describe the problem)" : userNote));

            Collect(result, "environment", () => WriteText(
                Path.Combine(staging, "environment.txt"), BuildEnvironment()));

            Collect(result, "state", () => WriteText(
                Path.Combine(staging, "state.txt"), BuildRuntimeState()));

            // The lines Kaption could not translate are game dialogue: only when the player added it.
            Collect(result, "report", () => WriteText(
                Path.Combine(staging, ReportFile), PlayerReport.Build(includeDialogue ? ReportFor.Note : ReportFor.Run)));

            Collect(result, "debug-history", () => WriteText(
                Path.Combine(staging, "logs", "debug-recent.log"), BuildRingBufferDump(includeDialogue)));

            ct.ThrowIfCancellationRequested();

            Collect(result, "config", () => CopyConfigFiles(staging, result));
            Collect(result, "logs", () => CopyLogFiles(staging, includeDialogue, result, ct));
        }

        private static void Collect(DiagnosticBundleResult result, string label, Action work)
        {
            try
            {
                work();
            }
            catch (Exception ex)
            {
                // One failed probe must not cost us the whole bundle.
                result.Notes.Add($"{label}: failed ({ex.GetType().Name}: {ex.Message})");
                Logger.Log.Warn($"Diagnostics: collector '{label}' failed.", ex);
            }
        }

        private static string BuildManifest(DiagnosticBundleResult result, bool includeDialogue)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Kaption diagnostic bundle");
            sb.AppendLine("=========================");
            sb.AppendLine($"Bundle format   : {BundleFormatVersion}");
            sb.AppendLine($"Support ID      : {result.SupportId}");
            sb.AppendLine($"Created (local) : {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
            sb.AppendLine($"Created (UTC)   : {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"App version     : {AppVersion()}");
            sb.AppendLine($"Detailed logging: {(Logger.IsDetailedLoggingEnabled() ? "on" : "off")}");
            sb.AppendLine($"Verbose OCR dump: {Config.Get("Debug", false)}");
            sb.AppendLine();
            sb.AppendLine("Personal data has been removed: Windows usernames, session tokens,");
            sb.AppendLine("secret-shaped config values, email local parts and the player's name");
            sb.AppendLine("in the game are masked.");
            sb.AppendLine(includeDialogue
                ? "Game dialogue: included, the player ticked it for this file."
                : "Game dialogue: left out of every file here.");
            return sb.ToString();
        }

        private static string BuildEnvironment()
        {
            var sb = new StringBuilder();
            sb.AppendLine("Environment");
            sb.AppendLine("===========");
            sb.AppendLine($"OS              : {Environment.OSVersion} (64-bit OS: {Environment.Is64BitOperatingSystem})");
            sb.AppendLine($"Runtime         : {Environment.Version}");
            sb.AppendLine($"Processors      : {Environment.ProcessorCount}");
            sb.AppendLine($"System locale   : {CultureInfo.CurrentCulture.Name}");
            sb.AppendLine($"UI locale       : {CultureInfo.CurrentUICulture.Name}");
            sb.AppendLine($"Working set     : {Environment.WorkingSet / (1024 * 1024)} MB");
            sb.AppendLine($"Process 64-bit  : {Environment.Is64BitProcess}");
            sb.AppendLine();

            sb.AppendLine("Displays");
            sb.AppendLine("--------");
            try
            {
                foreach (var screen in Screen.AllScreens)
                {
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "  {0}{1}: bounds {2}x{3} at ({4},{5}), working area {6}x{7}",
                        screen.DeviceName,
                        screen.Primary ? " [primary]" : "",
                        screen.Bounds.Width, screen.Bounds.Height,
                        screen.Bounds.X, screen.Bounds.Y,
                        screen.WorkingArea.Width, screen.WorkingArea.Height));
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine($"  (unavailable: {ex.Message})");
            }

            return sb.ToString();
        }

        private static string BuildRuntimeState()
        {
            var sb = new StringBuilder();
            sb.AppendLine("Runtime state");
            sb.AppendLine("=============");

            KeyValuePair<string, Func<string>>[] providers;
            lock (ProvidersGate) providers = StateProviders.ToArray();

            if (providers.Length == 0)
            {
                sb.AppendLine("(no subsystem reported state — the app may not have finished starting)");
            }

            foreach (var provider in providers.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                string value;
                try { value = provider.Value() ?? "(null)"; }
                catch (Exception ex) { value = $"(failed: {ex.Message})"; }
                sb.AppendLine($"{provider.Key,-24}: {value}");
            }

            return sb.ToString();
        }

        private static string BuildRingBufferDump(bool includeDialogue)
        {
            var all = LogBuffer.Snapshot();
            var entries = includeDialogue ? all : all.Where(e => !DialogueRecords.Holds(e.Message)).ToArray();
            var sb = new StringBuilder();
            sb.AppendLine($"In-memory log history ({entries.Length} entries, {all.Length - entries.Length} with dialogue left out)");
            sb.AppendLine("Includes DEBUG records, which are not written to app.log.");
            sb.AppendLine(new string('-', 60));

            foreach (var entry in entries)
            {
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "{0:yyyy-MM-dd HH:mm:ss.fff} [{1,-5}] {2}",
                    entry.Timestamp, entry.Level, entry.Message));
            }
            return sb.ToString();
        }

        private static void CopyConfigFiles(string staging, DiagnosticBundleResult result)
        {
            // Include both configuration sources to diagnose conflicts
            // between app and profile settings.
            string[] sources = ConfigSources();
            bool any = false;
            for (int i = 0; i < sources.Length; i++)
            {
                if (!File.Exists(sources[i])) continue;
                any = true;
                string label = i == 0 ? "Config.appdir.json" : "Config.appdata.json";
                WriteText(Path.Combine(staging, "config", label), ReadTextShared(sources[i], MaxSingleFileBytes));
            }

            if (!any) result.Notes.Add("config: no Config.json found on disk");
        }

        private static void CopyLogFiles(
            string staging, bool includeDialogue, DiagnosticBundleResult result, CancellationToken ct)
        {
            string root = DataRoot;
            var wanted = new List<string>
            {
                Path.Combine(root, "app.log"),
                Path.Combine(root, "app.log.1"),
                Path.Combine(root, "crash.log"),
            };

            if (includeDialogue) wanted.AddRange(RecentDialogueLogs(root));

            int copied = 0;
            foreach (string source in wanted)
            {
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(source)) continue;

                try
                {
                    long size = new FileInfo(source).Length;
                    string text = ReadTextShared(source, MaxSingleFileBytes);
                    if (!includeDialogue && Path.GetFileName(source).StartsWith("app.log", StringComparison.OrdinalIgnoreCase))
                    {
                        text = DialogueRecords.RemoveFrom(text, size > MaxSingleFileBytes, out int left);
                        if (left > 0) text = $"[left out: {left} records with game dialogue]" + Environment.NewLine + text;
                    }
                    if (size > MaxSingleFileBytes)
                    {
                        // Mark gaps introduced by truncation.
                        text = $"[trimmed: kept the last {MaxSingleFileBytes / 1024} KB of {size / 1024} KB]"
                               + Environment.NewLine + text;
                        result.Notes.Add(
                            $"logs: {Path.GetFileName(source)} trimmed from {size / 1024} KB");
                    }
                    WriteText(Path.Combine(staging, "logs", Path.GetFileName(source)), text);
                    copied++;
                }
                catch (Exception ex)
                {
                    // Rotation can delete a file between the check and the read.
                    result.Notes.Add($"logs: skipped {Path.GetFileName(source)} ({ex.Message})");
                }
            }

            if (copied == 0)
            {
                // Record a fresh install with no logs so an empty folder
                // is not mistaken for a collection failure.
                result.Notes.Add("logs: no log files found on disk");
                WriteText(Path.Combine(staging, "logs", "README.txt"),
                    "No log files were present when this bundle was built.");
            }
        }

        private static IEnumerable<string> RecentDialogueLogs(string root)
        {
            string dir = Path.Combine(root, "logs");
            if (!Directory.Exists(dir)) yield break;

            var recent = Directory.GetFiles(dir, "dialogue_*.txt")
                .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                .Take(DialogueLogDays);

            foreach (string file in recent) yield return file;
        }

        private static string[] ConfigSources() => new[]
        {
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory ?? ".", "Config.json"),
            Path.Combine(DataRoot, "Config.json"),
        };

        [GeneratedRegex(@"(?<key>""PlayerName""\s*:\s*)(?<value>""(?:\\.|[^""\\])*"")", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex PlayerNameSetting();

        // Always mask the name setting. Elsewhere match names of at least two
        // characters to avoid removing individual letters.
        private static void MaskPlayerName(string staging)
        {
            Regex word = PlayerNamePattern(PlayerNames());

            foreach (string file in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
            {
                // Every text in it lost the name before it was written; a name such as "True" would break the JSON here.
                if (Path.GetFileName(file) == ReportFile) continue;
                string text = File.ReadAllText(file, Encoding.UTF8);
                string masked = PlayerNameSetting().Replace(text, "${key}\"" + PlayerMarker + "\"");
                if (word != null) masked = word.Replace(masked, PlayerMarker);
                if (!string.Equals(text, masked, StringComparison.Ordinal)) File.WriteAllText(file, masked, Encoding.UTF8);
            }
        }

        internal const string PlayerMarker = "<player>";
        private const string ReportFile = "report.json";

        // Check every included settings file for character names.
        internal static string[] PlayerNames()
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Config.Get("PlayerName", "") ?? "" };
            foreach (string source in ConfigSources())
            {
                if (!File.Exists(source)) continue;
                foreach (Match saved in PlayerNameSetting().Matches(ReadTextShared(source, MaxSingleFileBytes)))
                    try { names.Add(JsonSerializer.Deserialize<string>(saved.Groups["value"].Value)); }
                    catch (JsonException) { /* the setting's own rule still masks it */ }
            }
            return names.ToArray();
        }

        internal static Regex PlayerNamePattern(params string[] names)
        {
            string[] words = names.Select(n => (n ?? "").Trim()).Where(n => n.Length > 1).OrderByDescending(n => n.Length).ToArray();
            // CJK names need no word boundaries. Also mask names next
            // to CJK text, such as Alex in Alexさん.
            const string InWord = @"[\p{L}\p{N}-[\u2E80-\uFFEF]]";
            return words.Length == 0 ? null : new Regex(
                string.Join("|", words.Select(n => n.Any(c => c >= '\u2E80')
                    ? Regex.Escape(n)
                    : $"(?<!{InWord}){Regex.Escape(n)}(?!{InWord})")),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        // Allow concurrent log writes while reading the most recent bytes.
        private static string ReadTextShared(string path, long maxBytes)
        {
            using (var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length > maxBytes)
                {
                    stream.Seek(-maxBytes, SeekOrigin.End);
                }
                using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                {
                    return reader.ReadToEnd();
                }
            }
        }

        private static void WriteText(string path, string content)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, LogRedactor.Scrub(content) ?? string.Empty, Encoding.UTF8);
        }

        // Generate an easy-to-dictate ID locally so a failed upload still has a reference.
        private static string NewSupportId()
        {
            string hex = Guid.NewGuid().ToString("N").Substring(0, 8).ToUpperInvariant();
            return $"KAP-{hex.Substring(0, 4)}-{hex.Substring(4, 4)}";
        }

        private static string AppVersion()
        {
            try { return Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown"; }
            catch { return "unknown"; }
        }

        private static void TryDeleteDirectory(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); }
            catch (Exception ex) { Logger.Log.Warn($"Diagnostics: could not clean staging dir {path}: {ex.Message}"); }
        }
    }
}
