using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using GI_Subtitles.Services.Assist;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Notices;
using GI_Subtitles.Services.Stamina;
using GI_Subtitles.Services.Today;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using AppConfig = GI_Subtitles.Core.Config.Config;

namespace GI_Test
{
    // Recheck the account after waiting. A stale notice shows another account's characters
    // and uses up today's notice.
    [TestClass]
    [DoNotParallelize] // The tests share Config keys in an isolated profile.
    public class DayNoticeLoaderTests
    {
        private const string First = "700000001", Second = "700000002";
        private static readonly CultureInfo En = new("en-US");
        private static readonly DateTimeOffset Wednesday = FarmCardSamples.Wednesday;
        // At 01:00 UTC on Monday, Europe is still on Sunday's game day (02:00).
        // Asia has reached Monday (09:00).
        private static readonly DateTimeOffset AcrossTheBoundary = DateTimeOffset.Parse("2026-11-16T01:00:00Z", CultureInfo.InvariantCulture);

        private static string Fallback(string key, string fallback) => fallback;
        private static GameManifest Game(string id) => GameRegistry.Current.FindByWireId(id);

        private static readonly string[] Keys =
        {
            "Game", FarmCardSettings.RegionKey, FarmCardSettings.LastShownDayKey, FarmCardSettings.UidKeyPrefix + "Genshin",
            TodayCardSettings.LastShownDayPrefix + "genshin", TodayCardSettings.LastShownDayPrefix + "starrail",
            StaminaSettings.EnabledKey, "Stamina.Reading.genshin", "Stamina.Seen.genshin", "Stamina.Reading.starrail", "Stamina.Seen.starrail",
        };

        [TestInitialize]
        public void StartFromGenshinOnEurope()
        {
            ClearTheSettings();
            AppConfig.Set("Game", "Genshin");
            AppConfig.Set(FarmCardSettings.RegionKey, "europe");
            Assert.IsTrue(FarmCardSettings.SaveUid(First));
        }

        [TestCleanup]
        public void ClearTheSettings()
        {
            foreach (string k in Keys)
                if (AppConfig.Has(k)) AppConfig.Remove(k);
        }

        private sealed class DelayedShowcase
        {
            public readonly TaskCompletionSource<ShowcaseRead> Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public string AskedUid;
            public int Asked;

            public TodayCardSources Sources => field ??= new(
                Schedule: _ => Task.FromResult(FarmCardSamples.Schedule()),
                Showcase: (uid, day, server) => { AskedUid = uid; Asked++; return Gate.Task; },
                Catalog: () => Task.FromResult(FarmCardSamples.Catalog()),
                Week: _ => Task.FromResult<TodayWeek>(null),
                Seen: _ => Array.Empty<AssistStoredReading>());
        }

        private static DayNoticeRequest Capture(DateTimeOffset now) =>
            DayNoticeRequest.Capture(GameRegistry.Current.Listed, TodayCardSettings.ActiveGame(), TodayCardSettings.ServerId,
                FarmCardSettings.Uid, GI_Subtitles.Views.MainWindow.LastPlayedWithKaption, TodayCardSettings.LastShownDay, "en-US", now);

        private static bool StillCurrent(DayNoticeRequest request, DateTimeOffset now) =>
            request.StillCurrent(TodayCardSettings.ActiveGame(), TodayCardSettings.ServerId, FarmCardSettings.Uid, TodayCardSettings.LastShownDay, now);

        private static Task<DayNoticeText> Build(DayNoticeRequest request, TodayCardSources sources) =>
            DayNoticeLoader.BuildAsync(request, sources, TodayCardSettings.HasCard, Fallback);

        private sealed class Delivery
        {
            public readonly List<DayNoticeText> Sent = new();
            public bool Take(DayNoticeRequest request, DayNoticeText text)
            {
                Sent.Add(text);
                return true;
            }
        }

        private static async Task<(DayNoticeOutcome Outcome, Delivery Delivery, DayNoticeRequest Request)> SwitchAccountsWhileTheShowcaseLoads(
            Func<DayNoticeRequest, bool> check)
        {
            Assert.IsTrue(FarmCardSettings.SaveUid(First));
            DayNoticeRequest request = Capture(Wednesday);
            Assert.AreEqual(First, request.Uid, "the notice is built for the account saved at that moment");
            var showcase = new DelayedShowcase();
            var delivery = new Delivery();
            Task<DayNoticeOutcome> run = DayNoticeLoader.PrepareAndDeliverAsync(request, r => Build(r, showcase.Sources), check, delivery.Take);
            Assert.IsFalse(run.IsCompleted, "the notice waits for the showcase");
            Assert.AreEqual(First, showcase.AskedUid);

            Assert.IsTrue(FarmCardSettings.SaveUid(Second));
            showcase.Gate.SetResult(new ShowcaseRead(FarmCardSamples.Roster(Wednesday), false));
            return (await run, delivery, request);
        }

        [TestMethod]
        public async Task TheUidChangesWhileTheShowcaseLoads_TheNoticeIsNotSent_AndTheDayIsNotUsed()
        {
            // The server and game day can still match after an account switch.
            bool ServerAndDayOnly(DayNoticeRequest r) =>
                string.Equals(r.ServerId, TodayCardSettings.ServerId, StringComparison.Ordinal)
                && string.Equals(r.DayKey, TodayCardSettings.DayKey(r.Selected, Wednesday, TodayCardSettings.ServerId), StringComparison.Ordinal);
            var old = await SwitchAccountsWhileTheShowcaseLoads(ServerAndDayOnly);
            Assert.AreEqual(DayNoticeOutcome.Delivered, old.Outcome);
            Assert.AreEqual(Second, FarmCardSettings.Uid);
            StringAssert.StartsWith(old.Delivery.Sent.Single().Body, "Books for your characters: ", "the first account's showcase, sent to the second");

            var now = await SwitchAccountsWhileTheShowcaseLoads(r => StillCurrent(r, Wednesday));
            Assert.AreEqual(DayNoticeOutcome.Stale, now.Outcome, "a notice built for another account is not the one to send");
            Assert.AreEqual(0, now.Delivery.Sent.Count, "nothing reached the tray, so nothing remembered the day");
            Assert.AreNotEqual(now.Request.Uid, FarmCardSettings.Uid);

            var again = new DelayedShowcase();
            again.Gate.SetResult(ShowcaseRead.None);
            DayNoticeRequest fresh = Capture(Wednesday);
            Assert.AreEqual(Second, fresh.Uid);
            Assert.AreEqual(DayNoticeOutcome.Delivered,
                await DayNoticeLoader.PrepareAndDeliverAsync(fresh, r => Build(r, again.Sources), r => StillCurrent(r, Wednesday), now.Delivery.Take));
            Assert.AreEqual(Second, again.AskedUid, "the showcase read is the saved account's");
            Assert.AreEqual(1, now.Delivery.Sent.Count);
            Assert.IsFalse(now.Delivery.Sent[0].Body.StartsWith("Books for your characters", StringComparison.Ordinal),
                "nothing of the first account's showcase is in it");
        }

        [TestMethod]
        public async Task TheUidGoesAwayAndComesBackWhileItLoads_TheShowcaseAskedForIsStillTheRequests()
        {
            var schedule = new TaskCompletionSource<TodaySchedule>(TaskCreationOptions.RunContinuationsAsynchronously);
            var showcase = new DelayedShowcase();
            TodayCardSources sources = showcase.Sources with { Schedule = _ => schedule.Task };
            var delivery = new Delivery();
            DayNoticeRequest request = Capture(Wednesday);
            Task<DayNoticeOutcome> run = DayNoticeLoader.PrepareAndDeliverAsync(request, r => Build(r, sources),
                r => StillCurrent(r, Wednesday), delivery.Take);

            // Switching accounts while the schedule loads must not change the requested UID.
            Assert.IsTrue(FarmCardSettings.SaveUid(Second));
            schedule.SetResult(FarmCardSamples.Schedule());
            await Task.Run(() => System.Threading.SpinWait.SpinUntil(() => showcase.Asked > 0, TimeSpan.FromSeconds(10)));
            Assert.AreEqual(1, showcase.Asked);
            Assert.AreEqual(First, showcase.AskedUid, "the showcase asked for is the account the notice was started for");

            // Switching back before delivery hides the intermediate change from the final UID check.
            Assert.IsTrue(FarmCardSettings.SaveUid(First));
            showcase.Gate.SetResult(new ShowcaseRead(FarmCardSamples.Roster(Wednesday), false));
            Assert.AreEqual(DayNoticeOutcome.Delivered, await run, "the saved account is the request's again, and so is every name in the text");
            StringAssert.StartsWith(delivery.Sent.Single().Body, "Books for your characters: ");
        }

        [TestMethod]
        public void TheDaysEnd_WhenMidnightComesTwice_IsItsFirstOccurrence()
        {
            // Model Cuba's clock change without the host's time zone data.
            // On November 1, 2026 midnight occurs twice, at 04:00 and 05:00 UTC.
            var spring = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 0, 0, 0), 3, 2, DayOfWeek.Sunday);
            var autumn = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 1, 0, 0), 11, 1, DayOfWeek.Sunday);
            var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1), spring, autumn);
            TimeZoneInfo zone = TimeZoneInfo.CreateCustomTimeZone("Midnight twice", TimeSpan.FromHours(-5), "Midnight twice", "Standard", "Daylight", new[] { rule });
            Assert.IsTrue(zone.IsAmbiguousTime(new DateTime(2026, 11, 1, 0, 0, 0)), "the zone repeats that midnight");

            DateTimeOffset evening = new(2026, 10, 31, 20, 0, 0, TimeSpan.Zero); // 16:00 local, still daylight time
            Assert.AreEqual(new DateTimeOffset(2026, 11, 1, 4, 0, 0, TimeSpan.Zero), DayNoticeContent.LocalDayEnds(evening, zone),
                "the day ends when the date turns, not an hour later at the repeated midnight");
            // The first midnight already changed the date, so 00:30 belongs to tomorrow.
            var late = new[] { new TodayPeriod("event", "Ends after midnight", "", new DateTimeOffset(2026, 11, 1, 4, 30, 0, TimeSpan.Zero), "https://kaption.one/news/e/") };
            Assert.IsNull(DayNoticeContent.EndsToday(late, evening, DayNoticeContent.LocalDayEnds(evening, zone), Fallback, En));
            // The day after, with no repeated hour: the next midnight at the standard offset.
            Assert.AreEqual(new DateTimeOffset(2026, 11, 2, 5, 0, 0, TimeSpan.Zero),
                DayNoticeContent.LocalDayEnds(new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero), zone));
        }

        [TestMethod]
        public async Task TheGamesCardShowsByItselfWhileTheNoticeLoads_TheNoticeIsNotSentOnTop()
        {
            var showcase = new DelayedShowcase();
            var delivery = new Delivery();
            DayNoticeRequest request = Capture(Wednesday);
            Task<DayNoticeOutcome> run = DayNoticeLoader.PrepareAndDeliverAsync(request, r => Build(r, showcase.Sources),
                r => StillCurrent(r, Wednesday), delivery.Take);
            Assert.IsFalse(run.IsCompleted, "the notice waits for the showcase");

            // The watcher's Today card can consume the notice while the showcase loads.
            TodayCardSettings.SetLastShownDay(Game("genshin"), request.DayKey);
            showcase.Gate.SetResult(new ShowcaseRead(FarmCardSamples.Roster(Wednesday), false));
            Assert.AreEqual(DayNoticeOutcome.Stale, await run, "the card has just said it: the notice does not say it again");
            Assert.AreEqual(0, delivery.Sent.Count, "nothing reached the tray, so no slot of the day's notices was taken");

            var again = new DelayedShowcase();
            Assert.AreEqual(DayNoticeOutcome.Nothing,
                await DayNoticeLoader.PrepareAndDeliverAsync(Capture(Wednesday), r => Build(r, again.Sources), r => StillCurrent(r, Wednesday), delivery.Take));
            Assert.AreEqual(0, again.Asked);
            Assert.AreEqual(0, delivery.Sent.Count);
        }

        [TestMethod]
        public void TheDaysEnd_AndTheClick_FollowTheClockAndTheSelection()
        {
            // Warsaw's spring change puts the next midnight 23.5 hours away at UTC+2.
            TimeZoneInfo warsaw = TimeZoneInfo.FindSystemTimeZoneById("Central European Standard Time");
            DateTimeOffset spring = new(2027, 3, 27, 23, 30, 0, TimeSpan.Zero);
            Assert.AreEqual(new DateTimeOffset(2027, 3, 28, 22, 0, 0, TimeSpan.Zero), DayNoticeContent.LocalDayEnds(spring, warsaw));
            // The autumn change puts it 24.5 hours away at UTC+1.
            DateTimeOffset autumn = new(2027, 10, 30, 22, 30, 0, TimeSpan.Zero);
            Assert.AreEqual(new DateTimeOffset(2027, 10, 31, 23, 0, 0, TimeSpan.Zero), DayNoticeContent.LocalDayEnds(autumn, warsaw));
            Assert.AreEqual(new DateTimeOffset(2027, 6, 10, 22, 0, 0, TimeSpan.Zero),
                DayNoticeContent.LocalDayEnds(new DateTimeOffset(2027, 6, 10, 9, 0, 0, TimeSpan.Zero), warsaw));

            // A delayed click must not open another game's card.
            Assert.IsTrue(DayNoticeContent.ClickOpensCard(true, "genshin", "genshin"));
            Assert.IsFalse(DayNoticeContent.ClickOpensCard(true, "genshin", "starrail"), "another game selected since: Start, not that game's card");
            Assert.IsFalse(DayNoticeContent.ClickOpensCard(false, "genshin", "genshin"), "the notice promised no card");
            Assert.IsFalse(DayNoticeContent.ClickOpensCard(true, null, null));

            Assert.AreEqual(StartNoticePlanner.NewsTrayStep.Send, StartNoticePlanner.NewsTray(cardPresented: false, rowsLeft: 3));
            Assert.AreEqual(StartNoticePlanner.NewsTrayStep.CardSaidIt, StartNoticePlanner.NewsTray(cardPresented: true, rowsLeft: 3),
                "the player opened the window while it waited: the card was the notice, no tray line and no slot of the day's notices");
            Assert.AreEqual(StartNoticePlanner.NewsTrayStep.NothingLeft, StartNoticePlanner.NewsTray(cardPresented: false, rowsLeft: 0));
        }

        [TestMethod]
        public async Task NothingChanges_TheNoticeNamesTheSavedAccountsCharacters_AndGoesOutOnce()
        {
            var showcase = new DelayedShowcase();
            showcase.Gate.SetResult(new ShowcaseRead(FarmCardSamples.Roster(Wednesday), false));
            var delivery = new Delivery();
            DayNoticeRequest request = Capture(Wednesday);
            DayNoticeOutcome outcome = await DayNoticeLoader.PrepareAndDeliverAsync(request, r => Build(r, showcase.Sources),
                r => StillCurrent(r, Wednesday), delivery.Take);

            Assert.AreEqual(DayNoticeOutcome.Delivered, outcome);
            Assert.AreEqual(1, delivery.Sent.Count);
            Assert.AreEqual(1, showcase.Asked);
            DayNoticeText text = delivery.Sent[0];
            Assert.AreEqual("Genshin Impact today, Wednesday", text.Title);
            StringAssert.StartsWith(text.Body, "Books for your characters: ");
            Assert.IsTrue(text.OpensCard, "the selected game has a card of the day to open");
            Assert.AreEqual("2026-11-04", request.DayKey);
            Assert.AreEqual(DayOfWeek.Wednesday, request.Weekday);

            // A delivery the tray or the gate did not take keeps the day: the caller tries again.
            Assert.AreEqual(DayNoticeOutcome.Held,
                await DayNoticeLoader.PrepareAndDeliverAsync(request, r => Build(r, showcase.Sources), r => StillCurrent(r, Wednesday), (_, __) => false));
        }

        [TestMethod]
        public async Task TheServerTheGameOrTheDayChangesWhileItLoads_TheNoticeIsNotSent()
        {
            var showcase = new DelayedShowcase();
            var delivery = new Delivery();
            DayNoticeRequest request = Capture(AcrossTheBoundary);
            Assert.AreEqual("2026-11-15", request.DayKey, "Europe is still on Sunday's game day");
            Assert.AreEqual(DayOfWeek.Sunday, request.Weekday);
            Task<DayNoticeOutcome> run = DayNoticeLoader.PrepareAndDeliverAsync(request, r => Build(r, showcase.Sources),
                r => StillCurrent(r, AcrossTheBoundary), delivery.Take);
            AppConfig.Set(FarmCardSettings.RegionKey, "asia");
            showcase.Gate.SetResult(ShowcaseRead.None);
            Assert.AreEqual(DayNoticeOutcome.Stale, await run);

            AppConfig.Set(FarmCardSettings.RegionKey, "europe");
            showcase = new DelayedShowcase();
            request = Capture(Wednesday);
            run = DayNoticeLoader.PrepareAndDeliverAsync(request, r => Build(r, showcase.Sources), r => StillCurrent(r, Wednesday), delivery.Take);
            AppConfig.Set("Game", "StarRail");
            showcase.Gate.SetResult(ShowcaseRead.None);
            Assert.AreEqual(DayNoticeOutcome.Stale, await run);

            AppConfig.Set("Game", "Genshin");
            showcase = new DelayedShowcase();
            request = Capture(Wednesday);
            DateTimeOffset nextDay = Wednesday.AddDays(1);
            run = DayNoticeLoader.PrepareAndDeliverAsync(request, r => Build(r, showcase.Sources), r => StillCurrent(r, nextDay), delivery.Take);
            showcase.Gate.SetResult(ShowcaseRead.None);
            Assert.AreEqual(DayNoticeOutcome.Stale, await run);

            Assert.AreEqual(0, delivery.Sent.Count);
        }

        [TestMethod]
        public async Task NothingToSay_IsNotANotice_AndACardThatShowedTodaySaysItAlready()
        {
            TodayCardSettings.SetLastShownDay(Game("genshin"), Capture(Wednesday).DayKey);
            DayNoticeRequest request = Capture(Wednesday);
            CollectionAssert.AreEqual(new[] { "genshin" }, request.CardsShown.ToList());
            var showcase = new DelayedShowcase();
            var delivery = new Delivery();
            Assert.AreEqual(DayNoticeOutcome.Nothing,
                await DayNoticeLoader.PrepareAndDeliverAsync(request, r => Build(r, showcase.Sources), r => StillCurrent(r, Wednesday), delivery.Take));
            Assert.AreEqual(0, showcase.Asked, "no showcase read for a game whose card showed today");
            Assert.AreEqual(0, delivery.Sent.Count);
        }

        [TestMethod]
        public async Task ASecondGameReadLately_GetsItsOwnLine_AndTheClickStillOpensTheSelectedGamesCard()
        {
            // Star Rail's power filled since the morning reading while Genshin was selected.
            GameManifest hsr = Game("starrail");
            AppConfig.Set(StaminaSettings.EnabledKey, true);
            StaminaSettings.SaveReading("starrail", new StaminaReading(hsr.Stamina.Max - 5, Wednesday.AddHours(-4), 0));
            var showcase = new DelayedShowcase();
            showcase.Gate.SetResult(new ShowcaseRead(FarmCardSamples.Roster(Wednesday), false));
            DayNoticeRequest request = Capture(Wednesday);
            CollectionAssert.AreEqual(new[] { "genshin", "starrail" }, request.Games.Select(g => g.Game.Id).ToList());

            DayNoticeText text = await Build(request, showcase.Sources);
            // Three book series fill the toast. Keep Star Rail's update on its own card.
            Assert.AreEqual("Genshin Impact today, Wednesday", text.Title);
            StringAssert.StartsWith(text.Body, "Books for your characters: ");
            StringAssert.EndsWith(text.Body, ".");
            Assert.IsFalse(text.Body.Contains(hsr.Stamina.Name), text.Body);
            Assert.IsTrue(DayNoticeBuilder.Fits(text.Body), text.Body);
            Assert.IsTrue(text.OpensCard);

            // An unselected game with no prior readings does not count as one of the player's games.
            AppConfig.Set("Game", "StarRail");
            DayNoticeRequest other = Capture(Wednesday);
            Assert.AreEqual("starrail", other.Selected.Id);
            DayNoticeText alone = await Build(other, showcase.Sources);
            Assert.AreEqual("Honkai: Star Rail today, Wednesday", alone.Title);
            StringAssert.StartsWith(alone.Body, hsr.Stamina.Name + " filled ");
            Assert.IsTrue(alone.OpensCard);
        }

        [TestMethod]
        public void Section_SaysWhatTheTodayCardWouldLeadWith()
        {
            GameManifest hsr = Game("starrail");
            DateTimeOffset now = Wednesday;
            var periods = new[]
            {
                new WeekPeriod("starrail", "banner", "Castorice's banner", "Banner", now.AddDays(-20), now.AddHours(5), "/news/castorice/"),
                new WeekPeriod("starrail", "event", "Garden of Plenty", "Event", now.AddDays(-6), now.AddDays(3), "/news/garden/"),
                new WeekPeriod("genshin", "event", "Another game's event", "Event", now.AddDays(-6), now.AddHours(5), "/news/other/"),
            };
            TodayCardModel model = TodayCardBuilder.Build(new TodayInputs(hsr, now, "europe", true,
                new StaminaReading(hsr.Stamina.Max - 5, now.AddHours(-20), 0), null, periods, Array.Empty<AssistStoredReading>(), null, "en-US"));
            DayNoticeSection section = DayNoticeContent.Section(model, hsr, opensCard: true, Fallback, En);
            Assert.AreEqual(2, section.Lines.Count, string.Join(" | ", section.Lines));
            StringAssert.StartsWith(section.Lines[0], hsr.Stamina.Name + " filled ");
            Assert.AreEqual("Last day: Castorice's banner.", section.Lines[1], "only what ends before the game day does, in this game");
            Assert.IsTrue(section.HasCard);

            Assert.AreEqual(0, DayNoticeContent.Section(null, hsr, opensCard: true, Fallback, En).Lines.Count);

            // Several things on their last day: two are named, the rest counted.
            DateTimeOffset ends = now.AddHours(3);
            var many = Enumerable.Range(1, 4).Select(i => new TodayPeriod("event", "Event " + i, "", ends, "https://kaption.one/news/e/")).ToList();
            Assert.AreEqual("Last day: Event 1, Event 2 +2.", DayNoticeContent.EndsToday(many, now, now.AddHours(10), Fallback, En));
            Assert.IsNull(DayNoticeContent.EndsToday(many, now, now.AddHours(1), Fallback, En), "ending after the game day does is not today's");
            Assert.IsNull(DayNoticeContent.EndsToday(null, now, now.AddHours(10), Fallback, En));
        }

        [TestMethod]
        public void TheSharedGate_TakesTheStartNoticesInTurn_AndCountsThemTowardTheDay()
        {
            var ledger = new Ledger { MaxPerDay = 2, Gap = TimeSpan.FromSeconds(45) };
            var gate = new NoticeGate(ledger);
            var clear = new NoticeScreen(false, false, GI_Subtitles.Services.Guess.GuessNoticeGate.QunsAcceptsNotifications);
            var inGame = new NoticeScreen(false, true, GI_Subtitles.Services.Guess.GuessNoticeGate.QunsAcceptsNotifications);
            DateTimeOffset t = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);

            // Defer both notices during play, then respect the gap after the story notice.
            Assert.AreEqual(NoticeGateResult.GameInFront, gate.Ask(NoticeKind.StoryReady, true, false, t, () => inGame));
            Assert.AreEqual(NoticeGateResult.GameInFront, gate.Ask(NoticeKind.Today, true, false, t, () => inGame));
            t = t.AddMinutes(1);
            Assert.AreEqual(NoticeGateResult.Outranked, gate.Ask(NoticeKind.Today, true, false, t, () => clear));
            Assert.AreEqual(NoticeGateResult.Show, gate.Ask(NoticeKind.StoryReady, true, false, t, () => clear));
            gate.Shown(NoticeKind.StoryReady, t);
            Assert.AreEqual(NoticeGateResult.TooSoon, gate.Ask(NoticeKind.Today, true, false, t.AddSeconds(10), () => clear));
            t = t.AddSeconds(50);
            Assert.AreEqual(NoticeGateResult.Show, gate.Ask(NoticeKind.Today, true, false, t, () => clear));
            gate.Shown(NoticeKind.Today, t);

            // After two daily notices, keep news on Start.
            Assert.AreEqual(NoticeGateResult.CapReached, gate.Ask(NoticeKind.KaptionNews, true, false, t.AddMinutes(5), () => clear));
            Assert.AreEqual(2, ledger.Count);
            // Compare priorities at runtime to avoid constant folding (MSTEST0032).
            NoticeKind[] byValue = Enum.GetValues<NoticeKind>();
            Assert.IsTrue(Array.IndexOf(byValue, NoticeKind.StaminaNearlyFull) < Array.IndexOf(byValue, NoticeKind.KaptionNews)
                && Array.IndexOf(byValue, NoticeKind.KaptionNews) < Array.IndexOf(byValue, NoticeKind.Today));
        }

        private sealed class Ledger : INoticeLedger
        {
            public int MaxPerDay { get; set; }
            public TimeSpan Gap { get; set; }
            public string Day { get; private set; }
            public int Count { get; private set; }
            public void Save(string day, int count)
            {
                Day = day;
                Count = count;
            }
        }
    }
}
