using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;

namespace GI_Subtitles.Core.Logging
{
    // Diagnostics read locked history without waiting on a potentially frozen UI.
    // Only the dispatcher may update the WPF collection.
    public static class LogBuffer
    {
        // The virtualized list can retain hours of history,
        // but per-frame OCR logs would quickly displace it.
        private const int MaxEntries = 5000;

        private static readonly List<LogEntry> History = new List<LogEntry>(MaxEntries);
        private static readonly object HistoryGate = new object();

        /// <summary>UI-bindable projection. Only touch this on the UI thread.</summary>
        public static ObservableCollection<LogEntry> Entries { get; } = new ObservableCollection<LogEntry>();

        public static event Action EntryAdded;

        public static LogEntry[] Snapshot()
        {
            lock (HistoryGate) return History.ToArray();
        }

        public static void Add(DateTime timestamp, string level, string message)
        {
            var entry = new LogEntry(timestamp, level, message);

            // Save the entry even if the dispatcher never runs the callback.
            lock (HistoryGate)
            {
                History.Add(entry);
                if (History.Count > MaxEntries)
                {
                    History.RemoveRange(0, History.Count - MaxEntries);
                }
            }

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                // BeginInvoke, never Invoke: logging must not block the caller
                // on the UI thread's availability.
                dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => AddEntry(entry)));
            }
            else
            {
                AddEntry(entry);
            }
        }

        private static void AddEntry(LogEntry entry)
        {
            Entries.Add(entry);
            while (Entries.Count > MaxEntries)
            {
                Entries.RemoveAt(0);
            }
            EntryAdded?.Invoke();
        }

        public static void Clear()
        {
            lock (HistoryGate) History.Clear();

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => Entries.Clear()));
            }
            else
            {
                Entries.Clear();
            }
        }
    }
}
