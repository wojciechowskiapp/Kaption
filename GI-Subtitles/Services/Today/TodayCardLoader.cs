using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using GI_Subtitles.Services.Assist;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Stamina;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Today
{
    // Capture the game, server day and UID before awaiting data
    // so sections cannot mix servers or accounts.
    public sealed record TodayCardRequest(GameManifest Game, string ServerId, string Uid, string DayKey, DateTimeOffset Now)
    {
        public static TodayCardRequest Capture(GameManifest game, DateTimeOffset now)
        {
            string server = TodayCardSettings.ServerId;
            return new TodayCardRequest(game, server, UidFor(game, FarmCardSettings.Uid), TodayCardSettings.DayKey(game, now, server), now);
        }

        // Changing a UID only invalidates cards that use the showcase.
        public static string UidFor(GameManifest game, string savedUid) =>
            game != null && FarmCardSettings.IsGame(game.GameId) ? savedUid : null;

        // Compare resolved servers because an unset choice can mean the first server.
        public bool StillCurrent(GameManifest selectedGame, string selectedServer, string savedUid, DateTimeOffset now) =>
            string.Equals(selectedGame?.Id, Game?.Id, StringComparison.Ordinal)
            && string.Equals(Resolved(selectedServer), Resolved(ServerId), StringComparison.OrdinalIgnoreCase)
            && string.Equals(UidFor(Game, savedUid), Uid, StringComparison.Ordinal)
            && string.Equals(TodayCardSettings.DayKey(Game, now, selectedServer), DayKey, StringComparison.Ordinal);

        // A game without reset data has no server to tell apart.
        private string Resolved(string serverId) => Game?.Resets?.Server(serverId)?.Id ?? "";
    }

    public sealed record TodayCardSources(
        Func<ServerDay, Task<TodaySchedule>> Schedule,
        Func<string, ServerDay, FarmServer, Task<ShowcaseRead>> Showcase,
        Func<Task<CharacterCatalog>> Catalog,
        Func<DateTime, Task<TodayWeek>> Week,
        Func<string, IReadOnlyList<AssistStoredReading>> Seen)
    {
        internal Func<Task<CharacterCatalog>> Names { get; init; }

        /// <summary>The app's own reads: each kept on disk and asked for at most once per game day or six hours.</summary>
        public static TodayCardSources Live { get; } = new(
            FarmTodayData.ScheduleAsync,
            FarmTodayData.ShowcaseAsync,
            () => CharacterCatalogService.GetAsync(FarmCardSettings.GameId),
            TodayWeekData.GetAsync,
            game => AssistStore.Default.Readings(game))
        {
            Names = () => CharacterCatalogService.NamesAsync(FarmCardSettings.GameId),
        };
    }

    public sealed record TodayCardAttempt<T>(TodayCardRequest Request, T Prepared, bool Current, int Builds);

    // Load card data independently of the capture loop.
    public static class TodayCardLoader
    {
        // Revalidate and show in the same dispatcher turn so settings cannot change between them.
        // Retry a requested card once. The watcher will retry an automatic card itself.
        public static async Task<TodayCardAttempt<T>> PrepareAndShowAsync<T>(TodayCardRequest first,
            Func<TodayCardRequest, Task<T>> prepare, Func<TodayCardRequest, bool> stillCurrent, Func<TodayCardRequest> recapture, int rebuilds,
            Action<TodayCardRequest, T> show)
        {
            TodayCardRequest request = first;
            for (int build = 1; ; build++)
            {
                T prepared = await prepare(request);
                if (stillCurrent(request))
                {
                    show(request, prepared);
                    return new TodayCardAttempt<T>(request, prepared, true, build);
                }
                if (build > rebuilds) return new TodayCardAttempt<T>(request, prepared, false, build);
                request = recapture();
            }
        }

        public static async Task<TodayCardModel> BuildAsync(TodayCardRequest request, string lang, TodayCardSources sources)
        {
            GameManifest game = request?.Game;
            if (game == null) return null;
            DateTimeOffset now = request.Now;
            FarmCardModel farm = null;
            if (FarmCardSettings.IsGame(game.GameId))
            {
                // The request's server, never the setting read again: it may change at any wait below.
                FarmServer region = ServerDay.Parse(request.ServerId);
                var day = ServerDay.At(now, region);
                var schedule = await sources.Schedule(day);
                if (schedule != null)
                {
                    // Use the captured UID even if settings change and change back during loading.
                    string uid = request.Uid;
                    var read = await sources.Showcase(uid, day, region);
                    var catalog = await (uid == null && sources.Names != null ? sources.Names() : sources.Catalog());
                    farm = FarmCardBuilder.Build(schedule, day, now, uid != null, read.Roster, catalog, lang, read.UnknownUid);
                }
                else
                {
                    Logger.Log.Info("Today card: no domain schedule yet, so no books and characters.");
                }
            }
            TodayWeek week = await sources.Week(now.UtcDateTime);
            IReadOnlyList<AssistStoredReading> seen = Array.Empty<AssistStoredReading>();
            try { seen = sources.Seen(game.GameId) ?? seen; }
            catch (Exception ex) { Logger.Log.Warn($"Today card: what was read on this PC is not available: {ex.Message}"); }
            return TodayCardBuilder.Build(new TodayInputs(game, now, request.ServerId, StaminaSettings.Enabled,
                StaminaSettings.LoadReading(game.Id), StaminaSettings.LoadSeen(game.Id), week?.For(lang), seen, farm, lang));
        }
    }
}
