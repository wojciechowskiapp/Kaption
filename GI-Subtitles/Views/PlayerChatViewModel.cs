using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using GI_Subtitles.Services.Chat;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Views
{
    /// <summary>Only the open view can read a transcript. The separate activity check fetches no text.</summary>
    internal sealed partial class PlayerChatViewModel(IPlayerChatClient client, PlayerChatViewModel.Cooldowns limits = null) : ObservableObject
    {
        internal sealed record HiddenPlayer(string Author, bool Blocked);
        internal sealed record ChatRow(ChatMessage Message, bool Continued, bool HasNext);
        internal sealed record PartyRow(PartyMember Member, bool Mine);
        internal sealed record GameChoice(string Id, string ShortName);
        private static readonly GameChoice AnyGame = new(null, null);
        public IReadOnlyList<GameChoice> Games { get; } =
            [AnyGame, .. GameRegistry.Current.Listed.Select(m => new GameChoice(m.Id, m.ShortName))];
        // Only hubs with a published list (landing/src/data/tiers). Use the manifest for names and art.
        public static IReadOnlyList<GameManifest> TierGames { get; } =
            [.. GameRegistry.Current.Listed.Where(m => m.Site?.Hub is "genshin-impact" or "honkai-star-rail")];
        private GameChoice _selectedGame = AnyGame;
        internal enum Request { Read, Send, Block, Report, Profile, Looking }
        // Owned by the main window. Only the deadlines cross a close/reopen, scoped to the current account.
        internal sealed class Cooldowns(Func<string> currentAccount)
        {
            private string _account;
            private readonly Dictionary<Request, DateTimeOffset> _deadlines = [];
            public Dictionary<Request, DateTimeOffset> ForCurrentAccount()
            {
                string account = currentAccount();
                if (account != _account) _deadlines.Clear();
                _account = account;
                return _deadlines;
            }
        }
        private CancellationTokenSource _session;
        private bool _visible, _paused, _signedIn, _reading;
        private bool _enabled = client.Enabled;
        private long _sessionVersion;
        private int _revision;
        private Dictionary<Request, DateTimeOffset> _retryAt = [];
        private readonly Dictionary<string, string> _drafts = [];
        private ChatProfile _editBaseline;
        private readonly HashSet<string> _muted = [];
        private ChatMessage[] _history = [];
        private PartyMember[] _party = [];
        private long _lookingUntil;
        private string[] _blocked = [];

        public bool Enabled
        {
            get => _enabled;
            set
            {
                if (Enabled == value) return;
                client.Enabled = value;
                RefreshSession();
            }
        }

        public string Room { get; private set; } = "general";
        public bool General { get => Room == "general"; set { if (value) SelectRoom("general"); } }
        public bool Party { get => Room == "lfg"; set { if (value) SelectRoom("lfg"); } }
        public bool CanSend => CanAct && !Editing && !string.IsNullOrWhiteSpace(Draft);
        public bool HasHidden => Hidden.Length > 0;
        public bool CanAct => Ready && !Busy;
        private bool CoolingDown(Request request) =>
            _retryAt.TryGetValue(request, out var until) && until > DateTimeOffset.UtcNow;

        public bool CanSwitchRoom => !Busy;
        [ObservableProperty, NotifyPropertyChangedFor(nameof(CanSend), nameof(CanAct), nameof(CanSwitchRoom))]
        public partial bool Busy { get; private set; }
        [ObservableProperty, NotifyPropertyChangedFor(nameof(CanSend), nameof(CanAct), nameof(ReadyParty))]
        public partial bool Ready { get; private set; }
        [ObservableProperty, NotifyPropertyChangedFor(nameof(CanSend), nameof(NearLimit), nameof(AtLimit))]
        public partial string Draft { get; set; } = "";
        public bool NearLimit => Draft.Length >= 210;
        public bool AtLimit => Draft.Length >= ChatText.MaxLength;
        [ObservableProperty] public partial string StateKey { get; private set; }
        [ObservableProperty] public partial string NoticeKey { get; private set; }
        [ObservableProperty] public partial string Me { get; private set; }
        [ObservableProperty] public partial bool CanWatch { get; private set; }
        public IReadOnlyList<ChatMessage> Messages { get; private set; } = [];
        public ObservableCollection<ChatRow> Rows { get; } = [];
        [ObservableProperty, NotifyPropertyChangedFor(nameof(HasHidden))]
        public partial HiddenPlayer[] Hidden { get; private set; } = [];
        [ObservableProperty] public partial bool Managing { get; set; }
        [ObservableProperty] public partial bool RosterOpen { get; set; }
        [ObservableProperty] public partial bool OnlyLooking { get; set; }
        [ObservableProperty] public partial bool Looking { get; private set; }
        [ObservableProperty] public partial string LookingGame { get; private set; }
        [ObservableProperty] public partial string LookingEnd { get; private set; }
        [ObservableProperty] public partial long NextExpiry { get; private set; }
        [ObservableProperty] public partial PartyRow[] Roster { get; private set; } = [];
        [ObservableProperty] public partial bool RosterPending { get; private set; }
        public bool ReadyParty => Ready && Party;

        // Browsing never changes what other players see. Only the opt-in below copies this selection.
        public GameChoice SelectedGame
        {
            get => _selectedGame;
            set
            {
                if (value == _selectedGame || !Games.Contains(value) || !ReadyParty || !CanAct || Editing || !Current(_revision)) return;
                SetProperty(ref _selectedGame, value);
                // The server caps each roster independently. A previous page cannot answer a new filter.
                RosterPending = true;
                _party = [];
                UpdateMessages();
                if (_reading)
                {
                    CancelSession();
                    _session = new CancellationTokenSource();
                }
                _ = PollAsync();
            }
        }

        partial void OnOnlyLookingChanged(bool value)
        {
            if (ReadyParty) UpdateMessages();
        }

        // Reply prepares a public draft. Only the display handle belongs in the message.
        public bool Reply(PartyRow row)
        {
            if (!ReadyParty || !CanAct || !RosterOpen || !Current(_revision) || row is not { Mine: false }
                || !Roster.Contains(row) || row.Member.LookingUntil <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                return false;
            var handle = ChatHandle.From(row.Member.Author);
            if (string.IsNullOrEmpty(handle.Tag)) return false;
            string prefix = $"{handle.Name} {handle.Tag}, ";
            // Return to the whole conversation so a reply stays visible even when we are not listed.
            RosterOpen = OnlyLooking = false;
            if (!Draft.StartsWith(prefix, StringComparison.Ordinal))
            {
                if (Draft.Length + prefix.Length > ChatText.MaxLength) NoticeKey = "Chat_ReplyLimit";
                else Draft = prefix + Draft;
            }
            return true;
        }

        public Task SetLookingAsync(bool looking)
        {
            if (!ReadyParty || !CanAct || looking == Looking) return Task.CompletedTask;
            string game = looking ? SelectedGame.Id : null;
            return WriteAsync(Request.Looking, ct => client.SetLookingAsync(looking, ct, game), () =>
            {
                // Keep Stop available if the write succeeded but the following snapshot is delayed.
                // The next successful read supplies the server's exact expiry.
                _lookingUntil = looking ? DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds() : 0;
                LookingGame = game;
                _history = _history.Select(m => m.Mine ? m with { LookingUntil = _lookingUntil, PartyGame = game } : m).ToArray();
                if (!looking) _party = _party.Where(p => p.Author != Me).ToArray();
                UpdateMessages();
            });
        }

        public void ExpireStatuses()
        {
            if (Ready) UpdateMessages();
        }
        [ObservableProperty] public partial ChatProfile Profile { get; private set; } = new();
        [ObservableProperty, NotifyPropertyChangedFor(nameof(CanSend))]
        public partial bool Editing { get; private set; }
        [ObservableProperty] public partial int PreviewFace { get; set; }
        [ObservableProperty] public partial int PreviewAccessory { get; set; }
        [ObservableProperty] public partial int PreviewFrame { get; set; }
        [ObservableProperty, NotifyPropertyChangedFor(nameof(PreviewMotion), nameof(Still))]
        public partial bool DisableAnimations { get; set; }
        [ObservableProperty, NotifyPropertyChangedFor(nameof(PreviewMotion), nameof(Still), nameof(CanChooseMotion))]
        public partial bool PreviewLowPower { get; set; }
        [ObservableProperty] public partial bool TrackUsage { get; set; }
        public bool Still
        {
            get => PreviewLowPower || DisableAnimations;
            set { if (!PreviewLowPower) DisableAnimations = value; }
        }
        public bool CanChooseMotion => !PreviewLowPower;
        public bool PreviewMotion => !Still;
        public bool Animations { get; private set; } = client.Animations && !client.LowPower;
        public TimeSpan PollInterval => TimeSpan.FromSeconds(client.LowPower ? 30 : 5);
        public string MemberSince { get; private set; }
        public ChatUsage Usage { get; private set; }
        public bool HasUsage => Usage is { Minutes: > 0 };
        public string Duration => !HasUsage ? "" : Usage.Minutes < 60 ? $"{Usage.Minutes} min"
            : $"{Usage.Minutes / 60} h {Usage.Minutes % 60:00} min";

        public void EditProfile()
        {
            if (!CanAct || Editing || !Current(_revision)) return;
            PreviewFace = Profile.Avatar ?? PlayerAvatar.DefaultFace(Me);
            PreviewAccessory = Profile.Accessory;
            PreviewFrame = Profile.Frame;
            _editBaseline = new(PreviewFace, PreviewAccessory, PreviewFrame);
            PreviewLowPower = client.LowPower;
            DisableAnimations = !client.Animations;
            TrackUsage = client.TrackUsage;
            Usage = client.Usage;
            NoticeKey = null;
            Editing = true;
        }

        public void RandomizeProfile()
        {
            if (!Editing || Busy) return;
            // Always show a different face. Nothing leaves the preview until Save.
            int faces = PlayerAvatar.FaceKeys.Count;
            PreviewFace = (PreviewFace + Random.Shared.Next(1, faces)) % faces;
            PreviewAccessory = Random.Shared.Next(PlayerAvatar.AccessoryKeys.Count);
            PreviewFrame = Random.Shared.Next(PlayerAvatar.FrameKeys.Count);
        }

        public void CancelProfile()
        {
            if (Busy) return;
            NoticeKey = null;
            Usage = default;
            Editing = false;
        }

        public Task SaveProfileAsync()
        {
            if (!Editing || !CanAct || !Current(_revision) ||
                PreviewFace < 0 || PreviewFace >= PlayerAvatar.FaceKeys.Count ||
                PreviewAccessory < 0 || PreviewAccessory >= PlayerAvatar.AccessoryKeys.Count ||
                PreviewFrame < 0 || PreviewFrame >= PlayerAvatar.FrameKeys.Count)
                return Task.CompletedTask;

            var next = new ChatProfile(PreviewFace, PreviewAccessory, PreviewFrame);
            void Apply()
            {
                // Low power overrides motion temporarily. Restore the user's own choice when it ends.
                if (client.LowPower != PreviewLowPower)
                {
                    client.LowPower = PreviewLowPower;
                    OnPropertyChanged(nameof(PollInterval));
                }
                if (client.Animations == DisableAnimations) client.Animations = !DisableAnimations;
                if (Animations != PreviewMotion)
                {
                    Animations = PreviewMotion;
                    OnPropertyChanged(nameof(Animations));
                }
                if (TrackUsage != client.TrackUsage) client.TrackUsage = TrackUsage;
                Usage = default;
                NoticeKey = null;
                Editing = false;
            }

            // Changing local motion preferences alone never writes a public profile.
            if (next == _editBaseline)
            {
                Apply();
                return Task.CompletedTask;
            }
            return WriteAsync(Request.Profile, ct => client.SaveProfileAsync(next, ct), () => { Profile = next; Apply(); });
        }

        partial void OnDraftChanged(string value)
        {
            if (NoticeKey is "Chat_Invalid" or "Chat_NotSent" or "Chat_Reported" or "Chat_SlowDown" or "Chat_ReplyLimit" or "Chat_LinkLimit") NoticeKey = null;
        }

        // A tab switch or minimize pauses reads without ending the conversation. A write the player
        // already requested may still finish (and clear the draft on success), but cannot trigger a read.
        public void Pause()
        {
            if (!_visible || _paused) return;
            _paused = true;
            if (_session != null && !Busy)
            {
                CancelSession();
                _session = new CancellationTokenSource();
            }
        }

        public void SetVisible(bool visible)
        {
            if (visible && _paused)
            {
                _paused = false;
                if (SessionChanged) ResetSession();
                // A closed chat ended the session: ask again, it may be open by now.
                else if (StateKey is "Chat_Closed" or "Chat_Forbidden") Restart();
                else
                {
                    ExpireStatuses();
                    _ = PollAsync();
                }
                return;
            }
            if (_visible == visible) return;
            _paused = false;
            _visible = visible;
            ResetSession();
        }

        private bool SessionChanged => _enabled != client.Enabled || _signedIn != client.IsSignedIn ||
            _sessionVersion != client.SessionVersion;

        public void RefreshSession()
        {
            if (SessionChanged) ResetSession();
        }

        public void RefreshPrivacy()
        {
            RefreshSession();
            if (!client.Background) ResetActivity();
            OnPropertyChanged(nameof(BackgroundChecks));
            OnPropertyChanged(nameof(SoundEnabled));
            if (Editing) TrackUsage = client.TrackUsage;
        }

        private void ResetSession()
        {
            if (SessionChanged || !client.Background) ResetActivity();
            _muted.Clear();
            _drafts.Clear();
            if (limits != null) _retryAt = limits.ForCurrentAccount();
            else if (_sessionVersion != client.SessionVersion || _signedIn != client.IsSignedIn) _retryAt.Clear();
            _enabled = client.Enabled;
            _signedIn = client.IsSignedIn;
            _sessionVersion = client.SessionVersion;
            OnPropertyChanged(nameof(Enabled));
            Restart();
        }

        private void SelectRoom(string room)
        {
            if (Room == room || Busy) return;
            if (SessionChanged) ResetSession();
            if (_session != null) _drafts[Room] = Draft;
            Room = room;
            OnPropertyChanged(nameof(General));
            OnPropertyChanged(nameof(Party));
            Restart();
        }

        private void Restart()
        {
            Clear();
            if (!_visible) return;
            if (!Enabled) { StateKey = "Chat_Off"; return; }
            if (!_signedIn) { StateKey = "Chat_SignIn"; return; }
            _session = new CancellationTokenSource();
            Draft = _drafts.GetValueOrDefault(Room, "");
            StateKey = CoolingDown(Request.Read) ? "Chat_SlowDown" : "Chat_Loading";
            _ = PollAsync();
        }

        private void CancelSession()
        {
            var previous = _session;
            _session = null;
            ++_revision;
            previous?.Cancel();
            previous?.Dispose();
            _reading = false;
        }

        private void Clear()
        {
            CancelSession();
            Busy = Ready = Managing = Editing = false;
            CanWatch = false;
            Draft = "";
            StateKey = NoticeKey = Me = MemberSince = null;
            Profile = new();
            Usage = default;
            _history = [];
            Messages = [];
            Rows.Clear();
            _lookingUntil = NextExpiry = 0;
            _party = [];
            Roster = [];
            Looking = RosterOpen = OnlyLooking = RosterPending = false;
            LookingEnd = LookingGame = null;
            SetProperty(ref _selectedGame, AnyGame, nameof(SelectedGame));
            _blocked = [];
            Hidden = [];
        }

        // A cancelled read can finish after a switch, a write or a sign-out. Reject it even if the transport
        // ignored cancellation. The UI dispatcher serializes state changes, including every continuation.
        private bool Current(int revision)
        {
            if (_revision != revision || _session == null) return false;
            if (!SessionChanged) return true;
            ResetSession();
            return false;
        }

        public async Task PollAsync()
        {
            if (!_visible || _paused) return;
            if (SessionChanged) { ResetSession(); return; }
            if (_session == null || _reading || Busy || Editing || CoolingDown(Request.Read)) return;

            var revision = _revision;
            _reading = true;
            try
            {
                var snapshot = await client.ReadAsync(Room, _session.Token, SelectedGame.Id);
                if (!Current(revision) || snapshot.Room != Room) return;
                Me = snapshot.Me;
                CanWatch = snapshot.CanWatch;
                Profile = snapshot.Profile ?? new();
                MemberSince = ChatParticipant.FormatMonth(snapshot.MemberSince);
                _history = snapshot.Messages;
                _lookingUntil = snapshot.LookingUntil;
                LookingGame = snapshot.PartyGame;
                _party = snapshot.Party ?? [];
                RosterPending = false;
                _blocked = snapshot.Blocked;
                Ready = true;
                if (NoticeKey is "Chat_Offline" or "Chat_SlowDown") NoticeKey = null;
                UpdateMessages();
                ObserveTranscript();
            }
            catch (Exception ex)
            {
                if (Current(revision)) Fail(ex, Request.Read);
            }
            finally
            {
                if (revision == _revision) _reading = false;
            }
        }

        private void UpdateMessages()
        {
            var hidden = _blocked.Union(_muted).ToHashSet();
            var players = hidden.Select(a => new HiddenPlayer(a, _blocked.Contains(a))).ToArray();
            if (!Hidden.SequenceEqual(players)) Hidden = players;
            if (!HasHidden) Managing = false;
            // Being signed in never implies looking for a party. Expire opt-ins locally even during an outage.
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Looking = _lookingUntil > now && _lookingUntil <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();
            if (!Looking) LookingGame = null;
            LookingEnd = Looking ? DateTimeOffset.FromUnixTimeMilliseconds(_lookingUntil).LocalDateTime.ToString("HH:mm") : null;
            bool Matches(string game) => SelectedGame.Id == null || SelectedGame.Id == game;
            var roster = _party.Where(p => p.LookingUntil > now && Matches(p.PartyGame) && !hidden.Contains(p.Author))
                .Select(p => new PartyRow(p, p.Author == Me)).ToArray();
            if (!Roster.SequenceEqual(roster)) Roster = roster;
            var visible = _history.Where(m => m.Mine || !hidden.Contains(m.Author))
                .Where(m => !Party || !OnlyLooking || m.LookingUntil > now && Matches(m.PartyGame))
                .Select(m => m.LookingUntil > now || m.LookingUntil == 0 && m.PartyGame == null
                    ? m : m with { LookingUntil = 0, PartyGame = null }).ToArray();
            NextExpiry = roster.Select(p => p.Member.LookingUntil).Concat(visible.Select(m => m.LookingUntil))
                .Append(_lookingUntil).Where(t => t > now).DefaultIfEmpty().Min();
            StateKey = visible.Length > 0 ? null : Party && OnlyLooking ? "Chat_EmptyFilter" :
                Party ? "Chat_EmptyParty" : "Chat_EmptyGeneral";
            if (Messages.SequenceEqual(visible)) return;

            // A new line, expiry or moderation normally changes only one row. Keep the others (including
            // keyboard focus or an open menu) instead of rebuilding the entire transcript on every poll.
            var ids = visible.Select(m => m.Id).ToHashSet();
            for (int i = Rows.Count - 1; i >= 0; i--)
                if (!ids.Contains(Rows[i].Message.Id)) Rows.RemoveAt(i);
            for (int i = 0; i < visible.Length; i++)
            {
                var row = new ChatRow(visible[i], i > 0 && GroupTogether(visible[i - 1], visible[i]),
                    i + 1 < visible.Length && GroupTogether(visible[i], visible[i + 1]));
                if (i == Rows.Count || Rows[i].Message.Id != visible[i].Id) Rows.Insert(i, row);
                else if (Rows[i] != row) Rows[i] = row;
                visible[i] = Rows[i].Message;
            }
            while (Rows.Count > visible.Length) Rows.RemoveAt(Rows.Count - 1);
            Messages = visible;
        }

        internal static bool GroupTogether(ChatMessage previous, ChatMessage current) =>
            previous.Author == current.Author && previous.Mine == current.Mine &&
            current.CreatedAt >= previous.CreatedAt && current.CreatedAt - previous.CreatedAt <= TimeSpan.FromMinutes(3) &&
            current.CreatedAt.LocalDateTime.Date == previous.CreatedAt.LocalDateTime.Date;

        private bool CanModerate(ChatMessage message) =>
            CanAct && message is { Mine: false } && Messages.Contains(message);

        public void Mute(ChatMessage message)
        {
            if (!CanModerate(message)) return;
            _muted.Add(message.Author);
            HideUnread(message.Author);
            UpdateMessages();
        }

        public Task BlockAsync(ChatMessage message) => !CanModerate(message) ? Task.CompletedTask :
            ChangeBlockAsync(message.Author, true);

        public Task RestoreAsync(HiddenPlayer player)
        {
            if (!CanAct || !Hidden.Contains(player)) return Task.CompletedTask;
            if (player.Blocked) return ChangeBlockAsync(player.Author, false);
            _muted.Remove(player.Author);
            UpdateMessages();
            return Task.CompletedTask;
        }

        private Task ChangeBlockAsync(string author, bool block) =>
            WriteAsync(Request.Block, ct => client.BlockAsync(author, block, ct), () =>
            {
                _muted.Remove(author);
                if (block) HideUnread(author);
                _blocked = block ? [.. _blocked, author] : _blocked.Where(a => a != author).ToArray();
                UpdateMessages();
            });

        public Task ReportAsync(ChatMessage message) => !CanModerate(message) ? Task.CompletedTask :
            WriteAsync(Request.Report, ct => client.ReportAsync(message.Id, ct), () => NoticeKey = "Chat_Reported");

        public async Task<bool> SendAsync()
        {
            if (!CanSend) return false;
            string draft = Draft, text = draft.Trim();
            if (!ChatText.IsValid(text))
            {
                NoticeKey = "Chat_Invalid";
                return false;
            }
            bool sent = false;
            await WriteAsync(Request.Send, ct => client.SendAsync(Room, text, ct), () =>
            {
                sent = true;
                if (Draft == draft) Draft = "";
            });
            return sent;
        }

        public void InsertLink(string link)
        {
            if (!CanAct || Editing || !Current(_revision) || link == null ||
                ChatText.PublicLink().Match(link) is not { Success: true } match || match.Length != link.Length) return;
            string next = string.IsNullOrWhiteSpace(Draft) ? link : Draft.TrimEnd() + " " + link;
            if (next.Length > ChatText.MaxLength) NoticeKey = "Chat_LinkLimit";
            else Draft = next;
        }

        private async Task WriteAsync(Request request, Func<CancellationToken, Task> write, Action success)
        {
            if (!Current(_revision)) return;
            if (CoolingDown(request)) { NoticeKey = LimitMessage(request); return; }
            // The session has only one active read and no write while CanAct is true.
            // Retire that request before starting the write and its subsequent refresh.
            if (_reading)
            {
                CancelSession();
                _session = new CancellationTokenSource();
            }
            var revision = ++_revision;
            Busy = true;
            NoticeKey = null;
            try
            {
                await write(_session.Token);
                if (!Current(revision)) return;
                success();
            }
            catch (Exception ex)
            {
                if (Current(revision)) Fail(ex, request);
                return;
            }
            finally
            {
                if (revision == _revision) Busy = false;
            }
            if (request != Request.Report) await PollAsync();
        }

        private static string LimitMessage(Request request) => request == Request.Report ? "Chat_ReportLimit" : "Chat_SlowDown";

        private void Fail(Exception error, Request request)
        {
            var failure = error as ChatException;
            if (failure?.Code is "unauthorized" or "chat_closed" || failure?.Code == "forbidden" && request == Request.Read)
            {
                ResetActivity();
                _muted.Clear();
                _drafts.Clear();
                Clear();
                StateKey = failure.Code switch
                {
                    "chat_closed" => "Chat_Closed",
                    "forbidden" => "Chat_Forbidden",
                    _ => "Chat_SignIn"
                };
                return;
            }
            if (failure?.RetryAfter > TimeSpan.Zero)
                _retryAt[request] = DateTimeOffset.UtcNow.AddSeconds(Math.Min(86400, failure.RetryAfter.TotalSeconds));
            string key = failure?.Code switch
            {
                "rate_limited" => LimitMessage(request),
                "email_unverified" => "Chat_Verify",
                "chat_muted" => "Chat_Muted",
                "block_limit" => "Chat_BlockLimit",
                "invalid" when request == Request.Send => "Chat_Invalid",
                _ when request == Request.Send => "Chat_NotSent",
                _ when request == Request.Read => "Chat_Offline",
                _ => "Chat_Failed",
            };
            if (!Ready) StateKey = key;
            else NoticeKey = key;
        }
    }
}
