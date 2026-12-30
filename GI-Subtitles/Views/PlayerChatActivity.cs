using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Services.Chat;

namespace GI_Subtitles.Views;

internal sealed partial class PlayerChatViewModel
{
    // Session-local IDs and aliases only. No message bodies or read receipts.
    private sealed class RoomActivity
    {
        private long _observed = -1;
        private long _read;
        private ChatActivityItem[] _unread = [];
        private bool _fromActivity;
        public int Count => _unread.Length;

        public bool ObserveActivity(ChatActivityItem[] items, HashSet<string> muted)
        {
            _fromActivity = true;
            return Observe(items, muted, [], 0);
        }

        public bool ObserveTranscript(ChatMessage[] history, HashSet<string> muted, string[] blocked, long through)
        {
            // Retain extra IDs only until the first transcript catches up.
            // Later snapshots must clear badges for deleted messages.
            IEnumerable<ChatActivityItem> outside = [];
            if (_fromActivity)
            {
                _fromActivity = false;
                var first = history.Select(m => m.Id).DefaultIfEmpty(long.MaxValue).Min();
                var last = history.Select(m => m.Id).DefaultIfEmpty().Max();
                outside = _unread.Where(m => m.Id < first || m.Id > last);
            }
            var items = history.Where(m => !m.Mine).Select(m => new ChatActivityItem(m.Id, m.Author));
            return Observe([.. items], [.. muted, .. blocked], outside, through);
        }

        private bool Observe(ChatActivityItem[] items, HashSet<string> hidden, IEnumerable<ChatActivityItem> outside, long through)
        {
            // Muted messages advance the arrival cursor too.
            // Revealing an old line must stay silent.
            long before = _observed;
            _observed = Math.Max(before, items.Select(m => m.Id).DefaultIfEmpty().Max());
            _read = Math.Max(_read, before < 0 ? _observed : through);
            _unread = [.. items.Concat(outside)
                .Where(m => m.Id > _read && !hidden.Contains(m.Author))
                .DistinctBy(m => m.Id).OrderByDescending(m => m.Id).Take(PlayerChatClient.MaxWindow)];
            return before >= 0 && _unread.Any(m => m.Id > before);
        }

        public void Hide(string author) => _unread = [.. _unread.Where(m => m.Author != author)];
        public bool MarkRead(long through)
        {
            if (through <= _read) return false;
            _read = through;
            _unread = [.. _unread.Where(m => m.Id > _read)];
            return true;
        }
    }

    private RoomActivity _generalActivity = new(), _partyActivity = new();
    private RoomActivity CurrentActivity => General ? _generalActivity : _partyActivity;
    private CancellationTokenSource _activity;
    private DateTimeOffset _retryActivity;
    private bool _readingTail;
    public int UnreadGeneral => _generalActivity.Count;
    public int UnreadParty => _partyActivity.Count;
    public int Unread => UnreadGeneral + UnreadParty;
    public event Action PlaySound;
    public bool BackgroundChecks
    {
        get => client.Background;
        set
        {
            if (value == client.Background) return;
            client.Background = value;
            OnPropertyChanged();
            if (!value) ResetActivity();
        }
    }

    public bool SoundEnabled
    {
        get => client.Sound;
        set { client.Sound = value; OnPropertyChanged(); }
    }

    // Each tick reads the public signal file. Every signed-in app does, so the Worker is asked only after the signal
    // changed, or now and then in case one was lost.
    public static readonly TimeSpan ActivityInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan UnchangedInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan NoSignalInterval = TimeSpan.FromMinutes(2);
    private string _signal;
    // The room whose last signal was left to the transcript on screen.
    private string _leftToTranscript;
    private string TranscriptRoom => !_visible || _paused || Editing ? null : General ? "general" : "lfg";
    private DateTimeOffset _askAnyway;
    private long DisplayedThrough => Messages.Select(m => m.Id).DefaultIfEmpty().Max();
    private bool CanRead => _visible && !_paused && Ready && !Editing && !Managing && !RosterOpen && !OnlyLooking;

    public void ReadAtEnd(bool reading, bool following = true)
    {
        // A resize can expose the current last line without opting into following future rows.
        _readingTail = reading && following;
        if (reading && CanRead && CurrentActivity.Count > 0 && CurrentActivity.MarkRead(DisplayedThrough)) NotifyActivity();
    }

    private void ObserveTranscript()
    {
        NotifyActivity(CurrentActivity.ObserveTranscript(_history, _muted, _blocked, _readingTail && CanRead ? DisplayedThrough : 0));
    }

    private void HideUnread(string author)
    {
        _generalActivity.Hide(author);
        _partyActivity.Hide(author);
        NotifyActivity();
    }

    private void NotifyActivity(bool arriving = false)
    {
        OnPropertyChanged(nameof(UnreadGeneral));
        OnPropertyChanged(nameof(UnreadParty));
        OnPropertyChanged(nameof(Unread));
        if (arriving && client.Sound) PlaySound?.Invoke();
    }

    public void ResetActivity()
    {
        _activity?.Cancel();
        _activity = null;
        _retryActivity = default;
        _askAnyway = default;
        _generalActivity = new();
        _partyActivity = new();
        NotifyActivity();
    }

    public async Task PollActivityAsync()
    {
        RefreshSession();
        if (!Enabled || !_signedIn || !client.Background || _activity != null || Busy ||
            CoolingDown(Request.Read) || DateTimeOffset.UtcNow < _retryActivity) return;

        using var request = new CancellationTokenSource();
        _activity = request;
        int revision = _revision;
        try
        {
            string signal = await client.SignalAsync(request.Token);
            // Closing the Tavern before the transcript's next read must not lose what the signal announced.
            bool missed = _leftToTranscript != null && _leftToTranscript != TranscriptRoom;
            if (signal == _signal && !missed && DateTimeOffset.UtcNow < _askAnyway) return;
            var snapshot = await client.ActivityAsync(request.Token);
            RefreshSession();
            if (request.IsCancellationRequested || !client.Background || revision != _revision) return;
            _signal = signal;
            _askAnyway = DateTimeOffset.UtcNow + (signal == null ? NoSignalInterval : UnchangedInterval);
            // While transcript polling is paused for minimization or profile editing,
            // the badge watches both rooms.
            _leftToTranscript = TranscriptRoom;
            bool general = _leftToTranscript != "general" && _generalActivity.ObserveActivity(snapshot.General, _muted);
            bool party = _leftToTranscript != "lfg" && _partyActivity.ObserveActivity(snapshot.Lfg, _muted);
            NotifyActivity(general || party);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // This timer runs during gameplay.
            // An invalid reply must never tear down the overlay.
            var error = ex as ChatException ?? new ChatException("unavailable");
            RefreshSession();
            if (request.IsCancellationRequested || revision != _revision) return;
            bool accessLost = error.Code is "unauthorized" or "forbidden" or "chat_closed";
            if (accessLost) Fail(error, Request.Read);
            _retryActivity = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(error.RetryAfter.TotalSeconds,
                accessLost ? 300 : 60, 86400));
            if (error.Code == "rate_limited" && error.RetryAfter > TimeSpan.Zero)
                _retryAt[Request.Read] = DateTimeOffset.UtcNow.AddSeconds(Math.Min(86400, error.RetryAfter.TotalSeconds));
        }
        finally
        {
            if (_activity == request) _activity = null;
        }
    }
}
