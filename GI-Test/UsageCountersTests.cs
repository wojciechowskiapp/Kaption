using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Network;
using GI_Subtitles.Services.Security;
using GI_Subtitles.Services.Usage;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test;

/// <summary>
/// "Send usage counts": a player who did not switch it on sends nothing and has nothing kept, and no count of a player
/// who did reaches the daily totals twice.
/// </summary>
[TestClass]
[DoNotParallelize] // the sign-in is one activation.dat per test process
public sealed class UsageCountersTests
{
    private const string Renewed = "\"ok\":true,\"soft_expires_at\":4000000000,\"hard_expires_at\":4100000000";
    private static readonly byte[] Stored = JsonBytes($"{{{Renewed},\"usage_ok\":true}}");
    private static readonly byte[] NotStored = JsonBytes($"{{{Renewed}}}");

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("kaption-usage-counts-");
    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;
    private DateTime _now = new(2026, 12, 23, 20, 0, 0);

    [TestCleanup]
    public void Cleanup()
    {
        CultureInfo.CurrentCulture = _culture;
        ActivationStore.Clear();
        if (Directory.Exists(_folder.FullName)) _folder.Delete(true);
    }

    [TestMethod]
    public async Task OffUntilThePlayerSaysYes_AndOffAgainForgetsWhatWaited()
    {
        var store = new MemorySettingsStore();
        var counts = Counters(on: UsageConsent.IsOn(store));
        var consent = new UsageConsent(store, () => counts);
        using var server = new StubApi(_ => (200, NotStored));
        using var license = SignedIn(server, counts);

        void Play()
        {
            counts.Add(UsageItems.LinesShown);
            counts.AddDaily(UsageItems.AppDay);
            counts.BeginFirstRun();
        }

        Assert.IsTrue(consent.QuestionOwed);
        Play();
        counts.Save();
        await license.RefreshHeartbeatAsync(CancellationToken.None);
        Assert.IsFalse(Directory.Exists(_folder.FullName), "nothing is kept on the PC");

        consent.QuestionClosed();
        Assert.IsFalse(consent.QuestionOwed, "asked once");
        Assert.IsFalse(consent.Enabled, "a closed question is no yes");

        consent.Answer(true, "test");
        Play();
        await license.RefreshHeartbeatAsync(CancellationToken.None); // stored nothing: it waits again
        consent.Answer(false, "test");
        Assert.IsFalse(Directory.Exists(_folder.FullName), "off deletes what waited");
        await license.RefreshHeartbeatAsync(CancellationToken.None);
        consent.Answer(true, "test");
        await license.RefreshHeartbeatAsync(CancellationToken.None);

        CollectionAssert.AreEqual(new[] { false, true, false, false }, server.Bodies.Select(b => b.Contains("usage")).ToArray(),
            string.Join("\n", server.Bodies));
    }

    /// <summary>Off while a batch is on its way: the server's "not stored" must not bring it back.</summary>
    [TestMethod]
    public void SwitchedOffWhileABatchIsOut_ItDoesNotComeBack()
    {
        var counts = Counters();
        counts.Add(UsageItems.LinesShown);
        var batch = counts.Take();
        counts.Switch(false);
        counts.Switch(true);
        counts.Settle(batch, notStored: true);
        Assert.IsNull(counts.Take());
    }

    /// <summary>
    /// The five ways one licence call ends. Only a 200 to the first attempt without usage_ok brings the counts back;
    /// a retry never carries them, and they are off the disk before they leave.
    /// </summary>
    [TestMethod]
    [DataRow("stored", 0)]
    [DataRow("not stored", 7)]
    [DataRow("error, then stored nothing", 0)]
    [DataRow("refused", 0)]
    [DataRow("no answer in time", 0)]
    public async Task ABatchIsNeverCountedTwice(string end, int linesLeft)
    {
        var counts = Counters();
        counts.Add(UsageItems.LinesShown, 7);
        int calls = 0;
        int onDisk = -1;
        using var stop = new CancellationTokenSource();
        using var server = new StubApi(_ =>
        {
            calls++;
            onDisk = Lines(Counters()); // what a start after a crash here would find
            switch (end)
            {
                case "stored": return (200, Stored);
                case "not stored": return (200, NotStored);
                case "refused": return (403, JsonBytes("{}"));
                case "error, then stored nothing": return calls == 1 ? (500, JsonBytes("{}")) : (200, NotStored);
                default: stop.Cancel(); Thread.Sleep(200); return (200, NotStored);
            }
        });
        using var license = SignedIn(server, counts);

        await license.RefreshHeartbeatAsync(stop.Token);

        Assert.AreEqual(0, onDisk, "off the disk before it is sent");
        StringAssert.Contains(server.Bodies[0], "lines_shown");
        Assert.IsFalse(server.Bodies.Skip(1).Any(b => b.Contains("usage")), "a retry carries none");
        counts.Save();
        Assert.AreEqual(linesLeft, Lines(Counters()), "what the next run would send");
    }

    /// <summary>The first call of a start often runs before the network is up: nothing left the PC, so nothing is lost.</summary>
    [TestMethod]
    public async Task CountsThatNeverReachedAConnection_AreKept()
    {
        var counts = Counters();
        counts.Add(UsageItems.LinesShown, 7);
        using var stop = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        // Hangs up before the TLS handshake; the second call ends the test instead of waiting for all four.
        var hangUp = Task.Run(async () =>
        {
            (await listener.AcceptTcpClientAsync()).Dispose();
            using var second = await listener.AcceptTcpClientAsync();
            await stop.CancelAsync();
        });
        using var license = SignedIn($"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}", counts);

        await license.RefreshHeartbeatAsync(new CancellationToken(canceled: true));
        counts.Save();
        Assert.AreEqual(7, Lines(Counters()), "cancelled before a request was made");
        counts.Save();

        await license.RefreshHeartbeatAsync(stop.Token);
        await hangUp;

        Assert.AreEqual(7, Lines(counts));
    }

    /// <summary>The counters are an extra: whatever breaks in them, the licence is still renewed.</summary>
    [TestMethod]
    public async Task CountersThatBreak_NeverFailTheLicenceCall()
    {
        bool broken = false;
        var counts = new UsageCounters(_folder.FullName, GameRegistry.Current.WireIds, true,
            () => broken ? throw new InvalidOperationException("the clock broke") : _now);
        using var server = new StubApi(_ => (200, NotStored));
        using var license = SignedIn(server, counts);
        broken = true;
        Assert.IsTrue(await license.RefreshHeartbeatAsync(CancellationToken.None));
    }

    /// <summary>A start that could not read Config.json does not know the answer: it counts nothing and forgets nothing.</summary>
    [TestMethod]
    public void AStartWithoutItsSettings_KeepsAYesPlayersCounts_UntilANo()
    {
        var counts = Counters();
        counts.Add(UsageItems.LinesShown, 7);
        counts.Save();

        var blind = new UsageCounters(_folder.FullName, GameRegistry.Current.WireIds, on: false, () => _now, settingsRead: false);
        blind.Add(UsageItems.LinesShown, 5);
        blind.Save();
        Assert.AreEqual(7, Lines(Counters()), "the next start has them");

        counts.Save();
        blind.Switch(false);
        Assert.IsFalse(Directory.Exists(_folder.FullName), "a no still deletes at once");
    }

    /// <summary>
    /// One install is one install that day, also after a restart and a new batch, and again the next day. The Thai
    /// calendar counts other years, and the waiting file must not be read with it.
    /// </summary>
    [TestMethod]
    [DataRow("en-US")]
    [DataRow("th-TH")]
    public void AnInstallIsReportedOnceADay_AndADaysCountsKeepTheirDay(string region)
    {
        CultureInfo.CurrentCulture = new CultureInfo(region);
        var counts = Counters();
        counts.Add(UsageItems.LinesShown, 3);
        counts.AddDaily(UsageItems.AppDay);
        Assert.IsTrue(counts.Take().Payload.Events.All(e => e.First == 1));

        counts = Counters();
        counts.Add(UsageItems.LinesShown, 2);
        counts.AddDaily(UsageItems.AppDay);
        var second = counts.Take().Payload.Events.Single();
        Assert.AreEqual<(string, long?, int?)>(("lines_shown", 2, null), (second.Event, second.Times, second.First));

        counts.Add(UsageItems.LinesShown, 5);
        _now = _now.AddDays(1);
        counts.AddDaily(UsageItems.AppDay); // the timer's tick after midnight
        counts.Add(UsageItems.LinesShown, 4);
        var next = counts.Take().Payload;
        Assert.AreEqual("2026-12-24", next.Day);
        CollectionAssert.AreEquivalent(
            new (string, long?, int?, string)[] { ("lines_shown", 5, null, "2026-12-23"), ("app_day", null, 1, null), ("lines_shown", 4, 1, null) },
            next.Events.Select(e => (e.Event, e.Times, e.First, e.Day)).ToArray());

        counts.Add(UsageItems.LinesShown, 6);
        _now = _now.AddDays(9);
        Assert.IsNull(counts.Take(), "the server no longer takes that day");
    }

    private UsageCounters Counters(bool on = true)
    {
        var counts = new UsageCounters(_folder.FullName, GameRegistry.Current.WireIds, on, () => _now);
        counts.SetGame("genshin");
        return counts;
    }

    private static int Lines(UsageCounters counts) =>
        (int)(counts.Take()?.Payload.Events.Where(e => e.Event == "lines_shown").Sum(e => e.Times ?? 1) ?? 0);

    private static LicenseService SignedIn(StubApi server, UsageCounters counts) => SignedIn(server.BaseUrl, counts);

    private static LicenseService SignedIn(string api, UsageCounters counts)
    {
        var activation = TestProtection.FakeActivation();
        activation.DeviceSessionJwt = "a-session";
        ActivationStore.Save(activation);
        return new LicenseService(new KaptionApiClient(api)) { Usage = counts };
    }

    private static byte[] JsonBytes(string json) => System.Text.Encoding.UTF8.GetBytes(json);
}
