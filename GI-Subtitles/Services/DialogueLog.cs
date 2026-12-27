using System;
using System.Globalization;
using System.IO;

namespace GI_Subtitles.Services
{
    /// <summary>
    /// Writes matched translation entries to a daily dialogue log file.
    /// </summary>
    public static class DialogueLog
    {
        private static string LogDir => Path.Combine(Data.GameDataPaths.Root, "logs");

        private static readonly object _lock = new object();
        private static string _lastEntry;

        /// <summary>The file a line said at <paramref name="at"/> goes into: one a day, also when Kaption runs past midnight.</summary>
        internal static string FileFor(string dir, DateTime at) =>
            Path.Combine(dir, string.Create(CultureInfo.InvariantCulture, $"dialogue_{at:yyyy-MM-dd}.txt"));

        /// <summary>
        /// Log a matched translation entry to today's file.
        /// </summary>
        public static void Log(string header, string polishText) => Write(LogDir, DateTime.Now, header, polishText);

        internal static void Write(string dir, DateTime at, string header, string polishText)
        {
            if (string.IsNullOrWhiteSpace(polishText)) return;

            // Deduplicate consecutive identical entries
            string entry = $"{header}: {polishText}".Trim().TrimStart(':').Trim();
            if (entry == _lastEntry) return;
            _lastEntry = entry;

            lock (_lock)
            {
                try
                {
                    string timestamp = at.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                    string line = string.IsNullOrEmpty(header)
                        ? $"[{timestamp}] {polishText}"
                        : $"[{timestamp}] {header}: {polishText}";

                    Directory.CreateDirectory(dir);
                    File.AppendAllText(FileFor(dir, at), line + Environment.NewLine);
                }
                catch { /* Don't crash the app for logging failures */ }
            }
        }

        public static string GetCurrentLogPath() => FileFor(LogDir, DateTime.Now);
    }
}
