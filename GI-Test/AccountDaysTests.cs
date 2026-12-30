using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using GI_Subtitles.Core.Settings;
using GI_Subtitles.Services.Chat;
using GI_Subtitles.Services.Network;
using GI_Subtitles.Services.Observability;
using GI_Subtitles.Services.Security;
using GI_Subtitles.Services.Usage;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test;

/// <summary>
/// "Play statistics on my account". The risks: numbers sent that the player was told stay on the PC or switched off, a
/// day counted twice, and a licence call lost to any of it.
/// </summary>
[TestClass]
[DoNotParallelize] // one activation per test process
public sealed class AccountDaysTests
{
    private const string Player = "test-user"; // TestProtection.FakeActivation

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("kaption-account-days-");
    private readonly DateOnly _today = DateOnly.FromDateTime(DateTime.Now);
    private bool _allowed = true;

    [TestCleanup]
    public void Cleanup()
    {
        ActivationStore.Clear();
        _folder.Delete(true);
    }

    [TestMethod]
    public async Task DaysGoOnlyWhileTheAccountAndThePlayerWantThem_AndOnlyWhenTheyChanged()
    {
        string answer = "";
        using var server = new StubApi(_ => (200, Encoding.UTF8.GetBytes($"{{\"ok\":true,\"hard_expires_at\":4100000000{answer}}}")));
        var days = new AccountDays(_folder.FullName, () => _allowed);
        using var license = SignedIn(server, days);

        async Task<JsonElement?> Beat(string says)
        {
            answer = says;
            Assert.IsTrue(await license.RefreshHeartbeatAsync(CancellationToken.None), "the licence call never fails over this");
            string body = server.Bodies[^1];
            return body.Length > 0 && JsonDocument.Parse(body).RootElement.TryGetProperty("days", out var sent) ? sent[0] : null;
        }
        const string On = ",\"play_stats\":true", Stored = On + ",\"days_ok\":true", Off = ",\"play_stats\":false";
        void Line() => days.Line(Player, "genshin", _today, "10000046");

        Line();
        Assert.IsNull(await Beat(""), "an older server is sent nothing");
        Assert.IsNull(await Beat(On), "nor one that has not said yes yet");
        Assert.AreEqual(1, (await Beat(On))?.GetProperty("lines").GetInt32());
        Assert.AreEqual(1, (await Beat(Stored))?.GetProperty("characters").GetProperty("10000046").GetInt32(), "not stored: sent again");
        Assert.IsNull(await Beat(On), "stored: not sent again");
        Line();
        _allowed = false;
        Line();
        Assert.IsNull(await Beat(On), "the switch in the app stops the counting and the sending");
        _allowed = true;
        Assert.AreEqual(2, (await Beat(Stored))?.GetProperty("lines").GetInt32(), "the day's total, not what is new");

        Line();
        await Beat(Off);
        Line();
        Assert.IsNull(await Beat(On));
        Assert.IsNull(await Beat(On), "what was played while the account kept nothing is never sent");
        Line();
        Assert.AreEqual(1, (await Beat(On))?.GetProperty("lines").GetInt32());
    }

    [TestMethod]
    public async Task ACallThatFails_KeepsTheDaysForTheNextOne_AndARetryAfterNoCarriesNone()
    {
        var days = new AccountDays(_folder.FullName, () => _allowed);
        days.Answered(Player, null, on: true, stored: false);
        days.Line(Player, "genshin", _today, null);
        using var server = new StubApi(_ =>
        {
            _allowed = false; // switched off while the first attempt is out
            return (500, "{}"u8.ToArray());
        });
        using var license = SignedIn(server, days);

        await license.RefreshHeartbeatAsync(CancellationToken.None);
        Assert.IsTrue(server.Bodies[0].Contains("\"days\""));
        Assert.IsTrue(server.Bodies.Count > 1 && !server.Bodies.Skip(1).Any(b => b.Contains("\"days\"")), "nothing leaves after the player said no");
        Assert.IsNotNull(new AccountDays(_folder.FullName, () => true).Take(Player, TestProtection.FakeActivation().ActivationId, _today));
    }

    /// <summary>It is on by default, so the player is told first. The release What's new remembers is no proof of that.</summary>
    [TestMethod]
    public void NothingIsCountedOrSentBeforeThePlayerWasTold()
    {
        var store = new MemorySettingsStore();
        var notice = new PlayStatsNotice(store);
        var days = new AccountDays(_folder.FullName, () => notice.Allowed);
        days.Answered(Player, null, on: true, stored: false);
        var usage = new SubtitleUsage(Path.Combine(_folder.FullName, "v1"), days);
        var noon = _today.ToDateTime(new TimeOnly(12, 0));
        void Tick(int second) => usage.Tick(Player, "genshin", noon.AddSeconds(second), second * 1000);
        void Line() => days.Line(Player, "genshin", _today, null);

        Tick(0);
        Tick(10);
        Line();
        days.QuickTranslation(Player, "genshin", _today);
        Assert.IsTrue(notice.QuestionOwed);
        Assert.IsNull(days.Take(Player, "pc", _today));
        notice.Shown("test");
        Tick(20);
        Assert.IsNull(days.Take(Player, "pc", _today), "what came before is not caught up, nor the ten seconds it ended in");
        Tick(30);
        Line();
        var sent = days.Take(Player, "pc", _today).Days.Single();
        Assert.AreEqual((10, 1, null), (sent.Seconds, sent.Lines, sent.Quick));
        Assert.AreEqual(30L, usage.Year(Player, noon.Year).Seconds, "the history on this PC has it all");

        days.Answered(Player, null, on: false, stored: false);
        days = new AccountDays(_folder.FullName, () => notice.Allowed); // a restart
        usage = new SubtitleUsage(Path.Combine(_folder.FullName, "v1"), days);
        Tick(40);
        days.Answered(Player, null, on: true, stored: false);
        Tick(50);
        Assert.IsNull(days.Take(Player, "pc", _today), "nor the time that began while the account's own switch was off");

        notice.Answer(on: false);
        Line();
        Assert.IsNull(days.Take(Player, "pc", _today));

        store = new MemorySettingsStore();
        store.Set(PlayerChatClient.TrackUsageKey, false);
        notice = new PlayStatsNotice(store);
        Assert.IsFalse(notice.QuestionOwed || notice.Allowed, "off since before this version: off");
    }

    [TestMethod]
    public void TheHistoryFromBeforeThisVersionStaysOnThePc()
    {
        string local = Path.Combine(_folder.FullName, "v1");
        var time = _today.ToDateTime(new TimeOnly(0, 0, 4));
        var before = new SubtitleUsage(local);
        Play(before, time.AddDays(-1));

        var days = new AccountDays(_folder.FullName, () => _allowed);
        days.Answered(Player, null, on: true, stored: false);
        var usage = new SubtitleUsage(local, days);
        Play(usage, time);
        usage.Line(Player, "genshin", time.AddSeconds(10), "10000046");
        Assert.AreEqual(20L, usage.Year(Player, time.Year).Seconds + (time.AddDays(-1).Year == time.Year ? 0 : 10), "both days on this PC");

        var sent = days.Take(Player, "pc", _today).Days.Single();
        Assert.AreEqual((_today.ToString("yyyy-MM-dd"), "genshin", 10, 1), (sent.Day, sent.Game, sent.Seconds, sent.Lines));

        static void Play(SubtitleUsage usage, DateTime from)
        {
            usage.Tick(Player, "genshin", from, 0);
            usage.Tick(Player, "genshin", from.AddSeconds(10), 10_000);
            usage.Flush();
        }
    }

    [TestMethod]
    public void ANewActivationNeverSendsWhatTheOldOneSent_AndARestartOrABrokenFileLosesNoLicenceCall()
    {
        var days = new AccountDays(_folder.FullName, () => _allowed);
        days.Answered(Player, null, on: true, stored: false);
        days.QuickTranslation(Player, "zzz", _today);
        days.Take(Player, "old", _today); // and the app dies before the answer
        days = new AccountDays(_folder.FullName, () => _allowed);
        Assert.AreEqual("zzz", days.Take(Player, "old", _today).Days.Single().Game, "a total can go twice");

        days = new AccountDays(_folder.FullName, () => _allowed);
        Assert.IsNull(days.Take(Player, "new", _today), "but never under two activations, which the server adds up");
        days.QuickTranslation(Player, "wuwa", _today);
        Assert.AreEqual("wuwa", days.Take(Player, "new", _today).Days.Single().Game);
        Assert.IsNull(days.Take("somebody-else", "new", _today));

        foreach (var file in _folder.GetFiles("*.json")) File.WriteAllText(file.FullName, "{\"On\":true,\"Days\":[{");
        days = new AccountDays(_folder.FullName, () => _allowed);
        Assert.IsNull(days.Take(Player, "new", _today));
        days.Answered(Player, null, on: true, stored: false);
        days.QuickTranslation(Player, "zzz", _today);
        Assert.AreEqual(1, days.Take(Player, "new", _today).Days.Single().Quick);
    }

    [TestMethod]
    public void AnAnswerThatCouldNotBeSaved_CountsAsNoAnswer()
    {
        RenderTestKit.RunSta(() =>
        {
            var store = new FullDisk();
            var notice = new PlayStatsNotice(store);
            var answered = new MemorySettingsStore().With(CrashConsent.QuestionVersionKey, CrashConsent.CurrentQuestionVersion);
            var window = new PrivacyQuestionWindow(new CrashConsent(answered),
                new UsageConsent(new MemorySettingsStore().With(UsageConsent.AskedKey, true), () => null), notice);
            window.Rows.Single().On = false;
            void Save() => ((Button)window.FindName("SaveButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            bool closed = false;
            window.Closed += (_, _) => closed = true;

            Save();
            Assert.IsFalse(closed, "it can be saved again");
            store.Full = false;
            window.Close();
            Assert.IsTrue(closed && notice.QuestionOwed && !notice.Allowed, "asked again, and nothing is sent until then");
        });
    }

    private sealed class FullDisk : ISettingsStore
    {
        private readonly MemorySettingsStore _kept = new();
        public bool Full { get; set; } = true;
        public T Get<T>(string key, T fallback) => _kept.Get(key, fallback);
        public void Set<T>(string key, T value) { if (Full) throw new IOException("full"); _kept.Set(key, value); }
    }

    private static LicenseService SignedIn(StubApi server, AccountDays days)
    {
        var activation = TestProtection.FakeActivation();
        activation.DeviceSessionJwt = "a-session";
        ActivationStore.Save(activation);
        return new LicenseService(new KaptionApiClient(server.BaseUrl)) { Days = days };
    }
}
