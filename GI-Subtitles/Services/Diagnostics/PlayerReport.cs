using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Logging;
using GI_Subtitles.Core.Monitors;
using GI_Subtitles.Core.Settings;

namespace GI_Subtitles.Services.Diagnostics
{
    public enum ReportFor
    {
        // Automatic reports require consent and exclude game text.
        Run,
        // A player-submitted note can include untranslated lines as disclosed beside Send.
        Note,
    }

    // The server stores this JSON as supplied. Scrub every text field and remove the player's name.
    // List failed sections in "failed" so one bad provider cannot prevent the rest of the report.
    public static class PlayerReport
    {
        public const int FormatVersion = 1;

        /// <summary>The server refuses a report over 16,384 characters.</summary>
        public const int MaxChars = 16_000;

        private const int MaxProblems = 15, TextLength = 400;

        // Allow only selected settings. The full file contains names, UIDs and tokens.
        internal static readonly string[] SettingKeys =
        {
            "Input", "Output", "UILang", "Size", "FontFamily", "SubtitleBgOpacity", "MaxOverlayWidth", "MaxOverlayHeight", "AutoShrinkText",
            "Pad", "Overlay.OnDialogue", "UiRefreshInterval", "OcrInterval", "StabilityWindow", "StableFramesChain", "StableFramesDefault", "ForceOcrAfterSeconds",
            "ShowInRecordings", "UseGpuOcr", "OcrModelProfile", "OcrWeightedDistance", "UseSymSpell",
            "PredictivePreDisplay", "AutoStartTranslation", "AutoStartRequireFocus", "AutoSwitchGame",
            "FullscreenTipAcknowledged", "DevSkipGameGate", "Debug", "LogLevel", "Ui.AdvancedMode", "Notices.MaxPerDay",
        };

        private static readonly object Gate = new();
        private static readonly List<(string Name, Func<ReportFor, JsonNode> Provider)> Sections = new()
        {
            ("app", _ => App()),
            ("pc", _ => Pc()),
            ("game", _ => null),       // MainWindow fills these four (MainWindow.PlayerReport.cs)
            ("reader", _ => null),
            ("reading", _ => Reading()),
            ("area", _ => null),
            ("auto_start", _ => null),
            ("ctrl_q", _ => RunStats.Default.QuickTranslate()),
            ("settings", _ => SettingsOf(ConfigSettingsStore.Instance, Core.Config.Config.Has)),
            ("missed", purpose => purpose == ReportFor.Note ? Texts(RunStats.Default.Misses()) : null),
            ("problems", _ => Problems(LogBuffer.Snapshot())),
        };

        // A saved game change may still be waiting for restart.
        public static string LoadedGame { get; set; }

        // The server identifies a run by its start time in Unix seconds.
        public static long RunStarted { get; } = StartedAt();

        // Providers run in the background and must never read WPF controls.
        public static void SetSection(string name, Func<JsonNode> provider)
        {
            ArgumentNullException.ThrowIfNull(provider);
            lock (Gate)
            {
                int at = Sections.FindIndex(s => s.Name == name);
                if (at >= 0) Sections[at] = (name, _ => provider());
                else Sections.Add((name, _ => provider()));
            }
        }

        // Build off the UI thread.
        public static string Build(ReportFor purpose)
        {
            (string Name, Func<ReportFor, JsonNode> Provider)[] sections;
            lock (Gate) sections = Sections.ToArray();
            return Build(purpose, sections, DiagnosticBundle.PlayerNamePattern(DiagnosticBundle.PlayerNames()));
        }

        internal static string Build(ReportFor purpose, IEnumerable<(string Name, Func<ReportFor, JsonNode> Provider)> sections, Regex playerName)
        {
            var report = new JsonObject { ["v"] = FormatVersion };
            var failed = new JsonArray();
            foreach (var (name, provider) in sections)
            {
                try
                {
                    JsonNode part = Clean(provider(purpose), playerName);
                    if (part is JsonObject { Count: 0 } or JsonArray { Count: 0 } or null) continue;
                    report[name] = part;
                }
                catch (Exception ex)
                {
                    failed.Add($"{name}: {ex.GetType().Name}");
                }
            }
            if (failed.Count > 0) report["failed"] = failed;

            // Preserve numbers when trimming. Drop the oldest entries from the largest sections first.
            foreach (string name in new[] { "problems", "missed", "settings" })
            {
                while (Text(report).Length > MaxChars && report[name] is JsonArray { Count: > 1 } list) list.RemoveAt(0);
                if (Text(report).Length > MaxChars) report.Remove(name);
            }
            string text = Text(report);
            return text.Length <= MaxChars ? text : Text(new JsonObject { ["v"] = FormatVersion, ["failed"] = new JsonArray("report: too long") });
        }

        // Letters as they are: "\u0105" for every "ą" would triple a Polish text.
        private static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        private static string Text(JsonNode node) => node.ToJsonString(Plain);

        // Work on a copy so scrubbing cannot modify the provider's data.
        private static JsonNode Clean(JsonNode node, Regex playerName)
        {
            switch (node)
            {
                case null: return null;
                case JsonObject o:
                    var copy = new JsonObject();
                    foreach (var (key, value) in o)
                        if (Clean(value, playerName) is { } kept) copy[key] = kept;
                    return copy;
                case JsonArray a:
                    var list = new JsonArray();
                    foreach (JsonNode value in a)
                        if (Clean(value, playerName) is { } kept) list.Add(kept);
                    return list;
                default:
                    if (node.GetValueKind() != JsonValueKind.String) return node.DeepClone();
                    string text = LogRedactor.ScrubForReport(node.GetValue<string>());
                    if (playerName != null) text = playerName.Replace(text, DiagnosticBundle.PlayerMarker);
                    return JsonValue.Create(Cut(text, TextLength));
            }
        }

        private static string Cut(string text, int length) => text.Length <= length ? text : text.Substring(0, length) + "…";

        private static JsonArray Texts(IEnumerable<string> texts)
        {
            var list = new JsonArray();
            foreach (string text in texts) list.Add(text);
            return list;
        }

        private static JsonObject App() => new()
        {
            ["version"] = typeof(PlayerReport).Assembly.GetName().Version?.ToString(),
            ["started"] = RunStarted,
            ["up_min"] = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - RunStarted) / 60,
            ["ui_lang"] = Views.Shell.UiLanguage.Current,
            ["locale"] = CultureInfo.InstalledUICulture.Name,
            ["detailed_log"] = Logger.IsDetailedLoggingEnabled(),
            ["error_reports"] = Observability.CrashConsent.Default.Level != Observability.CrashReportLevel.Off,
            ["memory_mb"] = Environment.WorkingSet >> 20,
            ["heap_mb"] = GC.GetTotalMemory(forceFullCollection: false) >> 20,
        };

        private static JsonObject Pc()
        {
            var o = new JsonObject();
            if (PcSnapshot.Current is { } pc)
            {
                if (pc.TotalMemoryBytes > 0) o["memory_gb"] = Gb(pc.TotalMemoryBytes);
                o["cpu"] = pc.CpuName?.Trim();
                o["cores"] = pc.LogicalCores;
                o["cpu_level"] = CpuBaseline.LevelName(pc.CpuLevel);
                o["gpu"] = pc.MainGpu?.Name;
                o["gpus"] = Texts(pc.Gpus.Select(g => $"{g.Name}, {g.DedicatedMb} MB{(g.IsSoftware ? ", software" : "")}"));
                o["windows"] = pc.WindowsVersion;
            }
            if (SystemMemory.Read() is { } now) o["free_gb"] = Gb(now.AvailablePhysical);
            o["screens"] = Texts(Screen.AllScreens.Select(s =>
                $"{s.Bounds.Width}x{s.Bounds.Height}{(s.Primary ? " main" : "")}"));
            if (DesktopState.OnBattery) o["on_battery"] = true;
            return o;
        }

        private static double Gb(ulong bytes) => Math.Round(bytes / (1024.0 * 1024 * 1024), 1);

        private static JsonObject Reading()
        {
            JsonObject o = RunStats.Default.Reading();
            if (PcCheck.Default.Stored is { } verdict)
            {
                o["verdict"] = verdict.Kind.ToString();
                o["reason"] = verdict.Reason.ToString();
            }
            return o;
        }

        internal static JsonObject SettingsOf(ISettingsStore store, Func<string, bool> has)
        {
            var o = new JsonObject();
            foreach (string key in SettingKeys)
                if (has(key)) o[key] = JsonValue.Create(store.Get<object>(key, null)?.ToString());
            return o;
        }

        // Group repeated warnings and errors. Exclude records containing game text.
        internal static JsonArray Problems(IReadOnlyList<LogEntry> log)
        {
            var newest = new List<(string Key, LogEntry Entry, int Times)>();
            for (int i = log.Count - 1; i >= 0; i--)
            {
                LogEntry entry = log[i];
                if (entry.Level is not ("WARN" or "ERROR" or "FATAL") || DialogueRecords.Holds(entry.Message)) continue;
                string key = SameProblem(entry.Message);
                int at = newest.FindIndex(p => p.Key == key);
                if (at >= 0) newest[at] = (key, newest[at].Entry, newest[at].Times + 1);
                else if (newest.Count < MaxProblems) newest.Add((key, entry, 1));
            }
            newest.Reverse();
            return Texts(newest.Select(p => string.Create(CultureInfo.InvariantCulture,
                $"{p.Entry.Timestamp:HH:mm:ss} {p.Entry.Level}{(p.Times > 1 ? $" x{p.Times}" : "")} {FirstLine(p.Entry.Message)}")));
        }

        private static string FirstLine(string text)
        {
            text ??= "";
            int end = text.AsSpan().IndexOfAny('\r', '\n');
            return end < 0 ? text : text.Substring(0, end);
        }

        /// <summary>Numbers aside, the same words are the same problem.</summary>
        private static string SameProblem(string message)
        {
            var sb = new StringBuilder(80);
            foreach (char c in FirstLine(message))
            {
                if (sb.Length == 80) break;
                if (!char.IsDigit(c)) sb.Append(c);
            }
            return sb.ToString();
        }

        private static long StartedAt()
        {
            try
            {
                using var me = Process.GetCurrentProcess();
                return new DateTimeOffset(me.StartTime).ToUnixTimeSeconds();
            }
            catch { return DateTimeOffset.UtcNow.ToUnixTimeSeconds(); }
        }
    }
}
