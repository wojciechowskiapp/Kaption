using System;
using System.Collections.Generic;
using GI_Subtitles.Core.Settings;

namespace GI_Test
{
    // Preserve write order and types so an older build can still read Config.json.
    internal sealed class MemorySettingsStore : ISettingsStore
    {
        public Dictionary<string, object> Values { get; } = new(StringComparer.Ordinal);
        public List<(string Key, object Value)> Writes { get; } = new();

        public MemorySettingsStore With(string key, object value)
        {
            Values[key] = value;
            return this;
        }

        public T Get<T>(string key, T fallback)
        {
            if (!Values.TryGetValue(key, out object value) || value == null) return fallback;
            // Config.Get falls back on a type mismatch. Store an exception to simulate a read failure.
            if (value is Exception ex) throw ex;
            return value is T t ? t : fallback;
        }

        public void Set<T>(string key, T value)
        {
            Values[key] = value;
            Writes.Add((key, value));
        }
    }
}
