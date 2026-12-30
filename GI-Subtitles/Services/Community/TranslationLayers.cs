using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using GI_Subtitles.Services.QuickTranslate;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Community
{
    // Exact lookups use immutable snapshots on any thread. Player fixes override community fixes, then pack text.
    // Serialize writes and persist each change before publishing it.
    public sealed class TranslationLayers
    {
        private sealed class Snapshot
        {
            public static readonly Snapshot Empty = new Snapshot(new Dictionary<string, string>(), new Dictionary<string, UserFix>());

            public readonly FrozenDictionary<string, string> Community;
            public readonly FrozenDictionary<string, UserFix> User;
            public readonly FrozenDictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> CommunityBySpan;
            public readonly FrozenDictionary<string, UserFix>.AlternateLookup<ReadOnlySpan<char>> UserBySpan;
            public readonly bool HasCommunitySpan, HasUserSpan;
            public readonly bool IsEmpty;

            public Snapshot(IDictionary<string, string> community, IDictionary<string, UserFix> user)
            {
                Community = community.ToFrozenDictionary(StringComparer.Ordinal);
                User = user.ToFrozenDictionary(StringComparer.Ordinal);
                HasCommunitySpan = Community.TryGetAlternateLookup(out CommunityBySpan);
                HasUserSpan = User.TryGetAlternateLookup(out UserBySpan);
                IsEmpty = Community.Count == 0 && User.Count == 0;
            }
        }

        private readonly object _gate = new object();
        private readonly string _userPath;
        private readonly string _communityPath;
        private volatile Snapshot _snapshot = Snapshot.Empty;
        private Dictionary<string, UserFix> _user = new Dictionary<string, UserFix>(StringComparer.Ordinal);
        private Dictionary<string, CommunityEntry> _community = new Dictionary<string, CommunityEntry>(StringComparer.Ordinal);
        private string _since;
        private volatile bool _userLoaded, _communityLoaded;
        private int _overlayInFlight;
        private long _overlayNextTicks;
        private int _overlayFailures;

        // Game names the desktop folder. The server uses lower-case game and language IDs.
        public TranslationLayers(string game, string wireGame, string lang, string userFile, string communityFile)
        {
            Game = game ?? "";
            WireGame = wireGame ?? "";
            Lang = lang ?? "";
            _userPath = userFile ?? throw new ArgumentNullException(nameof(userFile));
            _communityPath = communityFile ?? throw new ArgumentNullException(nameof(communityFile));
        }

        public string Game { get; }
        public string WireGame { get; }
        public string Lang { get; }
        internal string CommunityFilePath => _communityPath;

        /// <summary>Raised on the writing thread after a change was saved and published.</summary>
        public event EventHandler Changed;

        public bool IsEmpty => _snapshot.IsEmpty;
        public int UserFixCount => _snapshot.User.Count;
        public int CommunityCount => _snapshot.Community.Count;

        public bool IsLoaded => _userLoaded && _communityLoaded;

        // Force bypasses the delay but never an active fetch.
        // Ignore impossible waits after a clock rollback.
        internal bool TryBeginOverlayFetch(DateTime nowUtc, bool force, TimeSpan longestWait)
        {
            if (Interlocked.CompareExchange(ref _overlayInFlight, 1, 0) != 0) return false;
            long next = Interlocked.Read(ref _overlayNextTicks);
            bool wait = next != 0 && nowUtc.Ticks < next && next - nowUtc.Ticks <= longestWait.Ticks;
            if (force || !wait) return true;
            Interlocked.Exchange(ref _overlayInFlight, 0);
            return false;
        }

        internal int EndOverlayFetch(DateTime nowUtc, bool failed, TimeSpan untilNext)
        {
            int failures = 0;
            if (failed) failures = Interlocked.Increment(ref _overlayFailures);
            else Interlocked.Exchange(ref _overlayFailures, 0);
            Interlocked.Exchange(ref _overlayNextTicks, (nowUtc + untilNext).Ticks);
            Interlocked.Exchange(ref _overlayInFlight, 0);
            return failures;
        }

        public string CommunitySince
        {
            get { lock (_gate) return _since; }
        }

        public string Resolve(string enKey, string packValue)
        {
            var s = _snapshot;
            if (s.IsEmpty || string.IsNullOrEmpty(enKey)) return packValue;
            if (TryUser(s, enKey, out var fix)) return fix.Text;
            return TryCommunity(s, enKey, out var target) ? target : packValue;
        }

        // Exclude private fixes when computing the shared translation.
        public string ResolveShared(string enKey, string packValue)
        {
            var s = _snapshot;
            if (string.IsNullOrEmpty(enKey)) return packValue;
            return TryCommunity(s, enKey, out var target) ? target : packValue;
        }

        public IReadOnlyList<UserFix> UserFixes =>
            _snapshot.User.Values.OrderByDescending(f => f.SavedAt).ThenBy(f => f.En, StringComparer.Ordinal).ToList();

        // Apply fixes inside the Ctrl+Q worker's probe so cleanup
        // and number substitution also apply to them.
        public TranslationProbe Over(TranslationProbe probe)
        {
            if (probe == null) return null;
            return new TranslationProbe(text =>
            {
                var p = probe.Match(text);
                if (string.IsNullOrEmpty(p.Key) || string.IsNullOrEmpty(p.Value)) return p;
                string value = Resolve(p.Key, p.Value);
                return ReferenceEquals(value, p.Value) ? p : new MatchProbe(value, p.Key, p.Ambiguous);
            }, probe.Normalize);
        }

        // Stored keys are trimmed; a key with edge whitespace is retried trimmed, as a span.
        private static bool TryUser(Snapshot s, string key, out UserFix fix)
        {
            if (s.User.Count == 0) { fix = null; return false; }
            if (s.User.TryGetValue(key, out fix)) return true;
            return HasEdgeWhitespace(key) && s.HasUserSpan && s.UserBySpan.TryGetValue(key.AsSpan().Trim(), out fix);
        }

        private static bool TryCommunity(Snapshot s, string key, out string target)
        {
            if (s.Community.Count == 0) { target = null; return false; }
            if (s.Community.TryGetValue(key, out target)) return true;
            return HasEdgeWhitespace(key) && s.HasCommunitySpan && s.CommunityBySpan.TryGetValue(key.AsSpan().Trim(), out target);
        }

        private static bool HasEdgeWhitespace(string key) =>
            key.Length > 0 && (char.IsWhiteSpace(key[0]) || char.IsWhiteSpace(key[key.Length - 1]));

        /// <summary>Reads both files once (a file that could not be read is retried on the next call).</summary>
        public void EnsureLoaded()
        {
            bool changed;
            lock (_gate)
            {
                changed = LoadUserLocked() | LoadCommunityLocked();
                if (changed) PublishLocked();
            }
            if (changed) RaiseChanged();
        }

        private bool LoadUserLocked()
        {
            if (_userLoaded) return false;
            var fixes = LayerFiles.ReadUserFixes(_userPath, out var state);
            if (state == LayerFileState.Unreadable) return false;
            _user = fixes;
            _userLoaded = true;
            return fixes.Count > 0;
        }

        private bool LoadCommunityLocked()
        {
            if (_communityLoaded) return false;
            var entries = LayerFiles.ReadCommunity(_communityPath, out var since, out var state);
            if (state == LayerFileState.Unreadable) return false;
            _community = entries;
            _since = since;
            _communityLoaded = true;
            return entries.Count > 0;
        }

        private void PublishLocked()
        {
            var community = new Dictionary<string, string>(_community.Count, StringComparer.Ordinal);
            foreach (var kv in _community) community[kv.Key] = kv.Value.Target;
            _snapshot = new Snapshot(community, _user);
        }

        private void RaiseChanged()
        {
            try { Changed?.Invoke(this, EventArgs.Empty); }
            catch (Exception ex) { Logger.Log.Warn($"Translation layers: a Changed listener threw: {ex.Message}"); }
        }

        public void SaveUserFix(UserFix fix)
        {
            if (fix == null || fix.En.Length == 0 || fix.Text.Length == 0)
                throw new ArgumentException("A fix needs an English key and a text.", nameof(fix));
            lock (_gate)
            {
                RequireUserFileLocked();
                var next = new Dictionary<string, UserFix>(_user, StringComparer.Ordinal) { [fix.En] = fix };
                LayerFiles.WriteUserFixes(_userPath, WireGame, Lang, next.Values);
                _user = next;
                PublishLocked();
            }
            RaiseChanged();
        }

        public bool RemoveUserFix(string enKey)
        {
            string key = (enKey ?? "").Trim();
            if (key.Length == 0) return false;
            lock (_gate)
            {
                RequireUserFileLocked();
                if (!_user.ContainsKey(key)) return false;
                var next = new Dictionary<string, UserFix>(_user, StringComparer.Ordinal);
                next.Remove(key);
                LayerFiles.WriteUserFixes(_userPath, WireGame, Lang, next.Values);
                _user = next;
                PublishLocked();
            }
            RaiseChanged();
            return true;
        }

        internal int MergeCommunity(IEnumerable<CommunityEntry> entries) =>
            entries == null ? 0 : ApplyOverlay(new CommunityOverlayPage(entries.ToList(), null, false));

        // Empty targets remove entries. A full response replaces the cache. Never overwrite an unreadable cache.
        // Send the server's until value as the next since, falling back to the newest accepted timestamp.
        public int ApplyOverlay(CommunityOverlayPage page)
        {
            if (page == null) return 0;
            int changed = 0;
            bool publish;
            lock (_gate)
            {
                bool loadedNow = LoadCommunityLocked();
                if (!_communityLoaded)
                    throw new IOException($"{Path.GetFileName(_communityPath)} could not be read; the cached overlay was left as it is.");
                var next = page.Full
                    ? new Dictionary<string, CommunityEntry>(StringComparer.Ordinal)
                    : new Dictionary<string, CommunityEntry>(_community, StringComparer.Ordinal);
                string since = page.Full ? null : _since;
                foreach (var e in page.Entries.Where(e => e != null && e.En.Length > 0).OrderBy(e => e.AcceptedAtValue))
                {
                    if (e.Target.Length == 0)
                        next.Remove(e.En);
                    else
                        next[e.En] = e;
                    since = CommunityEntry.Later(since, e.AcceptedAt);
                }
                if (page.Until != null) since = page.Until;
                changed = CountChanges(_community, next);
                if (changed > 0 || !string.Equals(since, _since, StringComparison.Ordinal))
                {
                    LayerFiles.WriteCommunity(_communityPath, WireGame, Lang, since, next.Values);
                    _community = next;
                    _since = since;
                }
                publish = changed > 0 || loadedNow;
                if (publish) PublishLocked();
            }
            if (publish) RaiseChanged();
            return changed;
        }

        private static int CountChanges(Dictionary<string, CommunityEntry> before, Dictionary<string, CommunityEntry> after)
        {
            int changes = 0;
            foreach (var kv in after)
                if (!before.TryGetValue(kv.Key, out var old) || !string.Equals(old.Target, kv.Value.Target, StringComparison.Ordinal))
                    changes++;
            foreach (var key in before.Keys)
                if (!after.ContainsKey(key)) changes++;
            return changes;
        }

        private void RequireUserFileLocked()
        {
            if (LoadUserLocked()) PublishLocked();
            if (!_userLoaded)
                throw new IOException($"{Path.GetFileName(_userPath)} could not be read, so it was not overwritten.");
        }
    }
}
