using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using GI_Subtitles.Services.Chat;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Views;
using GI_Subtitles.Views.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    [TestClass]
    public sealed class PlayerChatViewTests
    {
        private sealed class Client : IPlayerChatClient
        {
            public bool IsSignedIn { get; set; } = true;
            public bool Enabled { get; set; } = true;
            public bool Background { get; set; }
            public bool Sound { get; set; }
            public int ActivityReads;
            public string Signal;
            public Task<string> SignalAsync(CancellationToken ct) => Task.FromResult(Signal ?? $"{++_signals}");
            private int _signals;
            public Task<ChatActivity> Activity = Task.FromResult(new ChatActivity([], []));
            public Task<ChatActivity> ActivityAsync(CancellationToken ct)
            {
                ++ActivityReads;
                LastToken = ct;
                return Activity;
            }
            public long SessionVersion { get; set; }
            public int Reads;
            public CancellationToken LastToken;
            public CancellationToken SendToken;
            public Task<ChatSnapshot> Pending;
            public Task Send = Task.CompletedTask;
            public Task Report = Task.CompletedTask;
            public ChatProfile Profile = new(8, 2);
            public bool Animations { get; set; } = true;
            public bool LowPower { get; set; }
            public bool TrackUsage { get; set; } = true;
            public ChatUsage Usage { get; set; } = new(192, 3, 2026);
            public int Saved;
            public bool WithParty;
            public bool CanWatch;
            public bool WithFollowUps;
            public long LookingUntil;
            public string LookingGame;
            public string LastFilter;
            public int LookingWrites;
            public List<(string, string)> Sent = [];
            public List<string> Blocked = [];
            public List<long> Reports = [];

            public ChatSnapshot SnapshotFor(string room)
            {
                var t = new DateTimeOffset(2026, 12, 16, 18, 30, 0, TimeSpan.Zero);
                if (room == "general" && WithFollowUps)
                {
                    return new(room, "Player-C2B71CAF8A66",
                    [
                        new(1, "Player-813A93F27451", "Hej! Kto gra dziś na EU?", t, false, 6, 1, 2)
                            { Games = ["genshin", "starrail"], MemberSince = "2025-05" },
                        new(2, "Player-813A93F27451", "Został mi jeden teleport w Natlanie.", t.AddSeconds(12), false, 6, 1, 2),
                        new(3, "Player-3A482D4E6024", "I can join in 15 minutes!", t.AddMinutes(1), false, 3, 3, 1),
                        new(4, "Player-C2B71CAF8A66", "Też wchodzę! Już odpalam grę.", t.AddMinutes(2), true, Profile.Avatar, Profile.Accessory, Profile.Frame),
                        new(5, "Player-C2B71CAF8A66", "Gdzie się spotykamy?", t.AddMinutes(2).AddSeconds(16), true, Profile.Avatar, Profile.Accessory, Profile.Frame),
                        new(6, "Player-7F20407EE7C6", "Meet at the stadium? 👋", t.AddMinutes(4), false, 9, 4, 3),
                        new(7, "Player-813A93F27451", "Pasuje, widzimy się za kwadrans!", t.AddMinutes(5), false, 6, 1, 2)
                    ], [.. Blocked], Profile, "2025-05");
                }
                if (room == "lfg" && WithParty)
                {
                    long active = DateTimeOffset.UtcNow.AddMinutes(25).ToUnixTimeMilliseconds();
                    if (WithFollowUps)
                        return new(room, "Player-C2B71CAF8A66",
                        [
                            new(8, "Player-3A182D4E6024", "Genshin · EU · 2/4", t, false, 3, 3, 1, active, "genshin"),
                            new(9, "Player-3A182D4E6024", "Kto na kilka rund po artefakty?", t.AddSeconds(12), false, 3, 3, 1, active, "genshin"),
                            new(10, "Player-7F20407EE7C6", "Count me in. I can bring Kokomi!", t.AddMinutes(1), false, 9, 4, 3),
                            new(11, "Player-C2B71CAF8A66", "O której zaczynacie?", t.AddMinutes(2), true, Profile.Avatar, Profile.Accessory, Profile.Frame, LookingUntil, LookingGame),
                            new(12, "Player-414A93F27451", "Za 10 minut. Jeszcze jedno miejsce!", t.AddMinutes(3), false, 6, 1, 2, active)
                        ], [.. Blocked], Profile, "2025-05", LookingUntil,
                        [
                            new("Player-3A182D4E6024", 3, 3, 1, active, "genshin"),
                            new("Player-414A93F27451", 6, 1, 2, active),
                            .. LookingUntil == 0 ? Array.Empty<PartyMember>() :
                                [new PartyMember("Player-C2B71CAF8A66", Profile.Avatar, Profile.Accessory, Profile.Frame, LookingUntil, LookingGame)]
                        ], LookingGame);
                    return new(room, "Player-C2B71CAF8A66",
                    [
                        new(8, "Player-3A182D4E6024", "EU · Genshin · 2/4", t, false, 3, 3, 1, active, "genshin"),
                        new(9, "Player-7F20407EE7C6", "Mogę pomóc wieczorem!", t.AddMinutes(3), false, 9, 4, 3, 1, "genshin"),
                        new(10, "Player-414A93F27451", "WuWa EU?", t.AddMinutes(5), false, 6, 1, 2, active, "wuwa"),
                    ], [.. Blocked], Profile, "2025-05", LookingUntil,
                    [
                        new("Player-3A182D4E6024", 3, 3, 1, active, "genshin"),
                        new("Player-7F20407EE7C6", 9, 4, 3, 1),
                        new("Player-414A93F27451", 6, 1, 2, active, "wuwa")
                    ], LookingGame);
                }
                return new(room, "Player-C2B71CAF8A66", room == "lfg" ? [] :
                [
                    new(1, "Player-81DA93F27451", "Hej! Kto dziś gra na EU?", t, false, 6, 1, 2),
                    new(2, "Player-3A182D4E6024", "Hi! I’m free in 15 minutes. What are you playing?", t.AddMinutes(1), false, 3, 3, 1),
                    new(3, "Player-81DA93F27451", "Genshin. Chcemy razem pozwiedzać nowy region.", t.AddMinutes(2), false, 6, 1, 2),
                    new(4, "Player-C2B71CAF8A66", "Też chętnie dołączę!", t.AddMinutes(3), true, Profile.Avatar, Profile.Accessory, Profile.Frame),
                    new(5, "Player-7F20407EE7C6", "See you in the Party room 👋", t.AddMinutes(5), false, 9, 4, 3)
                ], [.. Blocked], Profile, "2025-05");
            }

            public Task<ChatSnapshot> ReadAsync(string room, CancellationToken ct, string game = null)
            {
                ++Reads;
                LastFilter = game;
                LastToken = ct;
                return Pending ?? Task.FromResult(SnapshotFor(room) with { CanWatch = CanWatch });
            }

            public Task SendAsync(string room, string text, CancellationToken ct)
            {
                SendToken = ct;
                Sent.Add((room, text));
                return Send;
            }

            public Task BlockAsync(string author, bool blocked, CancellationToken ct)
            {
                if (blocked) Blocked.Add(author); else Blocked.Remove(author);
                return Task.CompletedTask;
            }

            public Task ReportAsync(long id, CancellationToken ct)
            {
                Reports.Add(id);
                return Report;
            }

            public Task SaveProfileAsync(ChatProfile profile, CancellationToken ct)
            {
                ++Saved;
                Profile = profile;
                return Task.CompletedTask;
            }

            public Task SetLookingAsync(bool looking, CancellationToken ct, string game = null)
            {
                ++LookingWrites;
                LookingGame = game;
                LookingUntil = looking ? DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds() : 0;
                return Task.CompletedTask;
            }
        }

        [TestMethod]
        public async Task AShorterTranscriptOnlyReconcilesAndReadsTheRangeItCanShow()
        {
            var client = new Client { Background = true, Sound = true };
            var vm = new PlayerChatViewModel(client);
            int sounds = 0;
            vm.PlaySound += () => sounds++;
            await vm.PollActivityAsync();
            var snapshot = client.SnapshotFor("general");
            var first = snapshot.Messages[0];
            var activity = Enumerable.Range(1, 80).Select(id => new ChatActivityItem(id, first.Author)).ToArray();
            client.Activity = Task.FromResult(new ChatActivity(activity, []));
            await vm.PollActivityAsync();
            Assert.AreEqual(80, vm.UnreadGeneral);
            // The transcript is behind the background check and message 35 has been removed.
            client.Pending = Task.FromResult(snapshot with
            {
                Messages = [.. activity.Where(m => m.Id is >= 21 and <= 70 and not 35).Select(m => first with { Id = m.Id })]
            });
            vm.SetVisible(true);
            Assert.AreEqual(79, vm.UnreadGeneral, "Older and newer messages outside the transcript are still unread.");
            vm.ReadAtEnd(true);
            Assert.AreEqual(10, vm.UnreadGeneral, "The transcript ended at 70, not 80.");
            vm.Pause();
            client.Activity = Task.FromResult(new ChatActivity(activity[70..79], []));
            await vm.PollActivityAsync();
            Assert.AreEqual(9, vm.UnreadGeneral, "A complete activity snapshot can retire a removed message.");
            vm.SetVisible(true);
            Assert.AreEqual(9, vm.UnreadGeneral, "The first transcript may still be behind.");
            await vm.PollAsync();
            Assert.AreEqual(0, vm.UnreadGeneral, "A subsequent refresh confirms that these lines are no longer in the room.");
            Assert.AreEqual(1, sounds, "Reconciliation must not announce old messages again.");
        }

        [TestMethod]
        public async Task RefreshRetiresUnreadMessagesRemovedAtTheEdgeOfTheTranscript()
        {
            var client = new Client();
            var vm = new PlayerChatViewModel(client);
            vm.SetVisible(true);
            var room = client.SnapshotFor("general");
            var first = room.Messages[0];
            client.Pending = Task.FromResult(room with { Messages = [.. room.Messages, first with { Id = 11 }] });
            await vm.PollAsync();
            Assert.AreEqual(1, vm.Unread);
            client.Pending = Task.FromResult(room);
            await vm.PollAsync();
            Assert.AreEqual(0, vm.Unread, "Moderation removed the newest unread message.");
            client.Pending = Task.FromResult(room with { Messages = [first with { Id = 12 }] });
            await vm.PollAsync();
            Assert.AreEqual(1, vm.Unread);
            client.Pending = Task.FromResult(room with { Messages = [] });
            await vm.PollAsync();
            Assert.AreEqual(0, vm.Unread, "An empty room must not leave a badge.");
        }

        [TestMethod]
        public async Task UnmutingDoesNotAlertForMessagesAlreadyObservedWhileMuted()
        {
            var client = new Client { Background = true, Sound = true };
            var vm = new PlayerChatViewModel(client);
            int sounds = 0;
            vm.PlaySound += () => sounds++;
            vm.SetVisible(true);
            var first = vm.Messages[0];
            vm.Mute(first);
            vm.Pause();
            ChatActivityItem muted = new(6, first.Author);
            client.Activity = Task.FromResult(new ChatActivity([muted], []));
            await vm.PollActivityAsync();
            Assert.AreEqual(0, vm.Unread);
            vm.SetVisible(true);
            await vm.RestoreAsync(vm.Hidden.Single());
            vm.Pause();
            await vm.PollActivityAsync();
            Assert.AreEqual(0, sounds, "Unmuting is not a new message.");
            client.Activity = Task.FromResult(new ChatActivity([muted, new(7, first.Author)], []));
            await vm.PollActivityAsync();
            Assert.AreEqual(1, sounds);
        }

        [TestMethod]
        public async Task BackgroundBadgeNeverLoadsChatOrAlertsForOldOrOtherAccountsMessages()
        {
            var client = new Client { Sound = true };
            var vm = new PlayerChatViewModel(client);
            int sounds = 0;
            vm.PlaySound += () => sounds++;
            ChatActivityItem previous = new(1, "PeachKit");
            client.Activity = Task.FromResult(new ChatActivity([previous], []));
            await vm.PollActivityAsync();
            Assert.AreEqual(0, client.ActivityReads, "The closed chat must remain offline without explicit opt-in.");
            vm.BackgroundChecks = true;
            await vm.PollActivityAsync();
            Assert.AreEqual(0, vm.Unread);
            Assert.AreEqual(0, sounds, "The initial activity snapshot must be silent.");
            client.Activity = Task.FromResult(new ChatActivity([previous, new(2, "DuskMoth")], [new(3, "SunnyWolf")]));
            await vm.PollActivityAsync();
            await vm.PollActivityAsync();
            Assert.AreEqual(2, vm.Unread);
            Assert.AreEqual(1, sounds);
            await vm.PollAsync();
            Assert.AreEqual(0, client.Reads);
            vm.SetVisible(true);
            vm.ReadAtEnd(true);
            Assert.AreEqual(1, client.Reads, "opening the window reads General once");
            Assert.AreEqual(1, vm.Unread, "Party stays unread while reading General");
            vm.Draft = "Later";
            vm.Pause();
            client.Activity = Task.FromResult(new ChatActivity([new(100, "DuskMoth")], [new(3, "SunnyWolf")]));
            await vm.PollActivityAsync();
            Assert.AreEqual(2, vm.Unread, "A minimized Tavern still counts new messages when opted in.");
            Assert.AreEqual(1, client.Reads, "The badge must not fetch a hidden transcript.");
            Assert.AreEqual("Later", vm.Draft);
            vm.SetVisible(false);
            var stale = new TaskCompletionSource<ChatActivity>();
            client.Activity = stale.Task;
            var checking = vm.PollActivityAsync();
            client.SessionVersion++;
            int beforeSwitch = sounds;
            stale.SetResult(new ChatActivity([], [new(4, "SunnyWolf")]));
            await checking;
            Assert.AreEqual(0, vm.Unread);
            Assert.AreEqual(beforeSwitch, sounds, "A previous account must not sound an alert.");
            int reads = client.ActivityReads;
            vm.Enabled = false;
            await vm.PollActivityAsync();
            vm.Enabled = true;
            client.Background = false;
            await vm.PollActivityAsync();
            Assert.AreEqual(reads, client.ActivityReads);

            vm.BackgroundChecks = true;
            client.Activity = Task.FromException<ChatActivity>(new InvalidOperationException("Bad response charset"));
            await vm.PollActivityAsync();
            await vm.PollActivityAsync();
            Assert.AreEqual(reads + 1, client.ActivityReads, "Malformed background replies must back off while gameplay continues.");
        }

        [TestMethod]
        public async Task TheBadgeAsksTheServerOnlyAfterTheSignalChanged()
        {
            var client = new Client { Background = true, Signal = "1" };
            var vm = new PlayerChatViewModel(client);
            for (int i = 0; i < 5; i++) await vm.PollActivityAsync();
            Assert.AreEqual(1, client.ActivityReads);
            client.Signal = "2";
            client.Activity = Task.FromResult(new ChatActivity([new(1, "DuskMoth")], []));
            await vm.PollActivityAsync();
            await vm.PollActivityAsync();
            Assert.AreEqual(2, client.ActivityReads);
            Assert.AreEqual(1, vm.Unread);

            // Announced while General was on screen, not yet in its transcript when the player closed the window.
            client = new Client { Background = true, Signal = "1" };
            vm = new PlayerChatViewModel(client);
            await vm.PollActivityAsync();
            vm.SetVisible(true);
            vm.ReadAtEnd(true);
            client.Signal = "2";
            client.Activity = Task.FromResult(new ChatActivity([new(100, "DuskMoth")], []));
            for (int i = 0; i < 3; i++) await vm.PollActivityAsync();
            Assert.AreEqual(2, client.ActivityReads, "an open Tavern asks once per signal too");
            Assert.AreEqual(0, vm.Unread);
            vm.SetVisible(false);
            for (int i = 0; i < 3; i++) await vm.PollActivityAsync();
            Assert.AreEqual(3, client.ActivityReads);
            Assert.AreEqual(1, vm.Unread);
        }

        [TestMethod]
        public async Task OptOutVisibilityAndIdentityGateReadsAndWrites()
        {
            var client = new Client { Enabled = false, IsSignedIn = false };
            var vm = new PlayerChatViewModel(client);
            vm.SetVisible(true);
            Assert.AreEqual("Chat_Off", vm.StateKey);
            vm.Enabled = true;
            Assert.IsTrue(client.Enabled);
            Assert.AreEqual("Chat_SignIn", vm.StateKey);
            Assert.AreEqual(0, client.Reads);

            client.IsSignedIn = true;
            await vm.PollAsync();
            var message = vm.Messages[0];
            vm.Draft = "abc";
            vm.RefreshSession();
            await vm.PollAsync();
            Assert.AreSame(message, vm.Messages[0]);
            Assert.AreEqual("abc", vm.Draft);
            client.SessionVersion++;
            await vm.SendAsync();
            Assert.AreEqual(0, client.Sent.Count);
            Assert.AreEqual("", vm.Draft);
            var token = client.LastToken;
            vm.Enabled = false;
            Assert.IsTrue(token.IsCancellationRequested);
            Assert.AreEqual(0, vm.Messages.Count);
            Assert.IsNull(vm.Me);
            vm.SetVisible(false);
            int reads = client.Reads;
            vm.Enabled = true;
            await vm.PollAsync();
            Assert.AreEqual(reads, client.Reads);
        }

        [TestMethod]
        public async Task AReadFromThePreviousRoomCannotRepopulateTheTranscript()
        {
            var pending = new TaskCompletionSource<ChatSnapshot>();
            var client = new Client();
            var vm = new PlayerChatViewModel(client);
            vm.SetVisible(true);
            vm.Draft = "General draft";
            client.Pending = pending.Task;
            var poll = vm.PollAsync();
            var token = client.LastToken;
            client.Pending = null;
            vm.Party = true;
            Assert.IsTrue(token.IsCancellationRequested);
            pending.SetResult(client.SnapshotFor("general"));
            await poll;
            Assert.IsTrue(vm.Party);
            Assert.AreEqual(0, vm.Messages.Count);
            Assert.AreEqual("Chat_EmptyParty", vm.StateKey);
            Assert.AreEqual("", vm.Draft);
            vm.Draft = "  EU?  ";
            vm.General = true;
            Assert.AreEqual("General draft", vm.Draft);
            vm.Party = true;
            await vm.SendAsync();
            Assert.AreEqual(("lfg", "EU?"), client.Sent.Single());
            Assert.AreEqual("", vm.Draft);
            client.SessionVersion++;
            vm.General = true;
            Assert.AreEqual("", vm.Draft);
        }

        [TestMethod]
        public async Task ASecondSendIsIgnoredAndACompletionCannotClearANewerDraft()
        {
            var pending = new TaskCompletionSource();
            var client = new Client { Send = pending.Task };
            var vm = new PlayerChatViewModel(client);
            vm.SetVisible(true);
            var slowRead = new TaskCompletionSource<ChatSnapshot>();
            client.Pending = slowRead.Task;
            var poll = vm.PollAsync();
            var token = client.LastToken;
            client.Pending = null;
            vm.Draft = "EU?";
            var first = vm.SendAsync();
            Assert.IsTrue(token.IsCancellationRequested);
            slowRead.SetResult(client.SnapshotFor("general"));
            await poll;
            await vm.SendAsync();
            Assert.AreEqual(1, client.Sent.Count);
            vm.Draft = "Anyone on EU?";
            pending.SetResult();
            await first;
            Assert.AreEqual("Anyone on EU?", vm.Draft);
            Assert.IsTrue(vm.CanSend);
        }

        [TestMethod]
        public async Task RollingHistoryRetainsUnchangedRowsWhileRemovingExpiredMessages()
        {
            var client = new Client();
            var vm = new PlayerChatViewModel(client);
            vm.SetVisible(true);
            var unchanged = vm.Messages[2];
            var snapshot = client.SnapshotFor("general");
            var next = snapshot.Messages[0] with { Id = 6, Text = "OK!" };
            client.Pending = Task.FromResult(snapshot with { Messages = [.. snapshot.Messages.Skip(1), next] });
            await vm.PollAsync();
            Assert.AreSame(unchanged, vm.Messages[1]);
            Assert.AreSame(next, vm.Messages.Last());
            Assert.IsFalse(vm.Messages.Any(m => m.Id == 1));
        }

        [TestMethod]
        public async Task InvalidAndFailedMessagesKeepTheDraftAndAuthLossClearsEverything()
        {
            var client = new Client();
            var vm = new PlayerChatViewModel(client);
            vm.SetVisible(true);
            foreach (var bad in new[]
            {
                "https://example.com", "x\ny", new string('a', 241),
                "https://kaption.one.evil.test/guides/",
                "https://kaption.one/guides/silver-palace/unknown/",
                "https://kaption.one/pl/poradniki/?kaption_lang=pl&next=elsewhere"
            })
            {
                vm.Draft = bad;
                await vm.SendAsync();
                Assert.AreEqual("Chat_Invalid", vm.NoticeKey);
            }
            Assert.AreEqual(0, client.Sent.Count);
            vm.Draft = "Build";
            vm.InsertLink("https://kaption.one.evil.test/my-build/");
            Assert.AreEqual("Build", vm.Draft);
            const string page = "https://kaption.one/pl/postacie/genshin-impact/kokomi/";
            vm.InsertLink(page);
            const string guides = "https://kaption.one/guides/";
            const string quest = "https://kaption.one/pl/poradniki/silver-palace/reliving-the-past/?kaption_lang=pl";
            vm.InsertLink(guides);
            vm.InsertLink(quest);
            const string draft = $"Build {page} {guides} {quest}";
            Assert.AreEqual(draft, vm.Draft);
            Assert.AreEqual(0, client.Sent.Count, "Choosing a link must never publish a draft.");
            await vm.SendAsync();
            Assert.AreEqual(draft, client.Sent.Single().Item2);
            // Switching away during a send must neither lose a failed draft nor leave a sent one to resend.
            vm.Draft = "EU?";
            foreach (bool succeeds in new[] { false, true })
            {
                var pending = new TaskCompletionSource();
                client.Send = pending.Task;
                int readsBeforeSend = client.Reads, sends = client.Sent.Count;
                var sending = vm.SendAsync();
                Assert.AreEqual(sends + 1, client.Sent.Count);
                vm.Pause();
                Assert.IsFalse(client.SendToken.IsCancellationRequested);
                if (succeeds) pending.SetResult();
                else pending.SetException(new ChatException("unavailable"));
                await sending;
                Assert.AreEqual(readsBeforeSend, client.Reads, "A completed send must not refresh an inactive tab.");
                vm.SetVisible(true);
                Assert.AreEqual(succeeds ? "" : "EU?", vm.Draft);
                if (!succeeds) Assert.AreEqual("Chat_NotSent", vm.NoticeKey);
                Assert.AreEqual(sends + 1, client.Sent.Count, "Returning must not retry a send automatically.");
            }
            vm.Draft = "Private";
            client.Pending = Task.FromException<ChatSnapshot>(new ChatException("unauthorized"));
            await vm.PollAsync();
            Assert.AreEqual("Chat_SignIn", vm.StateKey);
            Assert.IsFalse(vm.CanSend);
            Assert.AreEqual(0, vm.Messages.Count);
            Assert.AreEqual("", vm.Draft);

            client.Pending = null;
            client.WithParty = client.CanWatch = true;
            vm.Party = true;
            Assert.IsTrue(vm.CanWatch && vm.Roster.Length > 0);
            client.Pending = Task.FromException<ChatSnapshot>(new ChatException("chat_closed"));
            await vm.PollAsync();
            Assert.IsFalse(vm.Ready || vm.CanWatch || vm.Roster.Length > 0 || vm.Messages.Count > 0);
            int reads = client.Reads;
            await vm.PollAsync();
            Assert.AreEqual(reads, client.Reads);
            client.Pending = null;
            vm.Pause();
            vm.SetVisible(true);
            await vm.PollAsync();
            Assert.IsTrue(vm.Ready);

            // Editing pauses transcript reads. A revoked session can surface first on the badge request.
            client.Pending = null;
            vm.General = true;
            vm.Draft = "EU?";
            vm.BackgroundChecks = true;
            vm.EditProfile();
            Assert.IsTrue(vm.Editing && vm.Messages.Count > 0);
            client.Activity = Task.FromException<ChatActivity>(new ChatException("unauthorized"));
            await vm.PollActivityAsync();
            Assert.IsFalse(vm.Ready || vm.Editing || vm.CanWatch || vm.Messages.Count > 0);
            Assert.AreEqual("", vm.Draft);
        }

        [TestMethod]
        public async Task MuteIsLocalBlockIsReversibleAndReportsUseTheMessageId()
        {
            var client = new Client();
            var vm = new PlayerChatViewModel(client);
            vm.SetVisible(true);
            var me = vm.Messages.Single(m => m.Mine);
            await vm.ReportAsync(me);
            await vm.BlockAsync(me);
            Assert.AreEqual(0, client.Reports.Count);
            var target = vm.Messages[0];
            await vm.ReportAsync(target);
            Assert.AreEqual(target.Id, client.Reports.Single());
            vm.Mute(target);
            await vm.PollAsync();
            Assert.IsFalse(vm.Messages.Any(m => m.Author == target.Author));
            Assert.AreEqual(0, client.Blocked.Count);
            await vm.RestoreAsync(vm.Hidden.Single());
            Assert.IsTrue(vm.Messages.Contains(target));
            await vm.BlockAsync(target);
            Assert.AreEqual(target.Author, client.Blocked.Single());
            Assert.IsFalse(vm.Messages.Contains(target));
            await vm.RestoreAsync(vm.Hidden.Single());
            Assert.IsTrue(vm.Messages.Contains(target));
        }

        [TestMethod]
        public async Task SendRestrictionsAndDailyReportLimitsNeverSilenceOtherActions()
        {
            var client = new Client
            {
                Send = Task.FromException(new ChatException("email_unverified")),
                Report = Task.FromException(new ChatException("rate_limited", TimeSpan.FromDays(1)))
            };
            string account = "one";
            var limits = new PlayerChatViewModel.Cooldowns(() => account);
            var vm = new PlayerChatViewModel(client, limits);
            vm.SetVisible(true);
            vm.Draft = "EU?";
            await vm.SendAsync();
            Assert.AreEqual("Chat_Verify", vm.NoticeKey);
            Assert.IsTrue(vm.Ready);
            await vm.ReportAsync(vm.Messages[0]);
            await vm.ReportAsync(vm.Messages[0]);
            Assert.AreEqual(1, client.Reports.Count);
            Assert.AreEqual("Chat_ReportLimit", vm.NoticeKey);
            await vm.PollAsync();
            Assert.AreEqual(2, client.Reads);
            await vm.BlockAsync(vm.Messages[0]);
            Assert.AreEqual(1, client.Blocked.Count);
            vm.Party = true;
            Assert.AreEqual("Chat_EmptyParty", vm.StateKey);

            vm.SetVisible(false);
            var reopened = new PlayerChatViewModel(client, limits);
            reopened.SetVisible(true);
            await reopened.ReportAsync(reopened.Messages[0]);
            Assert.AreEqual(1, client.Reports.Count);
            account = "two";
            client.SessionVersion++;
            reopened.RefreshSession();
            await reopened.ReportAsync(reopened.Messages[0]);
            Assert.AreEqual(2, client.Reports.Count);
        }

        [TestMethod]
        public async Task LocalSettingsAndCancelledAvatarEditsNeverWriteThePublicProfile()
        {
            var client = new Client();
            var vm = new PlayerChatViewModel(client);
            vm.SetVisible(true);
            vm.Draft = "EU?";
            vm.EditProfile();
            vm.RandomizeProfile();
            Assert.AreNotEqual(8, vm.PreviewFace);
            vm.DisableAnimations = true;
            vm.TrackUsage = false;
            vm.CancelProfile();
            Assert.IsTrue(client.Animations);
            Assert.IsTrue(client.TrackUsage);
            var refresh = new TaskCompletionSource<ChatSnapshot>();
            client.Pending = refresh.Task;
            var poll = vm.PollAsync();
            vm.EditProfile();
            client.Profile = new ChatProfile(5, 3, 1);
            refresh.SetResult(client.SnapshotFor("general"));
            await poll;
            client.Pending = null;
            Assert.AreEqual(8, vm.PreviewFace);
            Assert.AreEqual("05.2025", vm.MemberSince);
            Assert.AreEqual("3 h 12 min", vm.Duration);
            vm.DisableAnimations = true;
            vm.TrackUsage = false;
            await vm.SaveProfileAsync();
            Assert.IsFalse(client.Animations);
            Assert.IsFalse(client.TrackUsage);
            Assert.AreEqual(0, client.Saved);
            Assert.AreEqual(client.Profile, vm.Profile);
            Assert.AreEqual("EU?", vm.Draft);
            vm.EditProfile();
            vm.PreviewFace = 12;
            await vm.SaveProfileAsync();
            Assert.AreEqual(0, client.Saved);
            vm.PreviewFace = 11;
            vm.PreviewAccessory = 4;
            vm.PreviewFrame = 6;
            await vm.SaveProfileAsync();
            Assert.AreEqual(0, client.Saved);
            vm.PreviewFrame = 5;
            await vm.SaveProfileAsync();
            Assert.AreEqual(1, client.Saved);
            Assert.AreEqual(new ChatProfile(11, 4, 5), client.Profile);
            Assert.IsNull(vm.Usage);
        }

        [TestMethod]
        public async Task LowPowerSlowsRefreshAndTemporarilyOverridesMotionWithoutAProfileWrite()
        {
            var client = new Client();
            var vm = new PlayerChatViewModel(client);
            vm.SetVisible(true);
            vm.EditProfile();
            vm.PreviewLowPower = true;
            Assert.IsFalse(vm.PreviewMotion);
            Assert.IsFalse(vm.CanChooseMotion);
            Assert.AreEqual(TimeSpan.FromSeconds(5), vm.PollInterval);
            await vm.SaveProfileAsync();
            Assert.IsTrue(client.LowPower);
            Assert.IsTrue(client.Animations);
            Assert.IsFalse(vm.Animations);
            Assert.AreEqual(TimeSpan.FromSeconds(30), vm.PollInterval);
            vm.EditProfile();
            vm.PreviewLowPower = false;
            await vm.SaveProfileAsync();
            Assert.IsTrue(vm.Animations);
            Assert.AreEqual(TimeSpan.FromSeconds(5), vm.PollInterval);
            Assert.AreEqual(0, client.Saved);
        }

        [TestMethod]
        public async Task PartyIsExplicitAndExpiresWithoutShowingPassiveOrBlockedPlayers()
        {
            var client = new Client { WithParty = true };
            var vm = new PlayerChatViewModel(client);
            vm.SetVisible(true);
            await vm.SetLookingAsync(true);
            vm.Party = true;
            Assert.AreEqual(0, client.LookingWrites);
            Assert.IsFalse(vm.Looking);
            Assert.AreEqual(2, vm.Roster.Length);
            Assert.AreEqual(0L, vm.Messages[1].LookingUntil);
            Assert.IsNull(vm.Messages[1].PartyGame);
            vm.Draft = "EU?";
            vm.SelectedGame = vm.Games.Single(g => g.Id == "wuwa");
            Assert.AreEqual("wuwa", client.LastFilter);
            Assert.AreEqual(0, client.LookingWrites);
            Assert.AreEqual("wuwa", vm.Roster.Single().Member.PartyGame);
            Assert.AreEqual(3, vm.Messages.Count);
            client.Pending = Task.FromException<ChatSnapshot>(new ChatException("unavailable"));
            await vm.SetLookingAsync(true);
            Assert.IsTrue(vm.Looking);
            Assert.AreEqual("wuwa", vm.LookingGame);
            Assert.IsTrue(vm.NextExpiry > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

            var stale = new TaskCompletionSource<ChatSnapshot>();
            client.Pending = stale.Task;
            var earlier = vm.PollAsync();
            client.Pending = null;
            vm.SelectedGame = vm.Games.Single(g => g.Id == "genshin");
            stale.SetResult(client.SnapshotFor("lfg") with { LookingUntil = 0, Party = [] });
            await earlier;
            Assert.AreEqual("wuwa", vm.LookingGame);
            Assert.AreEqual("genshin", vm.Roster.Single().Member.PartyGame);
            Assert.AreEqual("EU?", vm.Draft);
            vm.OnlyLooking = true;
            var only = vm.Messages.Single();
            Assert.AreEqual("genshin", only.PartyGame);
            await vm.BlockAsync(only);
            Assert.AreEqual(0, vm.Messages.Count);
            Assert.IsFalse(vm.Roster.Any(p => p.Member.Author == only.Author));
            await vm.SetLookingAsync(false);
            Assert.IsFalse(vm.Looking);
            Assert.IsNull(client.LookingGame);
            client.SessionVersion++;
            vm.RefreshSession();
            Assert.IsNull(client.LastFilter);
            vm.General = true;
            Assert.IsFalse(vm.OnlyLooking);
            Assert.IsFalse(vm.ReadyParty);
            Assert.AreEqual(2, client.LookingWrites);
        }

        [TestMethod]
        public void PrivacySwitchesApplyWithoutASecondSignIn()
        {
            var client = new Client();
            var vm = new PlayerChatViewModel(client);
            vm.SetVisible(true);
            vm.EditProfile();
            client.TrackUsage = false;
            vm.RefreshPrivacy();
            Assert.IsFalse(vm.TrackUsage);
            client.Enabled = false;
            vm.RefreshPrivacy();
            Assert.IsFalse(vm.Editing);
            Assert.AreEqual("Chat_Off", vm.StateKey);
            Assert.IsTrue(client.LastToken.IsCancellationRequested);
            Assert.AreEqual(0, vm.Messages.Count);
            client.IsSignedIn = false;
            client.Enabled = true;
            vm.RefreshPrivacy();
            Assert.AreEqual("Chat_SignIn", vm.StateKey);
            Assert.AreEqual(1, client.Reads);
        }

        [TestMethod]
        public void ChatPlacementFitsScaledAndNegativeWorkAreas()
        {
            var left = new System.Drawing.Rectangle(-1920, -180, 1920, 1040);
            var normal = PlayerChatWindow.BoundsFor(left, 1.5);
            Assert.AreEqual(615, normal.Width);
            Assert.AreEqual(left.Right - 30, normal.Right);
            Assert.IsTrue(left.Contains(normal));
            var tiny = new System.Drawing.Rectangle(20, 42, 640, 480);
            foreach (var position in new double[][] { null, [0, 0], [1, 1], [-1, 2], [double.NaN, 0.1] })
                Assert.IsTrue(tiny.Contains(PlayerChatWindow.BoundsFor(tiny, 2, position)));
        }

        [TestMethod]
        public void LoungeLinksOpenTheRequestedSectionInTheSiteLanguage()
        {
            foreach (var (culture, path) in new[] { ("pl-PL", "/pl/spolecznosc/salon/"), ("en-US", "/community/lounge/") })
            foreach (var (link, section) in new[] { (PlayerChatView.LoungeUrl(culture), "#watch"), (PlayerChatView.ArenaUrl(culture), "#play") })
            {
                Assert.IsTrue(SiteUrl.IsWebAddress(link));
                var destination = new Uri(SiteUrl.WithLanguage(link, culture));
                Assert.AreEqual("https://kaption.one" + path, destination.GetLeftPart(UriPartial.Path));
                Assert.AreEqual(section, destination.Fragment);
            }

            // Public shortcuts must never carry a player's UID or a chat draft.
            foreach (var (key, pl, en) in new[] {
                ("build", "/pl/moj-build/", "/my-build/"),
                ("characters", "/pl/postacie/", "/characters/"),
                ("guides", "/pl/poradniki/", "/guides/")
            })
            {
                Assert.AreEqual("https://kaption.one" + pl, PlayerChatView.ResourceUrl("pl-PL", key));
                Assert.AreEqual("https://kaption.one" + en, PlayerChatView.ResourceUrl("en-US", key));
            }
        }

        [TestMethod]
        public void DisplayNamesMatchTheWebLounge()
        {
            string root = RepoRoot() ?? throw new AssertInconclusiveException("Repository root not found.");
            string site = System.IO.Path.Combine(root, "landing");
            if (!System.IO.Directory.Exists(site)) Assert.Inconclusive("The public desktop mirror omits landing.");
            using var source = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(
                System.IO.Path.Combine(site, "src", "components", "lounge", "handles.json")));
            var prefixes = source.RootElement.GetProperty("prefixes");
            var suffixes = source.RootElement.GetProperty("suffixes");
            Assert.AreEqual(16, prefixes.GetArrayLength());
            Assert.AreEqual(16, suffixes.GetArrayLength());
            for (int i = 0; i < 256; i++)
                Assert.AreEqual(prefixes[i / 16].GetString() + suffixes[i % 16].GetString(),
                    ChatHandle.From($"Player-{i:X2}0000000000").Name);
        }

        [TestMethod]
        public void HandlesUseSharedWordsAndNeverDetermineIdentity()
        {
            Assert.AreEqual(new ChatHandle("MistFox", "#6789", 0), ChatHandle.From("Player-000123456789"));
            Assert.AreEqual(new ChatHandle("EmberBee", "#56BA", 3), ChatHandle.From("Player-FEF0123456BA"));
            foreach (string alias in new[] { "guest", "Player-ABCD", "Player-000G23456789", "Player-00012345678f" })
                Assert.AreEqual(new ChatHandle(alias, "", -1), ChatHandle.From(alias));
            const string first = "Player-000123456789", sameLook = "Player-000ABCDE6789";
            Assert.AreEqual(ChatHandle.From(first), ChatHandle.From(sameLook));
            var origin = new DateTimeOffset(new DateTime(2026, 1, 15, 12, 30, 0, DateTimeKind.Local));
            var post = new ChatMessage(1, first, "Hi", origin, false);
            Assert.IsFalse(PlayerChatViewModel.GroupTogether(post, post with { Author = sameLook }));
            Assert.IsTrue(PlayerChatViewModel.GroupTogether(post, post with { CreatedAt = origin.AddMinutes(3) }));
            Assert.IsFalse(PlayerChatViewModel.GroupTogether(post, post with { CreatedAt = origin.AddSeconds(181) }));
            var late = origin.AddHours(11).AddMinutes(29);
            Assert.IsFalse(PlayerChatViewModel.GroupTogether(post with { CreatedAt = late }, post with { CreatedAt = late.AddMinutes(1) }));
        }

        [TestMethod]
        public void HandleColorsMeetContrastOnBothThemesAndFollowSystemTextInHighContrast()
        {
            RunSta(() =>
            {
                foreach (string palette in new[] { "Dark", "Light" })
                {
                    var theme = Dictionary($"Themes/Palette.{palette}.xaml");
                    var system = GI_Subtitles.Themes.ThemeService.BuildHighContrastPalette(theme);
                    for (int i = 0; i < 6; i++)
                    {
                        string key = $"TextChat{i}Brush";
                        Assert.AreEqual(SystemColors.WindowTextColor, ((SolidColorBrush)system[key]).Color);
                        var color = ((SolidColorBrush)theme[key]).Color;
                        foreach (var background in new[] { "BgBrush", "SurfaceBrush", "AccentLightBrush" })
                        {
                            var surface = ((SolidColorBrush)theme[background]).Color;
                            var under = ((SolidColorBrush)theme["BgBrush"]).Color;
                            byte Mix(byte top, byte below) => (byte)((top * surface.A + below * (255 - surface.A)) / 255);
                            var rendered = Color.FromRgb(Mix(surface.R, under.R), Mix(surface.G, under.G), Mix(surface.B, under.B));
                            Assert.IsTrue(PaletteContrastTests.Contrast(color, rendered) >= 4.5, $"{key} on {palette}/{background}");
                        }
                    }
                }
            });
        }

        [TestMethod]
        public void MovingChatKeepsTheDraftAndOneSessionUntilHidden()
        {
            RunSta(() =>
            {
                static Window Offscreen() => new()
                {
                    Content = new Border(), Width = 410, Height = 558, Left = -20000, Top = -20000,
                    WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false
                };
                var tab = Offscreen();
                var host = new Border();
                var tabs = new TabControl { Items = { new TabItem { Content = host }, new TabItem() }, SelectedIndex = 0 };
                tab.Content = tabs;
                var popout = Offscreen();
                var client = new Client();
                var model = new PlayerChatViewModel(client);
                var view = new PlayerChatView { DataContext = model };
                try
                {
                    tab.Show();
                    view.MoveTo(host);
                    DoEvents();
                    var session = client.LastToken;
                    model.Draft = "Ready?";
                    tabs.SelectionChanged += (_, e) =>
                    {
                        if (!ReferenceEquals(e.OriginalSource, tabs) || tabs.SelectedIndex != 0 || !popout.IsVisible) return;
                        view.MoveTo(host);
                        popout.Close();
                    };
                    view.MoveTo((Border)popout.Content, floating: true);
                    popout.Show();
                    tabs.SelectedIndex = 1;
                    DoEvents();
                    Assert.AreEqual("Ready?", model.Draft);
                    Assert.IsTrue(view.HasVisibleHost && model.Ready);
                    Assert.IsFalse(session.IsCancellationRequested);
                    tabs.SelectedIndex = 0;
                    DoEvents();
                    Assert.AreEqual("Ready?", model.Draft);
                    Assert.IsTrue(view.HasVisibleHost && model.Ready);
                    Assert.AreEqual(1, client.Reads);
                    Assert.IsFalse(session.IsCancellationRequested);

                    // A trip to Start or minimizing the shell must not throw away a player's unsent message.
                    model.Mute(model.Messages[0]);
                    tabs.SelectedIndex = 1;
                    DoEvents();
                    int reads = client.Reads;
                    model.PollAsync().GetAwaiter().GetResult();
                    Assert.AreEqual(reads, client.Reads);
                    tabs.SelectedIndex = 0;
                    DoEvents();
                    Assert.AreEqual("Ready?", model.Draft);
                    Assert.IsTrue(model.HasHidden);
                    tab.WindowState = WindowState.Minimized;
                    DoEvents();
                    reads = client.Reads;
                    model.PollAsync().GetAwaiter().GetResult();
                    Assert.AreEqual(reads, client.Reads);
                    tab.WindowState = WindowState.Normal;
                    DoEvents();
                    Assert.IsTrue(client.Reads > reads && model.Ready);
                    Assert.AreEqual("Ready?", model.Draft);

                    tabs.SelectedIndex = 1;
                    DoEvents();
                    client.SessionVersion++;
                    tabs.SelectedIndex = 0;
                    DoEvents();
                    Assert.AreEqual("", model.Draft, "A new account must not inherit the previous draft.");
                    Assert.IsFalse(model.HasHidden);
                    model.Draft = "Private";
                    session = client.LastToken;
                    tabs.SelectedIndex = 1;
                    DoEvents();
                    tab.Hide();
                    DoEvents();
                    Assert.IsTrue(session.IsCancellationRequested);
                    Assert.IsFalse(view.HasVisibleHost);
                    Assert.AreEqual("", model.Draft, "Hiding the shell also ends chat on an inactive tab.");
                }
                finally { tab.Close(); if (popout.IsVisible) popout.Close(); }
            });
        }

        [TestMethod]
        public void ChatShowsInScreenshots_AndKaptionsReadingMasksItAndItsTooltips()
        {
            RunSta(() =>
            {
                // Mask the chat window because Windows can capture it.
                // A background settings window must not mask game dialogue.
                var shell = new System.Drawing.Rectangle(-1920, 0, 1920, 1080);
                var game = new System.Drawing.Rectangle(-1800, 0, 1600, 900);
                var areas = new List<System.Drawing.Rectangle>();
                // The user can pin even a docked host above the foreground game.
                IntPtr host = new(1), other = new(2), front = new(3);
                Assert.IsTrue(PlayerChatView.BelowGame(host, front,
                    w => w == host ? other : w == other ? front : IntPtr.Zero));
                Assert.IsFalse(PlayerChatView.BelowGame(host, front,
                    w => w == front ? other : w == other ? host : IntPtr.Zero));
                Assert.IsFalse(PlayerChatView.BelowGame(host, front, w => w == host ? other : host));
                PlayerChatView.AddReadMask(areas, shell, game, floating: false);
                Assert.IsFalse(areas.Any(area => area.IntersectsWith(game)));
                Assert.IsTrue(areas.Any(area => area.Contains(-1910, 200)));
                Assert.IsTrue(areas.Any(area => area.Contains(-1200, 970)));
                areas.Clear();
                PlayerChatView.AddReadMask(areas, shell, shell, floating: false);
                Assert.AreEqual(0, areas.Count);
                PlayerChatView.AddReadMask(areas, shell, shell, floating: true);
                Assert.IsTrue(areas.Contains(shell), "The floating chat stays above the game.");

                var chat = new PlayerChatWindow(new Client(), IntPtr.Zero);
                Assert.IsTrue(chat.CanBeInFrame(honoursHiding: true) && chat.CanBeInFrame(honoursHiding: false));
                chat.Close();

                var view = new PlayerChatView();
                var target = new Border { Width = 40, Height = 20 };
                var window = new Window
                {
                    Content = target, Width = 120, Height = 80, Left = -20000, Top = -20000,
                    WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false
                };
                // WPF reports closure after the tooltip fades. Keep masking it until then.
                void WaitForClose()
                {
                    for (var until = DateTime.UtcNow.AddSeconds(3); view.HasPrivatePopup && DateTime.UtcNow < until;)
                    {
                        Thread.Sleep(20);
                        DoEvents();
                    }
                    Assert.IsFalse(view.HasPrivatePopup);
                }
                try
                {
                    window.Show();
                    foreach (string style in new[] { "PrivateTip", "PublicProfileTip" })
                    {
                        var tip = new ToolTip { Style = (Style)view.Resources[style], Content = "Party", PlacementTarget = target };
                        tip.IsOpen = true;
                        DoEvents();
                        Assert.IsTrue(tip.IsOpen, style);
                        Assert.AreEqual(1, tip.Opacity, $"{style} paints, like the chat, in a screenshot too");
                        Assert.IsTrue(view.HasPrivatePopup && view.PrivatePopupBounds is { Width: > 0, Height: > 0 }, $"{style} is masked while open");
                        tip.IsOpen = false;
                        WaitForClose();
                    }
                }
                finally { window.Close(); }
            });
        }

        [TestMethod]
        public void ChatRendersOfflineInBothLanguagesAndThemes()
        {
            RunSta(() =>
            {
                foreach (var (language, palette, output) in new[] { ("pl-PL", "Dark", "pl-dark"), ("en-US", "Light", "en-light") })
                {
                    var client = new Client { WithFollowUps = true };
                    var vm = new PlayerChatViewModel(client);
                    var view = new PlayerChatView { DataContext = vm };
                    view.Resources.MergedDictionaries.Add(Dictionary($"Themes/Palette.{palette}.xaml"));
                    foreach (var dictionary in Strings(language)) view.Resources.MergedDictionaries.Add(dictionary);
                    vm.SetVisible(true);
                    Layout(view, 390, 490);
                    Assert.AreEqual(Visibility.Collapsed, view.Watch.Visibility);
                    client.CanWatch = true;
                    vm.PollAsync().GetAwaiter().GetResult();
                    Layout(view, 390, 490);
                    Assert.AreEqual(7, view.Transcript.Items.Count);
                    var avatars = Descendants<PlayerAvatar>(view.Transcript).ToList();
                    var shown = avatars.Where(a => a.Visibility == Visibility.Visible).ToList();
                    Assert.IsTrue(shown.Count > 0 && shown.All(a => a.Portrait.Source != null));
                    var names = Descendants<PlayerChatName>(view.Transcript).ToArray();
                    Assert.AreEqual("PeachKit #7451", AutomationProperties.GetName(names[0]));
                    var tip = (ToolTip)names[0].ToolTip;
                    // A tooltip lives outside the view. Supply the application's language and palette here too.
                    tip.Resources.MergedDictionaries.Add(Dictionary($"Themes/Palette.{palette}.xaml"));
                    foreach (var dictionary in Strings(language)) tip.Resources.MergedDictionaries.Add(dictionary);
                    tip.PlacementTarget = names[0];
                    Layout(tip, 240);
                    var details = Descendants<TextBlock>(tip).Select(label => label.Text).ToArray();
                    CollectionAssert.Contains(details, vm.Messages[0].JoinedMonth);
                    foreach (var id in vm.Messages[0].Games)
                        CollectionAssert.Contains(details, GameRegistry.Current.FindByWireId(id).ShortName);
                    SaveReview(Snapshot(tip), $"chat/{output}-public.png");
                    Assert.IsTrue(vm.Rows[1].Continued);
                    var option = Descendants<Button>(view.Transcript).Single(b => b.Name == "Options" && b.DataContext is ChatMessage { Id: 2 });
                    Assert.AreEqual(Visibility.Visible, option.Visibility);
                    Assert.AreEqual(240, view.Composer.MaxLength);
                    Assert.AreEqual(Visibility.Visible, view.Watch.Visibility);
                    Assert.IsFalse(string.IsNullOrEmpty(AutomationProperties.GetName(view.Watch)));
                    SaveReview(Snapshot(view), $"chat/{output}.png");
                    var chat = client.SnapshotFor("general");
                    client.Pending = Task.FromResult(chat with { Messages = [
                        chat.Messages[0],
                        chat.Messages[1] with { Text = "https://kaption.one/guides/silver-palace/reliving-the-past/" },
                        chat.Messages[2] with {
                            Action = new("duel", "0123456789abcdef0123456789abcdef", "genshin", 2, 2, "finished"),
                            HasDuelResult = true
                        },
                        chat.Messages[3] with {
                            Action = new("duel", "0123456789abcdef0123456789abcdea", "starrail", 1, 2, "waiting")
                        }
                    ] });
                    vm.PollAsync().GetAwaiter().GetResult();
                    Layout(view, 410, 548);
                    SaveReview(Snapshot(view), $"chat/{output}-rooms.png");
                    view.MoreActions.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Layout(view, 410, 548);
                    SaveReview(Snapshot(view), $"chat/{output}-actions.png");
                    foreach (var game in PlayerChatViewModel.TierGames)
                    {
                        var open = Descendants<Button>(view.ActionMenu).Single(button =>
                            Equals(button.Tag, game.Site.Hub) && Equals(button.ToolTip, view.FindResource("start_Tools_Browser")));
                        StringAssert.Contains(AutomationProperties.GetName(open), game.ShortName);
                    }
                    view.CloseMenu();
                    view.Preferences.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Layout(view, 410, 548);
                    SaveReview(Snapshot(view), $"chat/{output}-settings.png");
                    view.CloseMenu();
                    client.Pending = null;
                    vm.PollAsync().GetAwaiter().GetResult();
                    vm.Draft = new string('a', 209);
                    Layout(view, 390, 490);
                    Assert.AreEqual(Visibility.Collapsed, view.Counter.Visibility);
                    vm.Draft = new string('x', 240);
                    Layout(view, 390, 490);
                    Assert.AreEqual("240/240", view.Counter.Text);
                    Assert.AreEqual(Visibility.Visible, view.Counter.Visibility);
                    Assert.IsTrue(view.Send.IsEnabled);
                    vm.Draft = "I’m on the EU server. If anyone still needs help with the last few waypoints in Natlan, I can show you the route after our artifact runs tonight. Let’s meet at the stadium and explore the caves together around 8 pm!";
                    Layout(view, 330, 340);
                    SaveReview(Snapshot(view), $"chat/{output}-limit.png");
                    // Scrolling into unmeasured, wrapped rows must not make a new message pull the reader back down.
                    var snapshot = client.SnapshotFor("general");
                    var history = Enumerable.Range(1, 45).Select(i => snapshot.Messages[i % 3] with
                        { Id = i, Text = i % 2 == 0 ? "OK" : new string('a', 200) }).ToArray();
                    client.Pending = Task.FromResult(snapshot with { Messages = history });
                    vm.PollAsync().GetAwaiter().GetResult();
                    Layout(view, 330, 340);
                    view.History.ScrollToTop();
                    Layout(view, 330, 340);
                    client.Pending = Task.FromResult(snapshot with { Messages = [.. history, history[0] with { Id = 46 }] });
                    vm.PollAsync().GetAwaiter().GetResult();
                    Layout(view, 330, 340);
                    Assert.AreEqual(Visibility.Visible, view.Latest.Visibility);
                    client.Pending = null;
                    view.Latest.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Layout(view, 330, 340);
                    Assert.AreEqual(Visibility.Collapsed, view.Latest.Visibility);
                    Layout(view, 330, 330);
                    Assert.AreEqual(view.History.ScrollableHeight, view.History.VerticalOffset, 0.5);
                    // Resizing must not resume automatic scrolling for a reader above the bottom.
                    view.History.ScrollToVerticalOffset(view.History.ScrollableHeight - 24);
                    Layout(view, 330, 330);
                    double reading = view.History.VerticalOffset;
                    Layout(view, 330, 346);
                    Assert.AreEqual(reading, view.History.VerticalOffset, 0.5);
                    Assert.IsTrue(view.History.ScrollableHeight - view.History.VerticalOffset > 0.5);
                    Layout(view, 331, 346);
                    reading = view.History.VerticalOffset;
                    client.Pending = Task.FromResult(snapshot with { Messages = [.. history, history[0] with { Id = 46 }, history[1] with { Id = 47 }] });
                    vm.PollAsync().GetAwaiter().GetResult();
                    client.Pending = null;
                    Layout(view, 331, 346);
                    Assert.AreEqual(reading, view.History.VerticalOffset, 0.5);

                    // Enlarging the pane reveals the old tail without asking to follow new arrivals.
                    view.History.ScrollToVerticalOffset(view.History.ScrollableHeight - 24);
                    Layout(view, 331, 346);
                    Layout(view, 331, 406);
                    Assert.AreEqual(view.History.ScrollableHeight, view.History.VerticalOffset, 0.5);
                    view.UpdateReading(true); // Active host, without taking focus from another app.
                    Assert.AreEqual(0, vm.Unread);
                    client.Pending = Task.FromResult(snapshot with { Messages = [.. vm.Messages, history[0] with { Id = 48 }] });
                    vm.PollAsync().GetAwaiter().GetResult();
                    client.Pending = null;
                    Layout(view, 331, 406);
                    Assert.IsTrue(view.History.ScrollableHeight > view.History.VerticalOffset + 0.5);
                    Assert.AreEqual(1, vm.Unread, "A new line below the viewport remains unread.");

                    // Rejecting a draft must not jump past the messages the player is still reading.
                    view.History.ScrollToTop();
                    Layout(view, 331, 346);
                    vm.Draft = "https://example.com";
                    view.Send.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Layout(view, 331, 346);
                    Assert.AreEqual("Chat_Invalid", vm.NoticeKey);
                    Assert.AreEqual(0, view.History.VerticalOffset, 0.5);
                    Assert.AreEqual(Visibility.Visible, view.Latest.Visibility);
                    vm.Draft = "";
                    vm.PollAsync().GetAwaiter().GetResult();

                    view.Edit.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Layout(view, 390, 490);
                    var editor = (PlayerChatProfileView)view.ProfileHost.Content;
                    Assert.AreEqual(12, editor.Faces.Items.Count);
                    Assert.AreEqual(5, editor.Accessories.Items.Count);
                    Assert.AreEqual(6, editor.Frames.Items.Count);
                    foreach (var list in new[] { editor.Faces, editor.Accessories, editor.Frames })
                        foreach (ListBoxItem choice in list.Items)
                            Assert.IsFalse(string.IsNullOrEmpty(AutomationProperties.GetName(choice)));
                    editor.Dice.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Layout(view, 390, 490);
                    Assert.AreNotEqual(8, editor.Faces.SelectedIndex);
                    editor.Faces.SelectedIndex = language == "pl-PL" ? 9 : 6;
                    editor.Accessories.SelectedIndex = language == "pl-PL" ? 4 : 1;
                    editor.Frames.SelectedIndex = language == "pl-PL" ? 3 : 2;
                    Layout(view, 390, 490);
                    Assert.AreEqual(editor.Faces.SelectedIndex, editor.Preview.Avatar);
                    Assert.AreEqual(editor.Accessories.SelectedIndex, editor.Preview.Accessory);
                    Assert.AreEqual(editor.Frames.SelectedIndex, editor.Preview.Frame);
                    SaveReview(Snapshot(view), $"chat/{output}-profile.png");
                    editor.Power.IsChecked = true;
                    Layout(view, 330, 340);
                    Assert.IsFalse(editor.DisableMotion.IsEnabled);
                    Assert.AreEqual(true, editor.DisableMotion.IsChecked);
                    Assert.IsFalse(editor.Preview.MotionEnabled);
                    SaveReview(Snapshot(view), $"chat/{output}-compact.png");
                    editor.Body.ScrollToEnd();
                    Layout(view, 330, 340);
                    SaveReview(Snapshot(view), $"chat/{output}-low-power.png");
                    editor.Save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Layout(view, 330, 340);
                    Assert.IsNull(view.ProfileHost.Content);
                    Assert.AreEqual(language == "pl-PL" ? 9 : 6, vm.Profile.Avatar);
                    Assert.IsTrue(Descendants<PlayerAvatar>(view.Transcript).All(a => !a.MotionEnabled));

                    vm.Mute(vm.Messages[0]);
                    Layout(view, 330, 340);
                    SaveReview(Snapshot(view), $"chat/{output}-narrow.png");
                    view.Preferences.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    view.HiddenPlayers.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.IsTrue(vm.Managing && vm.HasHidden);
                    vm.Managing = false;
                    view.PartyRoom.IsChecked = true;
                    Layout(view, 330, 340);
                    Assert.IsTrue(vm.Party);
                    Assert.AreEqual((string)view.FindResource("Chat_EmptyParty"), view.State.Text);
                    client.WithParty = true;
                    vm.PollAsync().GetAwaiter().GetResult();
                    Layout(view, 390, 490);
                    SaveReview(Snapshot(view), $"chat/{output}-party-browse.png");
                    view.GamePicker.SetCurrentValue(Selector.SelectedItemProperty, vm.Games.Single(g => g.Id == "genshin"));
                    view.PartySwitch.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Layout(view, 390, 490);
                    Assert.IsTrue(vm.Looking);
                    Assert.AreEqual("genshin", vm.LookingGame);
                    Assert.IsFalse(string.IsNullOrEmpty(vm.LookingEnd));
                    vm.Draft = language == "pl-PL" ? "Super, dołączę!" : "Perfect, I’ll join you!";
                    Layout(view, 390, 490);
                    SaveReview(Snapshot(view), $"chat/{output}-party.png");
                    vm.Draft = "";
                    view.FilterLooking.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                    Layout(view, 330, 340);
                    Assert.IsTrue(vm.OnlyLooking);
                    Assert.IsTrue(vm.Messages.All(m => m.LookingUntil != 0));
                    SaveReview(Snapshot(view), $"chat/{output}-party-filter.png");
                    view.History.ScrollToTop();
                    Layout(view, 330, 340);
                    view.GamePicker.SetCurrentValue(Selector.SelectedItemProperty, vm.Games.Single(g => g.Id == null));
                    view.RosterButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Layout(view, 330, 340);
                    Assert.IsTrue(vm.RosterOpen);
                    Assert.AreEqual(Visibility.Collapsed, view.Latest.Visibility);
                    SaveReview(Snapshot(view), $"chat/{output}-roster.png");
                    view.PartySwitch.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.IsFalse(vm.Looking);
                    Assert.AreEqual(2, client.LookingWrites);
                    view.PartySwitch.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Layout(view, 330, 340);
                    var recipient = vm.Roster.First(row => !row.Mine);
                    var reply = Descendants<Button>(view).Single(b => ReferenceEquals(b.DataContext, recipient));
                    StringAssert.Contains(AutomationProperties.GetName(reply),
                        GameRegistry.Current.FindByWireId(recipient.Member.PartyGame).ShortName);
                    Assert.IsFalse(vm.Reply(vm.Roster.Single(row => row.Mine)));
                    vm.Draft = "EU?";
                    reply.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Layout(view, 330, 340);
                    var handle = ChatHandle.From(recipient.Member.Author);
                    Assert.AreEqual($"{handle.Name} {handle.Tag}, EU?", view.Composer.Text);
                    SaveReview(Snapshot(view), $"chat/{output}-reply.png");

                    // A poll can recycle a button while its menu is open. Never apply the old menu's action to another player.
                    var hidden = vm.Hidden.ToArray();
                    var original = vm.Messages.Last(m => !m.Mine);
                    var next = vm.Messages.First(m => !m.Mine && m.Author != original.Author);
                    var button = Descendants<Button>(view.Transcript).Single(b => b.Name == "Options" && ReferenceEquals(b.DataContext, original));
                    var menu = button.ContextMenu;
                    menu.PlacementTarget = button;
                    foreach (var dictionary in Strings(language)) menu.Resources.MergedDictionaries.Add(dictionary);
                    void Choose(string key) => menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, view.FindResource(key)))
                        .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
                    button.DataContext = next;
                    Choose("Chat_Report");
                    Choose("Chat_Block");
                    Choose("Chat_Mute");
                    Assert.AreEqual(0, client.Blocked.Count);
                    Assert.AreEqual(0, client.Reports.Count);
                    CollectionAssert.AreEquivalent(hidden, vm.Hidden.ToArray());
                    menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
                    Choose("Chat_Report");
                    Assert.AreEqual(next.Id, client.Reports.Single());
                    button.ClearValue(FrameworkElement.DataContextProperty);
                    vm.RosterOpen = true;
                    string fullDraft = new('a', ChatText.MaxLength);
                    vm.Draft = fullDraft;
                    vm.Reply(recipient);
                    Assert.AreEqual(fullDraft, vm.Draft);
                    Assert.AreEqual(0, client.Sent.Count);
                    view.ChatSwitch.IsChecked = false;
                    Layout(view, 330, 340);
                    Assert.IsFalse(vm.Enabled);
                    Assert.AreEqual(Visibility.Collapsed, view.Watch.Visibility);
                    Assert.AreEqual((string)view.FindResource("Chat_Off"), view.State.Text);
                    if (language == "pl-PL") SaveReview(Snapshot(view), "chat/pl-off.png");
                    vm.SetVisible(false);
                }
            });
        }
    }
}
