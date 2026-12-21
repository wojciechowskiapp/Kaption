using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Core.Input;
using GI_Subtitles.Services.Chat;
using GI_Subtitles.Views;
using GI_Subtitles.Views.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test;

[TestClass]
public sealed class PlayerChatClientTests
{
    private sealed class Endpoint : HttpMessageHandler
    {
        public int Calls;
        public Func<HttpRequestMessage, HttpResponseMessage> Respond;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ++Calls;
            Assert.AreEqual("Bearer fixture", request.Headers.Authorization?.ToString());
            Assert.AreEqual("https://api.kaption.one", request.RequestUri.GetLeftPart(UriPartial.Authority));
            Assert.IsTrue(request.Headers.CacheControl.NoStore);
            return Task.FromResult(Respond(request));
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task DisabledOrSignedOutChatSendsNothing()
    {
        const string key = PlayerChatClient.EnabledKey;
        const string background = PlayerChatClient.BackgroundKey;
        bool hadBackground = Config.Has(background), oldBackground = Config.Get(background, false);
        bool hadSetting = Config.Has(key), previous = Config.Get(key, false);
        try
        {
            Config.Remove(key);
            Config.Remove(background);
            var activity = new Endpoint();
            using var local = new HttpClient(activity);
            var profile = new PlayerChatClient(local, () => "fixture", () => true, _ => { });
            await Assert.ThrowsExactlyAsync<ChatException>(() => profile.ActivityAsync(default));
            Assert.AreEqual(0, activity.Calls, "An upgrade must not opt anyone into background checks.");
            profile.Background = true;
            activity.Respond = request =>
            {
                Assert.AreEqual("/api/chat/activity", request.RequestUri.PathAndQuery);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { general = new[] { new { id = 12, author = "Player-000000000003" } }, lfg = Array.Empty<object>() })
                };
            };
            Assert.AreEqual(12L, (await profile.ActivityAsync(default)).General.Single().Id);
            profile.Background = false;
            await Assert.ThrowsExactlyAsync<ChatException>(() => profile.ActivityAsync(default));
            Assert.AreEqual(1, activity.Calls, "Switching checks off must stop every subsequent request.");
            // A profile that never chose (every player updating from 2.6.5) has chat on; a switch-off is kept.
            Assert.IsTrue(new PlayerChatClient(() => "fixture").Enabled);
            new PlayerChatClient(() => "fixture").Enabled = false;
            Assert.IsFalse(new PlayerChatClient(() => "fixture").Enabled);
        }
        finally
        {
            if (hadBackground) Config.Set(background, oldBackground);
            else Config.Remove(background);
            if (hadSetting) Config.Set(key, previous);
            else Config.Remove(key);
        }
        var endpoint = new Endpoint();
        using var http = new HttpClient(endpoint);
        bool enabled = true;
        string credential = "fixture";
        var chat = new PlayerChatClient(http, () => credential, () => enabled, on => enabled = on);
        chat.Enabled = false;
        await Assert.ThrowsExactlyAsync<ChatException>(() => chat.ReadAsync("general", default));
        await Assert.ThrowsExactlyAsync<ChatException>(() => chat.SendAsync("lfg", "Cześć", default));
        await Assert.ThrowsExactlyAsync<ChatException>(() => chat.SetLookingAsync(true, default, "wuwa"));
        chat.Enabled = true;
        credential = null;
        await Assert.ThrowsExactlyAsync<ChatException>(() => chat.ReportAsync(1, default));
        await Assert.ThrowsExactlyAsync<ChatException>(() => chat.BlockAsync("Player-ABCD", true, default));
        Assert.AreEqual(0, endpoint.Calls);
    }

    [TestMethod]
    public async Task SharedRoomSupportsPolishAndEnglishAndIgnoresStaleResponses()
    {
        const string text = "Szukam ekipy! Can you join? 😊 https://kaption.one/pl/poradniki/silver-palace/";
        string credential = "fixture";
        var endpoint = new Endpoint();
        using var http = new HttpClient(endpoint);
        var chat = new PlayerChatClient(http, () => credential, () => true, _ => { });
        var version = chat.SessionVersion;
        endpoint.Respond = request =>
        {
            Assert.AreEqual("/api/chat/messages?room=lfg", request.RequestUri.PathAndQuery);
            if (endpoint.Calls == 2) credential = "different";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { room = "lfg", me = "Player-000000000001", blocked = Array.Empty<string>(),
                    party = new[] { new { author = "Player-000000000003", lookingUntil = 1, partyGame = "wuwa" } },
                    messages = new object[] {
                        new { id = 11, author = "Player-000000000003", text = "https://example.com", createdAt = "2026-12-16T00:01:01Z" },
                        new { id = 12, author = "Player-000000000002", text, createdAt = "2026-12-16T00:01:02Z",
                            mine = false, games = new[] { "genshin" }, memberSince = "2025-11" } } })
            };
        };
        var snapshot = await chat.ReadAsync("lfg", default);
        var message = snapshot.Messages.Single();
        Assert.AreEqual(text, message.Text);
        Assert.IsNotNull(message.JoinedMonth);
        Assert.IsNotNull(message.PublicGames);
        // A public party listing is not permission to publish the member's games or date.
        Assert.IsNull(snapshot.Party.Single().PublicGames);
        Assert.IsNull(snapshot.Party.Single().JoinedMonth);
        var ex = await Assert.ThrowsExactlyAsync<ChatException>(() => chat.ReadAsync("lfg", default));
        Assert.AreEqual("unauthorized", ex.Code);
        Assert.AreNotEqual(version, chat.SessionVersion);
        credential = "fixture";
        endpoint.Respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            { Content = JsonContent.Create(new { error = "chat_closed" }) };
        var closed = await Assert.ThrowsExactlyAsync<ChatException>(() => chat.ReadAsync("lfg", default));
        Assert.AreEqual("chat_closed", closed.Code);
    }

    [TestMethod]
    public async Task FullPartyTranscriptFitsTheProductionTransport()
    {
        var endpoint = new Endpoint();
        using var http = PlayerChatClient.CreateTransport(endpoint);
        var chat = new PlayerChatClient(http, () => "fixture", () => true, _ => { });
        var games = new[] { "genshin", "starrail", "wuwa", "zzz", "endfield" };
        // Match the Worker's UTF-8 bytes, including long messages and public profile fields.
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(
                System.Text.Unicode.UnicodeRanges.BasicLatin, System.Text.Unicode.UnicodeRanges.CjkUnifiedIdeographs)
        };
        string text = new('旅', 240);
        int count = 200, blocks = 1000;
        endpoint.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                room = "lfg", me = "Player-000000000001",
                blocked = Enumerable.Range(1001, blocks).Select(i => $"Player-{i:X12}"),
                party = Enumerable.Range(1, 100).Select(i => new
                {
                    author = $"Player-{i + 1:X12}", avatar = 11, accessory = 4, frame = 5, games,
                    memberSince = "2025-11", lookingUntil = 1800000000000L, partyGame = "genshin"
                }),
                messages = Enumerable.Range(1, count).Select(id => new
                {
                    id, author = "Player-000000000002", avatar = 11, accessory = 4, frame = 5, games,
                    memberSince = "2025-11", lookingUntil = 1800000000000L, partyGame = "genshin",
                    text, createdAt = "2026-12-16T00:01:02.000Z", mine = false
                })
            }, options: options)
        };
        var snapshot = await chat.ReadAsync("lfg", default);
        Assert.AreEqual(count, snapshot.Messages.Length);
        Assert.AreEqual(text, snapshot.Messages[^1].Text);
        Assert.AreEqual(blocks, snapshot.Blocked.Length);
        Assert.AreEqual(100, snapshot.Party.Length);
        count++;
        await Assert.ThrowsExactlyAsync<ChatException>(() => chat.ReadAsync("lfg", default));
        count--;
        blocks++;
        await Assert.ThrowsExactlyAsync<ChatException>(() => chat.ReadAsync("lfg", default));
    }

    [TestMethod]
    public async Task ChatOpensActiveRoomsAndThePlayersOwnResultsOnTheSite()
    {
        // The card's button opens kaption.one with this id in the address: nothing else may get there.
        const string room = "0123456789abcdef0123456789abcdef";
        var endpoint = new Endpoint { Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { room = "general", me = "Player-000000000001", blocked = Array.Empty<string>(),
                messages = new object[] {
                    new { id = 1, author = "Player-000000000002", text = "Classic · 4 · genshin", createdAt = "2026-12-16T00:01:01Z",
                        action = new { kind = "duel", id = room, game = "genshin", count = 2, capacity = 4, status = "waiting" } },
                    new { id = 2, author = "Player-000000000002", text = "Classic · 4 · genshin", createdAt = "2026-12-16T00:01:02Z",
                        action = new { kind = "duel", id = "../../evil", game = "genshin", count = 2, capacity = 4, status = "waiting" } },
                    new { id = 3, author = "Player-000000000001", mine = true, text = "Classic · 2 · zzz", createdAt = "2026-12-16T00:01:03Z",
                        action = new { kind = "duel", id = room, game = "zzz", count = 2, capacity = 2, status = "expired" } },
                    new { id = 4, author = "Player-000000000002", text = "Classic · 2 · zzz", createdAt = "2026-12-16T00:01:04Z",
                        action = new { kind = "duel", id = room, game = "zzz", count = 1, capacity = 2, status = "unknown" } } } })
        }};
        using var http = new HttpClient(endpoint);
        var chat = new PlayerChatClient(http, () => "fixture", () => true, _ => { });
        var messages = (await chat.ReadAsync("general", default)).Messages;
        Assert.IsTrue(messages[0].IsInvitation && messages[0].InvitationOpen);
        Assert.AreEqual("https://kaption.one/community/lounge/duel/?kaption_lang=en#duel=" + room,
            SiteUrl.WithLanguage(PlayerChatView.RoomUrl("en-US", messages[0]), "en-US"));
        Assert.AreEqual("https://kaption.one/pl/spolecznosc/salon/pojedynek/?kaption_lang=pl#duel=" + room,
            SiteUrl.WithLanguage(PlayerChatView.RoomUrl("pl-PL", messages[0]), "pl-PL"));
        Assert.IsFalse(messages[1].IsInvitation, "a malformed room stays plain text");
        Assert.IsTrue(messages[2].IsInvitation && !messages[2].InvitationOpen, "an expired room is greyed, without a button");
        foreach (var inactive in messages.Skip(1))
            Assert.IsNull(PlayerChatView.RoomUrl("en-US", inactive), "Invalid or closed invitations have no browser destination.");

        // A guest can return for results and request a rematch during the server's post-round grace period.
        async Task<ChatMessage> Room(string[] seatIds, bool mine = false, bool? viewerSeated = null, string status = "finished")
        {
            const string me = "Player-000000000001";
            endpoint.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { room = "general", me, blocked = Array.Empty<string>(),
                    myDuels = seatIds?.Select(id => new { kind = "duel", id, game = "genshin", count = 4, capacity = 4, status,
                        room = "general", host = false, expiresAt = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeMilliseconds() }),
                    messages = new[] {
                        new { id = 1, author = mine ? me : "Player-000000000002", mine, viewerSeated, text = "Classic · 4 · genshin", createdAt = "2026-12-16T00:01:01Z",
                            action = new { kind = "duel", id = room, game = "genshin", count = 4, capacity = 4, status } } } })
            };
            return (await chat.ReadAsync("general", default)).Messages.Single();
        }

        Assert.AreEqual("https://kaption.one/pl/spolecznosc/salon/pojedynek/?kaption_lang=pl#duel=" + room,
            SiteUrl.WithLanguage(PlayerChatView.RoomUrl("pl-PL", await Room([room])), "pl-PL"));
        Assert.IsNull(PlayerChatView.RoomUrl("en-US", await Room(null)), "Never reuse a seat from an earlier snapshot.");
        Assert.IsNull(PlayerChatView.RoomUrl("en-US", await Room([], viewerSeated: false, status: "playing")),
            "An outsider cannot join a full, running game.");
        Assert.IsNotNull(PlayerChatView.RoomUrl("en-US", await Room([], viewerSeated: true, status: "playing")),
            "The player must still be able to resume their own game.");
        // The ten seats returned across both channels can omit an older game for either player.
        var otherRooms = Enumerable.Range(1, 10).Select(i => i.ToString("x32")).ToArray();
        Assert.AreEqual(PlayerChatView.RoomUrl("en-US", await Room([room])),
            PlayerChatView.RoomUrl("en-US", await Room(otherRooms, viewerSeated: true)),
            "The guest can still return for the result and rematch.");
        Assert.IsNull(PlayerChatView.RoomUrl("en-US", await Room([room], viewerSeated: false)),
            "An explicit denial takes precedence over the lobby list.");
        Assert.AreEqual("https://kaption.one/community/lounge/duel/?kaption_lang=en#duel=" + room,
            SiteUrl.WithLanguage(PlayerChatView.RoomUrl("en-US", await Room(otherRooms, mine: true)), "en-US"));
        Assert.IsNull(PlayerChatView.RoomUrl("en-US", await Room(otherRooms)),
            "Playing in another room does not grant access to this result.");
    }

    [TestMethod]
    public async Task RateLimitIsRespectedWithoutReplayingWrites()
    {
        var endpoint = new Endpoint { Respond = request => {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual("/api/chat/messages", request.RequestUri.AbsolutePath);
            var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(15));
            return limited;
        }};
        using var http = new HttpClient(endpoint);
        var chat = new PlayerChatClient(http, () => "fixture", () => true, _ => { });
        await Assert.ThrowsExactlyAsync<ChatException>(() => chat.ReadAsync("../admin", default));
        foreach (var bad in new [] { "", "\n", "www.example.com", "https://example.com", "x\u202e", new string('a',241) })
            Assert.IsFalse(ChatText.IsValid(bad));
        var error = await Assert.ThrowsExactlyAsync<ChatException>(() => chat.SendAsync("general", "Hej", default));
        Assert.AreEqual("rate_limited", error.Code);
        Assert.AreEqual(TimeSpan.FromSeconds(15), error.RetryAfter);
        Assert.AreEqual(1, endpoint.Calls);

        endpoint.Respond = _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            { Headers = { RetryAfter = new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddMinutes(2)) } };
        error = await Assert.ThrowsExactlyAsync<ChatException>(() => chat.ReadAsync("general", default));
        Assert.IsTrue(error.RetryAfter > TimeSpan.FromMinutes(1) && error.RetryAfter <= TimeSpan.FromMinutes(2));
        var serverTime = DateTimeOffset.UtcNow.AddMinutes(-5);
        endpoint.Respond = _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            { Headers = { Date = serverTime, RetryAfter = new RetryConditionHeaderValue(serverTime.AddSeconds(10)) } };
        error = await Assert.ThrowsExactlyAsync<ChatException>(() => chat.ReadAsync("general", default));
        Assert.AreEqual(TimeSpan.FromSeconds(10), error.RetryAfter);
    }

    [TestMethod]
    public async Task PartySnapshotsAcceptOptionalAndBoundedRostersAndRejectMalformedMembers()
    {
        var endpoint = new Endpoint();
        using var http = new HttpClient(endpoint);
        var chat = new PlayerChatClient(http, () => "fixture", () => true, _ => { });
        Task<ChatSnapshot> Read(PartyMember[] party, string room = "lfg", string game = null)
        {
            endpoint.Respond = request =>
            {
                var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
                Assert.AreEqual(game, query["game"]);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new ChatSnapshot(room, "Player-FFFFFFFFFFFF", [], [], Party: party))
                };
            };
            return chat.ReadAsync(room, default, game);
        }

        var member = new PartyMember("Player-ABC012345678", 11, 4, 5, DateTimeOffset.UtcNow.AddMinutes(25).ToUnixTimeMilliseconds());
        var full = Enumerable.Range(1, 100).Select(i => member with { Author = $"Player-{i:X12}" }).ToArray();
        Assert.IsNull((await Read(null)).Party);
        Assert.AreEqual(0, (await Read([], "general")).Party.Length);
        Assert.AreEqual(full.Length, (await Read(full)).Party.Length);
        Assert.AreEqual("starrail", (await Read([member with { PartyGame = "starrail" }], game: "starrail")).Party.Single().PartyGame);
        bool looking = true;
        endpoint.Respond = request =>
        {
            var body = request.Content.ReadFromJsonAsync<JsonElement>().GetAwaiter().GetResult();
            Assert.AreEqual(looking, body.GetProperty("looking").GetBoolean());
            Assert.AreEqual(looking ? "starrail" : null,
                body.TryGetProperty("game", out var game) ? game.GetString() : null);
            return new HttpResponseMessage(HttpStatusCode.OK);
        };
        await chat.SetLookingAsync(true, default, "starrail");
        looking = false;
        await chat.SetLookingAsync(false, default, "wuwa");
        var expired = member with { Avatar = null, Accessory = 0, Frame = 0, LookingUntil = 1 };
        Assert.AreEqual(expired, (await Read([expired])).Party.Single());

        foreach (var bad in new PartyMember[][]
        {
            [null], [member, member], [.. full, member],
            [member with { Author = null }], [member with { Author = "" }], [member with { Author = "Player-ABCDEFGHIJKL" }],
            [member with { Avatar = -1 }], [member with { Avatar = 12 }],
            [member with { Accessory = -1 }], [member with { Accessory = 5 }],
            [member with { Frame = -1 }], [member with { Frame = 6 }],
            [member with { LookingUntil = 0 }], [member with { LookingUntil = long.MaxValue }]
        })
        {
            var error = await Assert.ThrowsExactlyAsync<ChatException>(() => Read(bad));
            Assert.AreEqual("unavailable", error.Code);
        }
        await Assert.ThrowsExactlyAsync<ChatException>(() => Read([member], "general"));
    }

    [TestMethod]
    public async Task ProfileIsASmallAllowlistAndForbiddenWritesKeepTheirReason()
    {
        var endpoint = new Endpoint { Respond = request =>
        {
            if (request.RequestUri.AbsolutePath.EndsWith("/profile")) return new HttpResponseMessage(HttpStatusCode.OK);
            return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = JsonContent.Create(new { error = "chat_muted" }) };
        }};
        using var http = new HttpClient(endpoint);
        var chat = new PlayerChatClient(http, () => "fixture", () => true, _ => { });
        await chat.SaveProfileAsync(new(11, 4), default);
        await chat.SaveProfileAsync(new(null, 0), default);
        Assert.ThrowsExactly<ChatException>(() => { _ = chat.SaveProfileAsync(new(12, 5), default); });
        var failure = await Assert.ThrowsExactlyAsync<ChatException>(() => chat.SendAsync("general", "Hello", default));
        Assert.AreEqual("chat_muted", failure.Code);
        Assert.AreEqual(3, endpoint.Calls);
    }

    [TestMethod]
    public void ChatShortcutIsConfigurableAndScopedToTheGameAndKaption()
    {
        var keys = HotkeySettingsManager.GetDefaultSettings().Hotkeys;
        var chat = keys.Single(k => k.Id == HotkeySettingsManager.PlayerChatHotkeyId);
        Assert.AreEqual('K', chat.SelectedKey);
        Assert.IsTrue(chat.IsCtrl && !chat.IsShift && !chat.IsAlt);
        Assert.IsFalse(HotkeyScope.IsAlwaysOn(chat.Id));
        Assert.AreEqual(1, keys.Count(k => k.IsCtrl && !k.IsShift && !k.IsAlt && k.SelectedKey == 'K'));
    }
}
