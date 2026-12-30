using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Services.Chat;

public sealed record ChatProfile(int? Avatar = null, int Accessory = 0, int Frame = 0);
public sealed record ChatUsage(int Minutes, int Days, int Year);
// Party and game visibility require independent choices.
// Compare values to preserve keyboard focus across polls.
public abstract record ChatParticipant
{
    public string MemberSince { get; init; }
    public string JoinedMonth => FormatMonth(MemberSince);
    internal static string FormatMonth(string month) =>
        DateTime.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date.ToString("MM.yyyy", CultureInfo.InvariantCulture) : null;

    private readonly string _gameIds;
    public string[] Games
    {
        get => _gameIds?.Split(',') ?? [];
        init
        {
            var listed = GameRegistry.Current.Listed.Where(g => value?.Contains(g.Id, StringComparer.Ordinal) == true);
            _gameIds = string.Join(",", listed.Select(g => g.Id)) is { Length: > 0 } ids ? ids : null;
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public string PublicGames => _gameIds == null ? null :
        string.Join(" · ", Games.Select(id => GameRegistry.Current.FindByWireId(id).ShortName));
}

public sealed record PartyMember(string Author, int? Avatar, int Accessory, int Frame, long LookingUntil,
    string PartyGame = null) : ChatParticipant;
public sealed record ChatActivityItem(long Id, string Author);
public sealed record ChatActivity(ChatActivityItem[] General, ChatActivityItem[] Lfg);
public sealed record ChatSnapshot(string Room, string Me, ChatMessage[] Messages, string[] Blocked,
    ChatProfile Profile = null, string MemberSince = null, long LookingUntil = 0, PartyMember[] Party = null,
    string PartyGame = null, bool CanWatch = false, ChatAction[] MyDuels = null);
public sealed record ChatMessage(long Id, string Author, string Text, DateTimeOffset CreatedAt, bool Mine,
    int? Avatar = null, int Accessory = 0, int Frame = 0, long LookingUntil = 0, string PartyGame = null) : ChatParticipant
{
    public ChatAction Action { get; init; }
    public bool? ViewerSeated { get; init; }
    public bool IsInvitation => Action != null;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasDuelResult { get; internal init; }
    public bool InvitationOpen => Action?.Status switch
    {
        "waiting" => true,
        "playing" => ViewerSeated != false,
        "finished" => HasDuelResult,
        _ => false
    };
    public string SeatCount => Action == null ? null : $"{Action.Count}/{Action.Capacity}";
}

public sealed record ChatAction(string Kind, string Id, string Game, int Count, int Capacity, string Status)
{
    // Only a well-formed room becomes a link; anything else is shown as the plain message.
    internal static ChatAction Checked(ChatAction a) =>
        a is { Kind: "duel", Id: { Length: 32 } id, Capacity: >= 2 and <= 4, Count: >= 1,
            Status: "waiting" or "playing" or "finished" or "expired" }
        && a.Count <= a.Capacity && !id.AsSpan().ContainsAnyExcept("0123456789abcdef")
        && GameRegistry.Current.FindByWireId(a.Game) is { Site.GuessName.Length: > 0 } game && game.Id == a.Game ? a : null;
}

public interface IPlayerChatClient
{
    bool IsSignedIn { get; }
    bool Background { get; set; }
    bool Sound { get; set; }
    Task<string> SignalAsync(CancellationToken ct) => Task.FromResult<string>(null);
    Task<ChatActivity> ActivityAsync(CancellationToken ct);
    long SessionVersion => 0;
    bool Animations { get => true; set { } }
    bool TrackUsage { get => true; set { } }
    bool LowPower { get => false; set { } }
    ChatUsage Usage => null;
    Task SaveProfileAsync(ChatProfile profile, CancellationToken ct) => throw new ChatException("unavailable");
    Task SetLookingAsync(bool looking, CancellationToken ct, string game = null) => throw new ChatException("unavailable");
    bool Enabled { get; set; }
    Task<ChatSnapshot> ReadAsync(string room, CancellationToken ct, string game = null);
    Task SendAsync(string room, string text, CancellationToken ct);
    Task BlockAsync(string author, bool blocked, CancellationToken ct);
    Task ReportAsync(long id, CancellationToken ct);
}

public sealed class ChatException(string code, TimeSpan retryAfter = default) : Exception(code)
{
    public string Code { get; } = code;
    public TimeSpan RetryAfter { get; } = retryAfter;
}

public static partial class ChatText
{
    public const int MaxLength = 240;

    [GeneratedRegex(@"[\p{Cc}\p{Cf}\p{Zl}\p{Zp}<>@]|://|[\p{L}\p{N}-]+\.(?:\p{L}{2,}|xn--[\w-]+)|(?:\d+\.){3}\d+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnsafeText();

    // A public page, never a private build query, redirect or invitation. Keep in sync with chatText in the Worker.
    [GeneratedRegex(@"(?<!\S)https://kaption\.one/(?:(?:guides|pl/poradniki)/(?:silver-palace/(?:reliving-the-past/)?)?|(?:my-build|pl/moj-build)/|(?:characters|pl/postacie)/(?:[a-z0-9-]+/){0,2}|(?:tier-list|pl/tier-lista)/[a-z0-9-]+/)(?:\?kaption_lang=(?:en|pl))?(?=[.,!?]?(?:\s|$))", RegexOptions.CultureInvariant)]
    internal static partial Regex PublicLink();

    public static bool IsValid(string text) => !string.IsNullOrWhiteSpace(text) && text.Length <= MaxLength &&
        !UnsafeText().IsMatch(PublicLink().Replace(text, " "));
}

// Keep public messages off disk and requests within one session.
// Never retry a write after a timeout because the server may already have accepted it.
internal sealed class PlayerChatClient : IPlayerChatClient
{
    // Maxima from backend/src/lib/chat-settings.ts. A server may raise the defaults.
    internal const int MaxWindow = 200;
    private const int MaxParty = 100;
    private const int MaxBlocked = 1000;
    internal const string EnabledKey = "PlayerChatEnabled";
    internal const string BackgroundKey = "PlayerChatBackground";
    internal const string SoundKey = "PlayerChatSound";
    // The badge counts new messages while chat is closed. A player who switched it off keeps it off.
    internal static bool BackgroundEnabled => Config.Get(BackgroundKey, true);
    internal static bool SoundEnabled => Config.Get(SoundKey, false);
    internal static bool SwitchedOn => Config.Get(EnabledKey, true);
    internal const string TrackUsageKey = "TrackSubtitleUsage";
    private static readonly HttpClient Transport = CreateTransport(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    });

    // Bound the decompressed body, with room for 200 × 240 UTF-8 characters plus the roster,
    // public game lists, challenge metadata and blocked aliases.
    internal static HttpClient CreateTransport(HttpMessageHandler handler) =>
        new(handler) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 512 * 1024 };
    private readonly HttpClient _http;
    private readonly Func<string> _session;
    private readonly Func<bool> _enabled;
    private readonly Action<bool> _save;
    private string _lastSession;
    private long _sessionVersion;

    internal PlayerChatClient(Func<string> session) : this(Transport, session,
        () => SwitchedOn, value => Config.Set(EnabledKey, value)) { }

    internal PlayerChatClient(HttpClient http, Func<string> session, Func<bool> enabled, Action<bool> save)
        => (_http, _session, _enabled, _save) = (http, session, enabled, save);

    public bool Background { get => BackgroundEnabled; set => Config.Set(BackgroundKey, value); }
    public bool Sound { get => SoundEnabled; set => Config.Set(SoundKey, value); }
    public bool Enabled { get => _enabled(); set => _save(value); }
    public bool LowPower
    {
        get => Config.Get("PlayerChatLowPower", false);
        set => Config.Set("PlayerChatLowPower", value);
    }
    public bool TrackUsage
    {
        get => Config.Get(TrackUsageKey, true);
        set => Config.Set(TrackUsageKey, value);
    }
    public bool Animations
    {
        get => Config.Get("PlayerChatAnimations", true);
        set => Config.Set("PlayerChatAnimations", value);
    }

    internal Func<ChatUsage> ReadUsage { get; init; }
    private static string Game(string game) => GameRegistry.Current.FindByWireId(game)?.Id == game
        ? game : throw new ChatException("invalid");

    public Task SetLookingAsync(bool looking, CancellationToken ct, string game = null) =>
        RequestAsync("party", looking && game != null ? new { looking, game = Game(game) } : new { looking }, ct);
    public ChatUsage Usage => ReadUsage?.Invoke() ?? new(0, 0, DateTime.Today.Year);

    public Task SaveProfileAsync(ChatProfile profile, CancellationToken ct)
    {
        if (profile == null || profile.Avatar is < 0 or > 11 || profile.Accessory is < 0 or > 4 || profile.Frame is < 0 or > 5)
            throw new ChatException("invalid");
        return RequestAsync("profile", new { avatar = profile.Avatar, accessory = profile.Accessory, frame = profile.Frame }, ct);
    }
    public bool IsSignedIn => !string.IsNullOrWhiteSpace(_session());
    public long SessionVersion
    {
        get
        {
            string current = _session();
            if (current != _lastSession) { _lastSession = current; ++_sessionVersion; }
            return _sessionVersion;
        }
    }

    private static string Room(string room) => room is "general" or "lfg" ? room : throw new ChatException("invalid");

    private static bool ValidParty(string room, PartyMember[] party)
    {
        if (party is not { Length: > 0 }) return true;
        if (room != "lfg" || party.Length > MaxParty) return false;
        var authors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in party)
        {
            // An opt-in may expire in transit. Leave that check to the view's expiry timer.
            if (member?.Author is not { Length: 19 } author || !author.StartsWith("Player-", StringComparison.Ordinal)
                || author.AsSpan(7).ContainsAnyExcept("0123456789ABCDEF") || !authors.Add(author)
                || member.Avatar is < 0 or > 11 || member.Accessory is < 0 or > 4 || member.Frame is < 0 or > 5
                || member.LookingUntil <= 0 || member.LookingUntil > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
                return false;
        }
        return true;
    }

    // A small public file that changes with every message. It carries no session, and Cloudflare's cache answers it.
    public async Task<string> SignalAsync(CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync("https://files.kaption.one/chat/signal.bin", ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (HttpRequestException) { }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { }
        return null;
    }

    public async Task<ChatActivity> ActivityAsync(CancellationToken ct)
    {
        static bool Valid(ChatActivityItem[] items) => items is { Length: <= MaxWindow } &&
            items.All(item => item is { Id: > 0, Author.Length: 19 });
        if (!Background) throw new ChatException("unavailable");
        var result = await RequestAsync<ChatActivity>("activity", null, ct);
        if (!Valid(result?.General) || !Valid(result.Lfg)) throw new ChatException("unavailable");
        return result;
    }

    public async Task<ChatSnapshot> ReadAsync(string room, CancellationToken ct, string game = null)
    {
        string filter = room == "lfg" && game != null ? "&game=" + Game(game) : "";
        var data = await RequestAsync<ChatSnapshot>("messages?room=" + Room(room) + filter, null, ct);
        if (data?.Room != room || string.IsNullOrEmpty(data.Me) || data.Messages == null || data.Blocked == null
            || data.Messages.Length > MaxWindow || data.Blocked.Length > MaxBlocked || !ValidParty(room, data.Party))
            throw new ChatException("unavailable");
        // Never repeat rejected text, but keep the rest of the room readable.
        var messages = data.Messages.Where(m => m is { Id: > 0 } && !string.IsNullOrEmpty(m.Author) && ChatText.IsValid(m.Text))
            .Select(m =>
            {
                if (m.Action == null) return m;
                var action = ChatAction.Checked(m.Action);
                // Older servers only identify the host and the viewer's ten recent seats.
                bool host = m.Mine && m.Author == data.Me;
                bool result = action is { Status: "finished" }
                    && (m.ViewerSeated ?? (host || data.MyDuels?.Contains(action) == true));
                return m with { Action = action, HasDuelResult = result };
            });
        return data with { Messages = [.. messages] };
    }

    public Task SendAsync(string room, string text, CancellationToken ct)
    {
        if (!ChatText.IsValid(text)) throw new ChatException("invalid");
        return RequestAsync("messages", new { room = Room(room), text = text.Trim() }, ct);
    }

    public Task BlockAsync(string author, bool blocked, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(author) || author.Length > 40) throw new ChatException("invalid");
        return RequestAsync("block", new { author, blocked }, ct);
    }

    public Task ReportAsync(long id, CancellationToken ct)
    {
        if (id <= 0) throw new ChatException("invalid");
        return RequestAsync("report", new { id }, ct);
    }

    private static async Task<string> AccessError(HttpResponseMessage response, CancellationToken ct)
    {
        bool paused = response.StatusCode == HttpStatusCode.ServiceUnavailable;
        string fallback = paused ? "unavailable" : "forbidden";
        if (response.Content.Headers.ContentType?.MediaType != "application/json") return fallback;
        var error = await response.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
        if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("error", out var code)
            && code.ValueKind == JsonValueKind.String)
        {
            string reason = code.GetString();
            if (paused ? reason == "chat_closed" : reason is "email_unverified" or "chat_muted") return reason;
        }
        return fallback;
    }

    private static TimeSpan RetryDelay(RetryConditionHeaderValue header, DateTimeOffset? serverTime)
    {
        if (header?.Delta is { } delay) return delay;
        if (header?.Date is not { } date) return TimeSpan.FromSeconds(10);
        var remaining = date - (serverTime ?? DateTimeOffset.UtcNow);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private Task RequestAsync(string path, object payload, CancellationToken ct) =>
        RequestAsync<ChatSnapshot>(path, payload, ct);

    private async Task<T> RequestAsync<T>(string path, object payload, CancellationToken ct) where T : class
    {
        ct.ThrowIfCancellationRequested();
        if (!Enabled) throw new ChatException("unavailable");
        string jwt = _session();
        if (string.IsNullOrWhiteSpace(jwt)) throw new ChatException("unauthorized");
        using var request = new HttpRequestMessage(payload == null ? HttpMethod.Get : HttpMethod.Post,
            "https://api.kaption.one/api/chat/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
        if (payload != null) request.Content = JsonContent.Create(payload);
        try
        {
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw (int)response.StatusCode switch
                {
                    401 => new ChatException("unauthorized"),
                    403 or 503 => new ChatException(await AccessError(response, ct).ConfigureAwait(false)),
                    409 when path == "block" => new ChatException("block_limit"),
                    429 => new ChatException("rate_limited", RetryDelay(response.Headers.RetryAfter, response.Headers.Date)),
                    400 or 422 => new ChatException("invalid"),
                    _ => new ChatException("unavailable"),
                };
            }
            var result = payload == null ? await response.Content.ReadFromJsonAsync<T>(ct).ConfigureAwait(false) : null;
            ct.ThrowIfCancellationRequested();
            if (!Enabled || jwt != _session()) throw new ChatException("unauthorized");
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ChatException("unavailable"); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or System.IO.IOException)
        {
            throw new ChatException("unavailable");
        }
    }
}
