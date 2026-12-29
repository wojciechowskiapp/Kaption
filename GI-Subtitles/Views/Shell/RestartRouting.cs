using System;
using System.Collections.Generic;
using System.Windows;

namespace GI_Subtitles.Views.Shell
{
    /// <summary>A change that needs a new process to take effect, as the restart prompt and the Start card describe it.</summary>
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
        /// <summary>False once the reason is gone (the change was undone, a reload applied it); null means it still applies.</summary>
        public Func<bool> StillApplies { get; init; }
        /// <summary>What the request is about, so a reload that applied "translation" can settle it.</summary>
        public string Tag { get; init; }
        public Window Owner { get; init; }
        /// <summary>The tray notice for this request went out (or was refused for good): one at most.</summary>
        internal bool NoticeSent { get; set; }
    }

    /// <summary>
    /// Where a restart prompt goes. A prompt opens as a dialog only while one of Kaption's windows is in front: a click
    /// in Settings always is, a download that finishes after the player went back to the game never is. Otherwise the
    /// request waits: the Start card shows "restart to apply", one tray notice may follow, and the dialog opens once
    /// when a Kaption window comes to the front again, if the request still applies. Reasons are kept apart: a request
    /// with the same tag (or, without one, the same title) replaces its earlier self, and settling one tag leaves the
    /// others.
    /// </summary>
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

        /// <param name="kaptionInFront">True when the window in front belongs to Kaption.</param>
        /// <param name="showDialog">Asks the player; true when they chose to restart.</param>
        /// <param name="restart">Relaunches and exits.</param>
        public RestartRouter(Func<bool> kaptionInFront, Func<RestartRequest, bool> showDialog, Action restart)
        {
            _kaptionInFront = kaptionInFront ?? throw new ArgumentNullException(nameof(kaptionInFront));
            _showDialog = showDialog ?? throw new ArgumentNullException(nameof(showDialog));
            _restart = restart ?? throw new ArgumentNullException(nameof(restart));
        }

        /// <summary>The newest request, which the Start card shows, or null. <see cref="Changed"/> is raised on whichever thread changed it.</summary>
        public RestartRequest Pending { get { lock (_lock) return _entries.Count == 0 ? null : _entries[^1].Request; } }

        /// <summary>A later request can cover an outstanding change on the card without settling it.</summary>
        internal bool HasPending(string tag)
        {
            lock (_lock) return _entries.Exists(e => e.Request.Tag == tag);
        }

        /// <summary>A dialog still has to be shown once Kaption is in front.</summary>
        public bool DialogOwed { get { lock (_lock) return _entries.Exists(e => e.DialogOwed); } }

        public event Action Changed;

        /// <summary>True when the player chose to restart (the process is about to exit).</summary>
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

        /// <summary>A Kaption window came to the front: the newest held dialog opens now, once, if it still applies.</summary>
        public bool OnKaptionActivated(Window owner)
        {
            // The newest reason that still applies gets the dialog; one that no longer does is dropped on the way.
            bool dropped = false;
            while (true)
            {
                RestartRequest request;
                lock (_lock)
                {
                    Entry owed = _entries.FindLast(e => e.DialogOwed);
                    if (owed == null) break;
                    request = owed.Request;
                    // One dialog per return to Kaption; the card keeps every reason that is still open.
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

        /// <summary>The change no longer needs a restart (a reload applied it): its card and held dialog go; other reasons stay.</summary>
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
            // Nothing is lost on "Later": the card keeps saying so, and the dialog does not come back by itself.
            lock (_lock) Put(request, owed: false);
            bool accepted;
            try { accepted = _showDialog(owner == null ? request : WithOwner(request, owner)); }
            catch
            {
                // The dialog never opened: not an answer. The card keeps the request, and "Later"'s side effects
                // (stopping translation) do not run for a player who was asked nothing.
                Changed?.Invoke();
                return false;
            }
            bool stillOpen;
            lock (_lock) stillOpen = _entries.Exists(e => ReferenceEquals(e.Request, request));
            // Settled while the dialog was open (a reload applied the change): neither answer means anything now.
            // A restart would interrupt translation for a change that is already in; "Later" would stop it.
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
