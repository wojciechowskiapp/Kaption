using System;
using System.Globalization;
using System.IO;

namespace GI_Subtitles.Services
{
    public static class DialogueLog
    {
        private static string LogDir => Path.Combine(Data.GameDataPaths.Root, "logs");

        private static readonly object _lock = new object();
        private static string _lastEntry;

        // Choose the daily file by line time because sessions can cross midnight.
        internal static string FileFor(string dir, DateTime at) =>
            Path.Combine(dir, string.Create(CultureInfo.InvariantCulture, $"dialogue_{at:yyyy-MM-dd}.txt"));

        public static void Log(string header, string polishText) => Write(LogDir, DateTime.Now, header, polishText);

        internal static void Write(string dir, DateTime at, string header, string polishText)
        {
            if (string.IsNullOrWhiteSpace(polishText)) return;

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
