using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Config;

namespace GI_Subtitles.Services.Notices
{
    // Relabelling an installed pack also counts as a version change.
    public sealed record PackVersionChange(string Game, string Language, string FromVersion, string ToVersion);

    /// <summary>The game version inside a pack version: "7.2.0-r10" is game 7.2, patch 0, revision 10.</summary>
    public readonly record struct GameVersion(int Major, int Minor) : IComparable<GameVersion>
    {
        public int CompareTo(GameVersion other) => Major != other.Major ? Major.CompareTo(other.Major) : Minor.CompareTo(other.Minor);

        public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}");

        // Compare only major and minor numbers. Patch numbers and revisions are hotfixes.
        public static bool TryParse(string packVersion, out GameVersion version)
        {
            version = default;
            if (string.IsNullOrWhiteSpace(packVersion)) return false;
            string[] parts = packVersion.Trim().Split('-')[0].Split('.');
            if (parts.Length < 2 || parts.Length > 3) return false;
            if (!IsNumber(parts[0], out int major) || !IsNumber(parts[1], out int minor)) return false;
            if (parts.Length == 3 && !IsNumber(parts[2], out _)) return false;
            version = new GameVersion(major, minor);
            return true;
        }

        private static bool IsNumber(string s, out int n) =>
            int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out n);
    }

    public sealed record NewStoryNotice(string Game, GameVersion Version, DateTimeOffset RaisedAt)
    {
        // Avoid promising a full translation while part of the story is still in English.
        public bool PartMissing { get; init; }

        /// <summary>"genshin/7.2": what the once-only memory holds.</summary>
        public string Id => NewStoryRules.IdOf(Game, Version);

        /// <summary>The version's page on the site, "genshin-7-2" (backend <c>slugOf</c> for a version's first pack).</summary>
        public string PageSlug => string.Create(CultureInfo.InvariantCulture, $"{Game.ToLowerInvariant()}-{Version.Major}-{Version.Minor}");
    }

    public static class NewStoryRules
    {
        /// <summary>The notice says "in Polish", so only a Polish pack raises it.</summary>
        public const string NoticeLanguage = "pl";

        // Match PART_MISSING_MIN in landing/src/data/release-notes.ts so the site
        // and notices agree on incomplete translations.
        public const int PartMissingMin = 100;

        public const int PendingDays = 14;

        // Allow small clock corrections but reject notices dated far in the future.
        public static readonly TimeSpan ClockSkew = TimeSpan.FromDays(1);

        public static bool IsFresh(NewStoryNotice notice, DateTimeOffset now)
        {
            if (notice == null) return false;
            TimeSpan age = now - notice.RaisedAt;
            return age < TimeSpan.FromDays(PendingDays) && age > -ClockSkew;
        }

        public static string IdOf(string game, GameVersion version) => $"{(game ?? string.Empty).Trim().ToLowerInvariant()}/{version}";

        // Announce only a higher game version replacing an installed pack.
        // Skip first installs and downgrades.
        public static bool IsNewGameVersion(PackVersionChange change, out GameVersion arrived)
        {
            arrived = default;
            if (change == null || string.IsNullOrWhiteSpace(change.Game)) return false;
            if (!string.Equals(change.Language?.Trim(), NoticeLanguage, StringComparison.OrdinalIgnoreCase)) return false;
            if (!GameVersion.TryParse(change.FromVersion, out var before)) return false;
            if (!GameVersion.TryParse(change.ToVersion, out var after)) return false;
            if (after.CompareTo(before) <= 0) return false;
            arrived = after;
            return true;
        }

        /// <summary>"genshin/7.2@1793891896": a pending line and when it was raised.</summary>
        public static string Encode(NewStoryNotice n) =>
            string.Create(CultureInfo.InvariantCulture, $"{n.Id}@{n.RaisedAt.ToUnixTimeSeconds()}");

        public static bool TryDecode(string entry, out NewStoryNotice notice)
        {
            notice = null;
            if (string.IsNullOrWhiteSpace(entry)) return false;
            int at = entry.LastIndexOf('@');
            int slash = entry.IndexOf('/');
            if (slash <= 0 || at <= slash + 1) return false;
            string game = entry.Substring(0, slash).Trim().ToLowerInvariant();
            if (game.Length == 0 || !GameVersion.TryParse(entry.Substring(slash + 1, at - slash - 1), out var version)) return false;
            if (!long.TryParse(entry.AsSpan(at + 1), NumberStyles.None, CultureInfo.InvariantCulture, out long unix)) return false;
            DateTimeOffset raised;
            try { raised = DateTimeOffset.FromUnixTimeSeconds(unix); }
            catch (ArgumentOutOfRangeException) { return false; }
            notice = new NewStoryNotice(game, version, raised);
            return true;
        }
    }

    // Keep the highest version per game so a rollback and upgrade cannot repeat a notice.
    public static class NewStoryMarks
    {
        /// <summary>game → highest version; broken entries are skipped, a repeated game keeps its highest.</summary>
        public static IReadOnlyDictionary<string, GameVersion> Read(IEnumerable<string> entries)
        {
            var marks = new Dictionary<string, GameVersion>(StringComparer.OrdinalIgnoreCase);
            foreach (string entry in entries ?? Array.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(entry)) continue;
                int slash = entry.IndexOf('/');
                if (slash <= 0) continue;
                string game = entry.Substring(0, slash).Trim().ToLowerInvariant();
                if (game.Length == 0 || !GameVersion.TryParse(entry.Substring(slash + 1), out var version)) continue;
                if (!marks.TryGetValue(game, out var have) || version.CompareTo(have) > 0) marks[game] = version;
            }
            return marks;
        }

        public static bool Covers(IEnumerable<string> entries, string game, GameVersion version) =>
            !string.IsNullOrWhiteSpace(game) && Read(entries).TryGetValue(game.Trim(), out var mark) && version.CompareTo(mark) <= 0;

        public static IReadOnlyList<string> With(IEnumerable<string> entries, string game, GameVersion version)
        {
            var marks = new Dictionary<string, GameVersion>(Read(entries), StringComparer.OrdinalIgnoreCase);
            string key = (game ?? string.Empty).Trim().ToLowerInvariant();
            if (key.Length > 0 && (!marks.TryGetValue(key, out var have) || version.CompareTo(have) > 0)) marks[key] = version;
            return marks.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => NewStoryRules.IdOf(m.Key, m.Value)).ToList();
        }

        public static IReadOnlyList<string> Without(IEnumerable<string> entries, string game) =>
            Read(entries).Where(m => !string.Equals(m.Key, game?.Trim(), StringComparison.OrdinalIgnoreCase))
                .OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => NewStoryRules.IdOf(m.Key, m.Value)).ToList();
    }

    // Queue balloons in arrival order because Windows shows only one at a time.
    public sealed class NewStoryBalloonQueue
    {
        private readonly List<NewStoryNotice> _waiting = new();

        public int Count => _waiting.Count;

        /// <summary>Adds notices; one already waiting for the same version is replaced, so only the newest words are shown.</summary>
        public void Add(IEnumerable<NewStoryNotice> notices)
        {
            foreach (var n in notices ?? Array.Empty<NewStoryNotice>())
            {
                if (n == null) continue;
                int at = _waiting.FindIndex(w => string.Equals(w.Id, n.Id, StringComparison.OrdinalIgnoreCase));
                if (at >= 0) _waiting[at] = n;
                else _waiting.Add(n);
            }
        }

        public void KeepOnly(Func<NewStoryNotice, bool> stillPending) => _waiting.RemoveAll(n => !stillPending(n));

        public NewStoryNotice TakeNext()
        {
            if (_waiting.Count == 0) return null;
            var next = _waiting[0];
            _waiting.RemoveAt(0);
            return next;
        }
    }

    public interface INewStoryStore
    {
        bool Enabled { get; }
        IReadOnlyList<string> Read(string key);
        void Write(string key, IReadOnlyList<string> values);
    }

    public sealed class ConfigNewStoryStore : INewStoryStore
    {
        public bool Enabled => Config.Get(NewStoryNotices.EnabledKey, true);
        public IReadOnlyList<string> Read(string key) => Config.Get<string[]>(key, null) ?? Array.Empty<string>();
        public void Write(string key, IReadOnlyList<string> values) => Config.Set(key, values.ToArray());
    }

    // Announce each version once, with one follow-up when the remaining English lines are translated.
    public sealed class NewStoryNotices
    {
        public const string EnabledKey = "NewStory.Enabled";
        public const string NoticedKey = "NewStory.Noticed";
        public const string AcknowledgedKey = "NewStory.Acknowledged";
        // Pending Start entries use game/version@unix.
        public const string PendingKey = "NewStory.Pending";

        public const string PartKey = "NewStory.PartMissing";

        private readonly INewStoryStore _store;
        private readonly object _gate = new();
        private readonly List<NewStoryNotice> _undelivered = new();

        public NewStoryNotices(INewStoryStore store) => _store = store ?? throw new ArgumentNullException(nameof(store));

        public static NewStoryNotices Default { get; } = new(new ConfigNewStoryStore());

        /// <summary>A notice was raised; may fire on a background thread (the pack sync's).</summary>
        public event Action Raised;

        /// <summary>The Start line appeared, was closed, or the switch moved; may fire on any thread.</summary>
        public event Action Changed;

        public bool Enabled => _store.Enabled;

        // Advance the version even with notices disabled so enabling them never announces old releases.
        public IReadOnlyList<NewStoryNotice> Offer(IEnumerable<PackVersionChange> changes, DateTimeOffset now, bool partMissing = false)
        {
            var raised = new List<NewStoryNotice>();
            if (changes == null) return raised;
            lock (_gate)
            {
                foreach (var change in changes)
                {
                    if (!NewStoryRules.IsNewGameVersion(change, out var version)) continue;
                    var notice = new NewStoryNotice(change.Game.Trim().ToLowerInvariant(), version, now) { PartMissing = partMissing };
                    var noticed = _store.Read(NoticedKey);
                    if (NewStoryMarks.Covers(noticed, notice.Game, version)) continue;
                    bool enabled = _store.Enabled;
                    var part = _store.Read(PartKey);
                    if (enabled && partMissing) _store.Write(PartKey, NewStoryMarks.With(NewStoryMarks.Without(part, notice.Game), notice.Game, version));
                    else if (part.Count > 0) _store.Write(PartKey, NewStoryMarks.Without(part, notice.Game));
                    if (enabled)
                    {
                        // Save the line before the version. A crash between writes must not
                        // lose a change the sync will never offer again.
                        WriteLine(notice);
                    }
                    _store.Write(NoticedKey, NewStoryMarks.With(noticed, notice.Game, version));
                    if (!enabled) continue;
                    _undelivered.Add(notice);
                    raised.Add(notice);
                }
            }
            if (raised.Count > 0)
            {
                Notify(Raised);
                Notify(Changed);
            }
            return raised;
        }

        // Check missing lines only for new announcements and previously incomplete packs.
        public GameVersion? VersionToCheck(string game, string language, IEnumerable<PackVersionChange> changes)
        {
            if (!_store.Enabled || !string.Equals(language?.Trim(), NewStoryRules.NoticeLanguage, StringComparison.OrdinalIgnoreCase)) return null;
            lock (_gate)
            {
                var noticed = _store.Read(NoticedKey);
                foreach (var change in changes ?? Array.Empty<PackVersionChange>())
                    if (NewStoryRules.IsNewGameVersion(change, out var arrived) && !NewStoryMarks.Covers(noticed, change.Game, arrived)) return arrived;
                return NewStoryMarks.Read(_store.Read(PartKey)).TryGetValue((game ?? string.Empty).Trim(), out var part) ? part : null;
            }
        }

        // Completing the translation warrants a follow-up even
        // if the player closed the original notice.
        public NewStoryNotice RestArrived(string game, DateTimeOffset now)
        {
            NewStoryNotice notice;
            lock (_gate)
            {
                var part = _store.Read(PartKey);
                string wire = (game ?? string.Empty).Trim().ToLowerInvariant();
                if (!_store.Enabled || !NewStoryMarks.Read(part).TryGetValue(wire, out var version)) return null;
                notice = new NewStoryNotice(wire, version, now);
                _store.Write(AcknowledgedKey, NewStoryMarks.Without(_store.Read(AcknowledgedKey), wire));
                WriteLine(notice);
                // The mark last: stopped before it, the next sync does all of this again.
                _store.Write(PartKey, NewStoryMarks.Without(part, wire));
                _undelivered.RemoveAll(p => string.Equals(p.Id, notice.Id, StringComparison.OrdinalIgnoreCase));
                _undelivered.Add(notice);
            }
            Notify(Raised);
            Notify(Changed);
            return notice;
        }

        public IReadOnlyList<NewStoryNotice> TakeUndelivered()
        {
            lock (_gate)
            {
                var list = _undelivered.ToList();
                _undelivered.Clear();
                return list;
            }
        }

        public NewStoryNotice Current(DateTimeOffset now)
        {
            if (!_store.Enabled) return null;
            lock (_gate)
            {
                return Shown(now).OrderByDescending(p => p.RaisedAt).FirstOrDefault();
            }
        }

        public bool IsPending(NewStoryNotice notice, DateTimeOffset now)
        {
            if (notice == null || !_store.Enabled) return false;
            lock (_gate)
            {
                return Shown(now).Any(p => string.Equals(p.Id, notice.Id, StringComparison.OrdinalIgnoreCase));
            }
        }

        // Opening or closing a notice also suppresses the same article on the What's new card.
        public void Dismiss(NewStoryNotice notice)
        {
            if (notice == null) return;
            lock (_gate)
            {
                // Save acknowledgement first so a crash cannot reopen the notice.
                _store.Write(AcknowledgedKey, NewStoryMarks.With(_store.Read(AcknowledgedKey), notice.Game, notice.Version));
                var kept = Decoded(_store.Read(PendingKey)).Where(p => !string.Equals(p.Id, notice.Id, StringComparison.OrdinalIgnoreCase));
                _store.Write(PendingKey, kept.Select(NewStoryRules.Encode).ToList());
                _undelivered.RemoveAll(p => string.Equals(p.Id, notice.Id, StringComparison.OrdinalIgnoreCase));
            }
            Notify(Changed);
        }

        // Separate fix articles remain eligible. Turning notices off does not acknowledge them.
        public bool Acknowledges(string noteGame, string noteGameVersion, string noteKind)
        {
            if (!string.Equals(noteKind, NewStoryText.NewVersionKind, StringComparison.OrdinalIgnoreCase)) return false;
            if (!GameVersion.TryParse(noteGameVersion, out var version)) return false;
            lock (_gate) return NewStoryMarks.Covers(_store.Read(AcknowledgedKey), noteGame, version);
        }

        // Disabling notices discards pending lines and balloons permanently.
        public void OnEnabledChanged()
        {
            if (!_store.Enabled)
            {
                lock (_gate)
                {
                    _undelivered.Clear();
                    if (_store.Read(PendingKey).Count > 0) _store.Write(PendingKey, Array.Empty<string>());
                    if (_store.Read(PartKey).Count > 0) _store.Write(PartKey, Array.Empty<string>());
                }
            }
            Notify(Changed);
        }

        // Read pending, fresh and unacknowledged lines under the lock.
        private List<NewStoryNotice> Shown(DateTimeOffset now)
        {
            var acknowledged = _store.Read(AcknowledgedKey);
            var part = NewStoryMarks.Read(_store.Read(PartKey));
            return Decoded(_store.Read(PendingKey))
                .Where(p => NewStoryRules.IsFresh(p, now) && !NewStoryMarks.Covers(acknowledged, p.Game, p.Version))
                .Select(p => p with { PartMissing = part.TryGetValue(p.Game, out var v) && v == p.Version })
                .ToList();
        }

        // Hold the lock while replacing the previous line for this game.
        private void WriteLine(NewStoryNotice notice)
        {
            var pending = Decoded(_store.Read(PendingKey)).Where(p => !SameGame(p, notice)).Append(notice);
            _store.Write(PendingKey, pending.Select(NewStoryRules.Encode).ToList());
        }

        private static bool SameGame(NewStoryNotice a, NewStoryNotice b) => string.Equals(a.Game, b.Game, StringComparison.OrdinalIgnoreCase);

        private static IEnumerable<NewStoryNotice> Decoded(IEnumerable<string> entries)
        {
            foreach (string entry in entries ?? Array.Empty<string>())
                if (NewStoryRules.TryDecode(entry, out var n)) yield return n;
        }

        private static void Notify(Action handlers)
        {
            if (handlers == null) return;
            foreach (Action handler in handlers.GetInvocationList())
            {
                // A listener's failure must not fail the sync that raised the notice.
                try { handler(); }
                catch (Exception ex) { Logger.Log.Warn($"New story notice: a listener failed: {ex.Message}"); }
            }
        }
    }

    public static class NewStoryText
    {
        public const string NewVersionKind = "new_version";

        /// <summary>The link opens only a page of the site, whatever a hand-edited format says.</summary>
        public const string SiteOrigin = "https://kaption.one/";

        // Localized message placeholders are {0} for the game and {1} for the version.
        public static string Line(string format, string gameName, GameVersion version)
        {
            try { return string.Format(CultureInfo.InvariantCulture, format ?? "{0} {1}", gameName, version); }
            catch (FormatException) { return $"{gameName} {version}"; }
        }

        /// <summary>The version's page from the release-note URL format ({0} = slug); null when it is not on the site.</summary>
        public static string PageUrl(string urlFormat, NewStoryNotice notice)
        {
            if (notice == null || string.IsNullOrWhiteSpace(urlFormat)) return null;
            string url;
            try { url = string.Format(CultureInfo.InvariantCulture, urlFormat, notice.PageSlug); }
            catch (FormatException) { return null; }
            return url.StartsWith(SiteOrigin, StringComparison.OrdinalIgnoreCase)
                && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
                && string.Equals(uri.Host, "kaption.one", StringComparison.OrdinalIgnoreCase) ? url : null;
        }

        public static bool CoversReleaseNote(NewStoryNotice notice, string noteGame, string noteGameVersion, string noteKind) =>
            notice != null
            && string.Equals(noteKind, NewVersionKind, StringComparison.OrdinalIgnoreCase)
            && string.Equals(noteGame?.Trim(), notice.Game, StringComparison.OrdinalIgnoreCase)
            && GameVersion.TryParse(noteGameVersion, out var v) && v == notice.Version;
    }
}
