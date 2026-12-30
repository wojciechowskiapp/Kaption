using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Today;

namespace GI_Subtitles.Services.Notices
{
    // Snapshot games, servers, days, card history and saved UID before loading.
    // A change during loading could mix accounts, show the wrong day's books or repeat a card.
    public sealed record DayNoticeRequest(
        IReadOnlyList<TodayCardRequest> Games,
        IReadOnlyCollection<string> CardsShown,
        GameManifest Selected,
        string ServerId,
        string Uid,
        string DayKey,
        DayOfWeek Weekday,
        DateTimeOffset DayEnds,
        string Lang,
        DateTimeOffset Now)
    {
        // Use the selected game's day for delivery, or the local date without reset data.
        public static DayNoticeRequest Capture(IReadOnlyList<GameManifest> listed, GameManifest selected, string serverId, string uid,
            Func<string, DateTimeOffset?> lastPlayed, Func<GameManifest, string> cardShownDay, string lang, DateTimeOffset now)
        {
            var games = DayNoticeContent.Games(listed, selected?.Id, lastPlayed, now)
                .Select(g => new TodayCardRequest(g, serverId, TodayCardRequest.UidFor(g, uid), TodayCardSettings.DayKey(g, now, serverId), now)).ToList();
            var shown = games.Where(r => CardShown(r, cardShownDay)).Select(r => r.Game.Id).ToHashSet(StringComparer.Ordinal);
            GameResetServer server = selected?.Resets?.Server(serverId);
            DateTimeOffset local = now.ToLocalTime();
            ServerDay? day = server != null ? ServerDay.At(now, selected.Resets, server) : null;
            return new DayNoticeRequest(games, shown, selected, serverId, uid, TodayCardSettings.DayKey(selected, now, serverId),
                day?.Weekday ?? local.DayOfWeek, day?.Reset ?? DayNoticeContent.LocalDayEnds(now), lang, now);
        }

        public bool StillCurrent(GameManifest selectedGame, string selectedServer, string savedUid, Func<GameManifest, string> cardShownDay,
            DateTimeOffset now) =>
            string.Equals(selectedGame?.Id, Selected?.Id, StringComparison.Ordinal)
            && string.Equals(savedUid, Uid, StringComparison.Ordinal)
            && string.Equals(TodayCardSettings.DayKey(Selected, now, selectedServer), DayKey, StringComparison.Ordinal)
            && Games.All(r => r.StillCurrent(r.Game, selectedServer, savedUid, now) && CardShown(r, cardShownDay) == CardsShown.Contains(r.Game.Id));

        private static bool CardShown(TodayCardRequest game, Func<GameManifest, string> cardShownDay) =>
            string.Equals(cardShownDay?.Invoke(game.Game), game.DayKey, StringComparison.Ordinal);
    }

    public enum DayNoticeOutcome
    {
        Delivered,
        // Retry if the gate or tray declined an otherwise current notice.
        Held,
        Nothing,
        // A change of game, server, account or day invalidates the notice without spending the day.
        Stale,
    }

    public static class DayNoticeLoader
    {
        // Revalidate after the last await and deliver synchronously. Record the day only on success.
        public static async Task<DayNoticeOutcome> PrepareAndDeliverAsync(DayNoticeRequest request,
            Func<DayNoticeRequest, Task<DayNoticeText>> build, Func<DayNoticeRequest, bool> stillCurrent,
            Func<DayNoticeRequest, DayNoticeText, bool> deliver)
        {
            DayNoticeText text = await build(request);
            if (!stillCurrent(request)) return DayNoticeOutcome.Stale;
            if (text == null) return DayNoticeOutcome.Nothing;
            return deliver(request, text) ? DayNoticeOutcome.Delivered : DayNoticeOutcome.Held;
        }

        // Use the captured UID for every showcase request even if settings change during loading.
        public static async Task<DayNoticeText> BuildAsync(DayNoticeRequest request, TodayCardSources sources,
            Func<GameManifest, bool> hasCard, Func<string, string, string> l)
        {
            CultureInfo culture = DayNoticeContent.CultureFor(request.Lang);
            var sections = new List<DayNoticeSection>();
            foreach (TodayCardRequest game in request.Games)
            {
                bool selected = string.Equals(game.Game.Id, request.Selected?.Id, StringComparison.Ordinal);
                // A card that already showed by itself today said the same and more (the request's own snapshot).
                bool shown = request.CardsShown.Contains(game.Game.Id);
                TodayCardModel model = shown ? null : await TodayCardLoader.BuildAsync(game, request.Lang, sources);
                // A click opens the selected game's card, so only its section can promise one.
                sections.Add(DayNoticeContent.Section(model, game.Game, selected && hasCard != null && hasCard(game.Game), l, culture));
            }
            return DayNoticeBuilder.Build(sections, request.Weekday, l, culture);
        }
    }
}
