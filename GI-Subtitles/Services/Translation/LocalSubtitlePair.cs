using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Data;

namespace GI_Subtitles.Services.Translation
{
    /// <summary>
    /// A local choice is scoped to the game and input. Never change Output, write to the pack
    /// directory, store a picked folder, or reuse a matcher built for a different revision.
    /// </summary>
    internal sealed record LocalSubtitlePair
    {
        public string Game { get; }
        public string Source { get; }
        public string Target { get; }
        public bool ExactOnly => LocalSourceText.NeedsExactMatch(Source);
        public int Count { get; }
        private string Revision { get; }

        private LocalSubtitlePair(string game, string source, string target, int count, string revision) =>
            (Game, Source, Target, Count, Revision) = (game, source, target, count, revision);

        private static string Key(string game, string source) => $"LocalSubtitles.{game}.{source}";
        private static string DirectoryFor(string game) => Path.Combine(GameDataPaths.GameDir(game), "LocalSubtitles");
        public string FilePath(string extension = ".json") =>
            Path.Combine(DirectoryFor(Game), $"{Source}-{Target}-{Revision}{extension}");

        // The regular pack retains its original Input and Output when a local source changes.
        // Older local settings recorded just a target under the regular input language.
        public static LocalSubtitlePair Selected(string game, string input)
        {
            string value = Config.Get(Key(game, input), "");
            if (string.IsNullOrEmpty(value)) return null;
            int split = value.IndexOf('/');
            return split < 0 ? Registered(game, input, value)
                : Registered(game, value[..split], value[(split + 1)..]);
        }

        public static LocalSubtitlePair Registered(string game, string source, string target)
        {
            if (string.IsNullOrEmpty(target) || Array.IndexOf(LocalTextMaps.Targets(game, source), target) < 0)
                return null;
            string[] fields = (Config.Get(Key(game, source) + "." + target, "") ?? "").Split(':');
            if (fields.Length != 2 || fields[0].Length != 64 || fields[0].AsSpan().ContainsAnyExcept("0123456789ABCDEF")
                || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out int count)
                || count is < 1 or > LocalTextMaps.MaxEntries) return null;
            return new(game, source, target, count, fields[0]);
        }

        public static void Disable(string game, string source) => Config.Remove(Key(game, source));

        private string Registration => Key(Game, Source) + "." + Target;
        private string Saved => Revision + ":" + Count.ToString(CultureInfo.InvariantCulture);

        internal void RestoreRegistration(LocalSubtitlePair prior)
        {
            if (Registered(Game, Source, Target) != this) return;
            if (prior == null) Config.Remove(Registration);
            else Config.Set(Registration, prior.Saved);
            DiscardIfUnused();
        }

        // Retire only revisions we replaced ourselves, including a change
        // deferred to the next start. Never sweep the player's directory.
        internal void RetireAfterLoad()
        {
            string key = Registration + ".Retired";
            string pending = Config.Get(key, "");
            if (string.IsNullOrEmpty(pending) || Registered(Game, Source, Target) != this) return;
            var locked = new HashSet<string>(StringComparer.Ordinal);
            foreach (string hash in pending.Split('|'))
            {
                if (hash.Length != 64 || hash == Revision || hash.AsSpan().ContainsAnyExcept("0123456789ABCDEF")) continue;
                var old = new LocalSubtitlePair(Game, Source, Target, Count, hash);
                old.DiscardIfUnused();
                if (File.Exists(old.FilePath()) || File.Exists(old.FilePath(".gsmx.gisub")) || File.Exists(old.FilePath(".kmx.gisub")))
                    locked.Add(hash);
            }
            if (locked.Count == 0) Config.Remove(key);
            else Config.Set(key, string.Join('|', locked));
        }

        public void Select(string packInput = null, bool retainPrevious = false)
        {
            if (!File.Exists(FilePath())) throw new LocalMapException(MapFailure.Storage);
            var prior = Registered(Game, Source, Target);
            var choice = new Dictionary<string, object>
            {
                [Key(Game, packInput ?? Source)] = packInput == null || packInput == Source ? Target : $"{Source}/{Target}",
                [Registration] = Saved
            };
            if (retainPrevious && prior != null && prior != this)
                choice[Registration + ".Retired"] = Config.Get(Registration + ".Retired", "") + "|" + prior.Revision;
            Config.SetMany(choice);
            if (!retainPrevious) prior?.DiscardIfUnused();
        }

        internal void DiscardIfUnused()
        {
            if (Registered(Game, Source, Target)?.Revision == Revision) return;
            TryDelete(FilePath());
            TryDelete(FilePath(".gsmx.gisub"));
            TryDelete(FilePath(".kmx.gisub"));
        }

        private static void TryDelete(string file)
        {
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public static LocalSubtitlePair Import(string game, string source, string target, string folder)
        {
            string temp = null;
            try
            {
                var entries = LocalTextMaps.Join(game, source, target, folder, GameDataPaths.GameDir(game));
                string dir = Directory.CreateDirectory(DirectoryFor(game)).FullName;
                temp = Path.Combine(dir, Path.GetRandomFileName());
                string digest;
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    object index = LocalSourceText.NeedsExactMatch(source) ? new { exactV2 = entries } : entries;
                    JsonSerializer.Serialize(file, index, new JsonSerializerOptions
                    {
                        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                    });
                    if (file.Length > 512L << 20) throw new LocalMapException(MapFailure.TooLarge);
                    file.Position = 0;
                    digest = Convert.ToHexString(SHA256.HashData(file));
                }
                var pair = new LocalSubtitlePair(game, source, target, entries.Count, digest);
                File.Move(temp, pair.FilePath(), overwrite: true);
                return pair;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new LocalMapException(MapFailure.Storage);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or InvalidOperationException)
            {
                throw new LocalMapException(MapFailure.Invalid);
            }
            finally
            {
                if (temp != null) TryDelete(temp);
            }
        }

        internal long EstimatedExactBytes()
        {
            var index = new FileInfo(FilePath());
            if (!index.Exists) throw new LocalMapException(MapFailure.Storage);
            return Math.Min(512L << 20, index.Length) * 4 + Count * 256L;
        }

        // A saved choice can outlive a file moved or replaced outside the app. Check it before
        // selecting that choice, then again with the same handle the live dictionary reads.
        public void Verify()
        {
            using var file = OpenIndex();
        }

        private FileStream OpenIndex()
        {
            FileStream file = null;
            try
            {
                file = File.OpenRead(FilePath());
                if (file.Length <= 512L << 20 && Convert.ToHexString(SHA256.HashData(file)) == Revision)
                {
                    file.Position = 0;
                    return file;
                }
                file.Dispose();
                throw new LocalMapException(MapFailure.Invalid);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                file?.Dispose();
                throw new LocalMapException(MapFailure.Storage);
            }
        }

        // A restart is specifically for when two full dictionaries cannot coexist.
        // Keep only fixed-size fingerprints on that path (32 MB at the million-row
        // limit). They decide availability only, never which translation to show.
        private struct ProbeRow
        {
            public ulong Group, Alternate, Text;
            public bool Rejected;
        }

        private static ulong Fingerprint(string value)
        {
            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(value.AsSpan()), digest);
            return BitConverter.ToUInt64(digest);
        }

        internal void VerifyForRestart(string localName, string userName = "Traveler")
        {
            if (!ExactOnly) { Verify(); return; }
            var rows = new ProbeRow[Count];
            int count = 0;
            Visit(userName, localName, (key, text) =>
            {
                rows[count++] = new ProbeRow
                {
                    Group = Fingerprint(LocalSourceText.CollisionKey(key, Source)),
                    Alternate = Source == "DE" ? Fingerprint(LocalSourceText.CollisionKey(key, Source, true)) : 0,
                    Text = Fingerprint(text),
                    Rejected = text.Length == 0
                };
            });

            // Preserve all rows for both German readings, including conflicts.
            void CheckGroups()
            {
                Array.Sort(rows, 0, count, Comparer<ProbeRow>.Create((a, b) => a.Group.CompareTo(b.Group)));
                for (int first = 0, end; first < count; first = end)
                {
                    bool conflict = false;
                    for (end = first + 1; end < count && rows[end].Group == rows[first].Group; end++)
                        conflict |= rows[end].Text != rows[first].Text;
                    if (conflict)
                        for (int i = first; i < end; i++) rows[i].Rejected = true;
                }
            }
            CheckGroups();
            if (Source == "DE")
            {
                for (int i = 0; i < count; i++) rows[i].Group = rows[i].Alternate;
                CheckGroups();
            }
            for (int i = 0; i < count; i++)
                if (!rows[i].Rejected) return;
            throw new LocalMapException(MapFailure.NoMatches);
        }

        public Dictionary<string, string> Read(string userName, string localName = null)
        {
            var entries = new Dictionary<string, string>(Count, StringComparer.Ordinal);
            Visit(userName, localName, (key, value) =>
            {
                if (entries.TryAdd(key, value)) return;
                LocalTextMaps.Require(ExactOnly);
                if (entries[key] != value) entries[key] = "";
            });
            if (ExactOnly) LocalSourceText.RemoveAmbiguous(entries, Source);
            if (entries.Count == 0) throw new LocalMapException(MapFailure.NoMatches);
            return entries;
        }

        private void Visit(string userName, string localName, Action<string, string> accept)
        {
            try
            {
                using var file = OpenIndex();
                using var reader = LocalTextMaps.Open(file);
                LocalTextMaps.Require(reader.Read() && reader.TokenType == JsonTokenType.StartObject);
                if (ExactOnly && !(reader.Read() && reader.TokenType == JsonTokenType.PropertyName &&
                    reader.GetString() == "exactV2" && reader.Read() && reader.TokenType == JsonTokenType.StartObject))
                    throw new LocalMapException(MapFailure.Reimport);
                int read = 0;
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    string key = reader.GetString();
                    LocalTextMaps.Require(++read <= Count && key.Length is > 0 and <= LocalTextMaps.MaxLineLength
                        && reader.Read() && reader.TokenType == JsonTokenType.String);
                    string value = reader.GetString();
                    LocalTextMaps.Require((ExactOnly || value.Length > 0) && value.Length <= LocalTextMaps.MaxLineLength);
                    if (ExactOnly && key.Contains("{NICKNAME}", StringComparison.Ordinal))
                    {
                        if (string.IsNullOrWhiteSpace(localName)) continue;
                        key = LocalSourceText.Key(key.Replace("{NICKNAME}", localName, StringComparison.Ordinal), Source);
                        if (key.Length == 0) continue;
                    }
                    accept(key, value.Replace("{NICKNAME}", userName ?? "Traveler", StringComparison.Ordinal));
                }
                LocalTextMaps.Require(read == Count && reader.TokenType == JsonTokenType.EndObject &&
                    (!ExactOnly || reader.Read() && reader.TokenType == JsonTokenType.EndObject) && !reader.Read());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new LocalMapException(MapFailure.Storage);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or InvalidOperationException)
            {
                throw new LocalMapException(MapFailure.Invalid);
            }
        }
    }
}
