using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Network;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Services.Characters
{
    /// <summary>
    /// The long build guide of a character as the site writes it (landing/src/data/characters/build-guide-feed.ts), both
    /// languages. Any part may be missing. <see cref="CharacterOverviewBuilder.AddGuide"/> reads it against the app's own data.
    /// </summary>
    internal sealed record BuildGuide(int Schema, string Game, string Id, BuildGuide.Verdict Take, BuildGuide.Pick[] Weapons,
        BuildGuide.Pick[] Sets, BuildGuide.StatNotes Stats, BuildGuide.Budget F2p, BuildGuide.RankNotes Upgrades,
        BuildGuide.SkillOrder Skills, AiLocalized Buttons, BuildGuide.Way[] Variants)
    {
        internal sealed record Lines(string[] En, string[] Pl);
        internal sealed record Verdict(AiLocalized Lead, Lines Strengths, Lines Weak, AiLocalized BuildIf, AiLocalized SkipIf);
        internal sealed record Pick(string Id, AiLocalized Tag, AiLocalized Text, AiLocalized Who);
        internal sealed record Fact(AiLocalized K, AiLocalized V);
        internal sealed record StatNotes(AiLocalized Lead, Fact[] Facts);
        internal sealed record Budget(string Weapon, string Set, string[] Team, AiLocalized Text, Lines Skip);
        internal sealed record Rank(string N, string Verdict, AiLocalized Text);
        internal sealed record RankNotes(AiLocalized Lead, AiLocalized Order, Rank[] Items);
        internal sealed record SkillOrder(AiLocalized Text);
        internal sealed record Swap(string Id, string Over);
        internal sealed record Way(string Name, bool Main, string[] Team, AiLocalized When, AiLocalized How, AiLocalized Watch,
            Swap Weapon, string Set, AiLocalized MainStats, AiLocalized Goals);

        /// <summary>The file as it came: two guides are the same when it is.</summary>
        internal string Body { get; private init; }

        /// <summary>The guide in a file, or null when it is not one for this character or not one this version reads.</summary>
        internal static BuildGuide Parse(string body, string game, string id)
        {
            if (string.IsNullOrEmpty(body) || Encoding.UTF8.GetByteCount(body) > BuildGuides.MaxBytes) return null;
            try
            {
                var guide = JsonSerializer.Deserialize<BuildGuide>(body, JsonSerializerOptions.Web);
                return guide is { Schema: BuildGuides.Schema } && guide.Game == game && guide.Id == id ? guide with { Body = body } : null;
            }
            catch (JsonException) { return null; }
        }
    }

    /// <summary>
    /// Reads a character's long build guide from our server when the player opens the character (GET /api/app/build-guides, with the
    /// app's own session) and keeps it under the game's folder, so it is there at once the next time and offline. Never throws:
    /// without an answer the character page stays as it is, and the player is told nothing.
    /// </summary>
    internal static class BuildGuides
    {
        internal const int Schema = 1, MaxBytes = 64 * 1024;
        internal static readonly TimeSpan FreshFor = TimeSpan.FromDays(1), RetryAfter = TimeSpan.FromMinutes(15);
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(8);

        /// <summary>The guide's text for a game and a character's slug, null when the character has none. The tests replace it.</summary>
        internal static Func<string, string, CancellationToken, Task<string>> Download { get; set; } = (game, slug, cancel) =>
            App.LicenseService?.CurrentActivation?.DeviceSessionJwt is { Length: > 0 } session
                ? new KaptionApiClient().GetBuildGuideAsync(session, game, slug, cancel)
                : throw new InvalidOperationException("signed out");

        // One question at a time for one character, so the page and the Ctrl+Q window never write its copy at once. After a failure of any
        // kind (offline, refused, over the limit, an unreadable answer) nothing is asked for a while.
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> Turns = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, DateTime> WithoutGuide = new(StringComparer.OrdinalIgnoreCase);
        private static DateTime _failedAt = DateTime.MinValue;

        /// <summary>The copy on this PC, or null. No network. A copy the server took back does not count, also when it could not be deleted.</summary>
        internal static BuildGuide Cached(CharacterOverviewModel model)
        {
            try
            {
                return FileFor(model) is { } file && !WithoutGuide.ContainsKey(file.Path) && new FileInfo(file.Path) is { Exists: true, Length: <= MaxBytes }
                    ? BuildGuide.Parse(File.ReadAllText(file.Path), model.Game, model.CharacterId) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }

        /// <summary>The guide to show now: the server's when the copy is old, else the copy; null when the character has none.</summary>
        internal static async Task<BuildGuide> LatestAsync(CharacterOverviewModel model, DateTime nowUtc)
        {
            if (FileFor(model) is not { } file) return null;
            // A time in the future (a clock that was set back) never counts.
            bool Within(DateTime since, TimeSpan span) => since <= nowUtc && nowUtc - since < span;
            var turn = Turns.GetOrAdd(file.Path, _ => new SemaphoreSlim(1, 1));
            await turn.WaitAsync().ConfigureAwait(false);
            try
            {
                var kept = Cached(model);
                if (Within(_failedAt, RetryAfter) || (WithoutGuide.TryGetValue(file.Path, out var asked) && Within(asked, FreshFor))) return kept;
                try
                {
                    if (kept != null && Within(File.GetLastWriteTimeUtc(file.Path), FreshFor)) return kept;
                    using var patience = new CancellationTokenSource(Patience);
                    string body = await Download(model.Game, file.Slug, patience.Token).ConfigureAwait(false);
                    if (body == null)
                    {
                        WithoutGuide[file.Path] = nowUtc;
                        try { if (File.Exists(file.Path)) File.Delete(file.Path); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Log.Info($"Build guide: old copy not deleted ({ex.GetType().Name})."); }
                        return null;
                    }
                    if (BuildGuide.Parse(body, model.Game, model.CharacterId) is { } fresh)
                    {
                        if (Keep(file.Path, body, nowUtc)) WithoutGuide.TryRemove(file.Path, out _);
                        else _failedAt = nowUtc;
                        return fresh;
                    }
                    Logger.Log.Warn($"Build guide: the answer for {model.Game} is not readable.");
                }
                catch (Exception ex)
                {
                    Logger.Log.Info($"Build guide: not read ({ex.GetType().Name}).");
                }
                _failedAt = nowUtc;
                return kept;
            }
            finally { turn.Release(); }
        }

        /// <summary>
        /// Puts the server's current guide on a page that is already open. True when it is another one than the page shows, so the
        /// host has to draw the page again. The guide's own icons may still be missing then.
        /// </summary>
        internal static async Task<bool> UpdateAsync(CharacterOverviewModel model, CharacterRecord record, CharacterCatalog catalog, CharacterImageCache icons)
        {
            var latest = await Task.Run(() => LatestAsync(model, DateTime.UtcNow)).ConfigureAwait(false);
            if (latest?.Body == model.BuildGuideBody) return false;
            CharacterOverviewBuilder.AddGuide(model, latest, record, catalog);
            CharacterIcons.ApplyCachedPicks(model, icons);
            return true;
        }

        private static bool Keep(string path, string body, DateTime nowUtc)
        {
            string part = path + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(part, body, new UTF8Encoding(false));
                File.Move(part, path, overwrite: true);
                File.SetLastWriteTimeUtc(path, nowUtc);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Log.Info($"Build guide: not kept on disk ({ex.GetType().Name}).");
                try { File.Delete(part); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                return false;
            }
        }

        // The character's own page names the file, so both use one slug.
        private static (string Path, string Slug)? FileFor(CharacterOverviewModel model) =>
            model != null && CharacterPageLink.IsValidSlug(model.Game) && CharacterPageLink.TryParsePageUrl(model.PageUrlEn, out _, out string slug)
                ? (Path.Combine(GameDataPaths.GameDir(model.Game), "build-guides", slug + ".json"), slug)
                : null;

        internal static void ForgetForTests()
        {
            WithoutGuide.Clear();
            _failedAt = DateTime.MinValue;
        }
    }
}
