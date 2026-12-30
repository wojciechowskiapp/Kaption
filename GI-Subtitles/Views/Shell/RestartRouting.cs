using System;
using System.Collections.Generic;
using System.Windows;

namespace GI_Subtitles.Views.Shell
{
    public sealed class RestartRequest
    {
        public string Title { get; init; }
        public string Body { get; init; }
        public string Details { get; init; }
        public string RestartText { get; init; }
        public string LaterText { get; init; }
        public DialogSeverity Severity { get; init; } = DialogSeverity.Info;
        /// <summary>Runs when the player answers "Later" (never when the dialog was routed away).</summary>
        public Action OnDeferred { get; init; }
        // A null validity check means the request still applies.
        public Func<bool> StillApplies { get; init; }
        public string Tag { get; init; }
        public Window Owner { get; init; }
        /// <summary>The tray notice for this request went out (or was refused for good): one at most.</summary>
        internal bool NoticeSent { get; set; }
    }

    // Defer the dialog during gameplay.
    // Deduplicate by tag or, when absent, title so unrelated requests survive.
    internal sealed class RestartRouter
    {
        private sealed class Entry
        {
            public RestartRequest Request;
            public bool DialogOwed;
        }

        private readonly Func<bool> _kaptionInFront;
        private readonly Func<RestartRequest, bool> _showDialog;
        private readonly Action _restart;
        private readonly object _lock = new();
        private readonly List<Entry> _entries = new();

        public RestartRouter(Func<bool> kaptionInFront, Func<RestartRequest, bool> showDialog, Action restart)
        {
            _kaptionInFront = kaptionInFront ?? throw new ArgumentNullException(nameof(kaptionInFront));
            _showDialog = showDialog ?? throw new ArgumentNullException(nameof(showDialog));
            _restart = restart ?? throw new ArgumentNullException(nameof(restart));
        }

        // Changed runs on the thread that updated the request.
        public RestartRequest Pending { get { lock (_lock) return _entries.Count == 0 ? null : _entries[^1].Request; } }

        /// <summary>A later request can cover an outstanding change on the card without settling it.</summary>
        internal bool HasPending(string tag)
        {
            lock (_lock) return _entries.Exists(e => e.Request.Tag == tag);
        }

        public bool DialogOwed { get { lock (_lock) return _entries.Exists(e => e.DialogOwed); } }

        public event Action Changed;

        public bool Request(RestartRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (!_kaptionInFront())
            {
                lock (_lock) Put(request, owed: true);
                Changed?.Invoke();
                return false;
            }
            return Present(request, owner: null);
        }

        public bool OnKaptionActivated(Window owner)
        {
            bool dropped = false;
            while (true)
            {
                RestartRequest request;
                lock (_lock)
                {
                    Entry owed = _entries.FindLast(e => e.DialogOwed);
                    if (owed == null) break;
                    request = owed.Request;
                    // Show one dialog per return to Kaption
                    // and keep outstanding reasons on the card.
                    if (request.StillApplies?.Invoke() != false)
                        foreach (Entry e in _entries) e.DialogOwed = false;
                    else
                    {
                        _entries.Remove(owed);
                        dropped = true;
                        continue;
                    }
                }
                if (dropped) Changed?.Invoke();
                return Present(request, owner);
            }
            if (dropped) Changed?.Invoke();
            return false;
        }

        public void Settle(string tag)
        {
            int removed;
            lock (_lock) removed = _entries.RemoveAll(e => tag == null || e.Request.Tag == tag);
            if (removed > 0) Changed?.Invoke();
        }

        private void Put(RestartRequest request, bool owed)
        {
            _entries.RemoveAll(e => Same(e.Request, request));
            _entries.Add(new Entry { Request = request, DialogOwed = owed });
        }

        private static bool Same(RestartRequest a, RestartRequest b) =>
            a.Tag != null || b.Tag != null ? a.Tag == b.Tag : a.Title == b.Title;

        private bool Present(RestartRequest request, Window owner)
        {
            // Choosing Later keeps the card but prevents another automatic prompt.
            lock (_lock) Put(request, owed: false);
            bool accepted;
            try { accepted = _showDialog(owner == null ? request : WithOwner(request, owner)); }
            catch
            {
                // A failed dialog is no answer. Keep the request
                // without running deferral actions that could stop translation.
                Changed?.Invoke();
                return false;
            }
            bool stillOpen;
            lock (_lock) stillOpen = _entries.Exists(e => ReferenceEquals(e.Request, request));
            // Ignore both answers if a reload settled the request while the dialog was open.
            // Either could interrupt translation.
            if (accepted && stillOpen)
            {
                _restart();
                return true;
            }
            if (!accepted && stillOpen)
            {
                try { request.OnDeferred?.Invoke(); }
                catch { /* the caller's own bookkeeping must not break the prompt */ }
            }
            Changed?.Invoke();
            return false;
        }

        private static RestartRequest WithOwner(RestartRequest r, Window owner) => new()
        {
            Title = r.Title, Body = r.Body, Details = r.Details, RestartText = r.RestartText, LaterText = r.LaterText,
            Severity = r.Severity, OnDeferred = r.OnDeferred, StillApplies = r.StillApplies, Tag = r.Tag, Owner = owner,
        };
    }
}
