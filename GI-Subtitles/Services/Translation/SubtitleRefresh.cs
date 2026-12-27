using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Community;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Network;
using GI_Subtitles.Services.Security;

namespace GI_Subtitles.Services.Translation;

/// <summary>What one pass over a game's subtitle files brought.</summary>
/// <param name="Updated">Files that were on the disk before and have new content now.</param>
/// <param name="Complete">Every source answered. False means that a new pass soon may bring more.</param>
/// <param name="NewGameVersion">The pack moved to another version of the game: the player gains a story, not a fix.</param>
public sealed record SubtitleRefreshResult(IReadOnlyList<(string Game, string Language)> Updated, bool Complete, bool NewGameVersion = false);

/// <summary>
/// Fetches what is new for the selected game: the public text and the Polish pack. The start and the check that runs while
/// Kaption is open share it, so both see the same files. <see cref="DictionarySyncService.SyncAsync"/> has a lock of its own.
/// </summary>
public static class SubtitleRefresh
{
    /// <summary>
    /// Packs on the disk that no pass has reported yet, because their bundle did not come; the value: a new game version.
    /// The pass that gets the bundle finds the pack up to date and would not know.
    /// </summary>
    private static readonly ConcurrentDictionary<(string Game, string Language), bool> Unreported = new();

    /// <param name="force">Ask the public mirror even when it was asked in the last six hours.</param>
    public static async Task<SubtitleRefreshResult> RunAsync(LicenseService license, string game, string input, string output, bool force, CancellationToken ct)
    {
        bool hadInput = GameDataPaths.HasAnyTextMap(game, input), hadOutput = GameDataPaths.HasAnyTextMap(game, output);
        var updated = new List<(string Game, string Language)>();

        var mirror = await new GameDataUpdateService().CheckAndUpdateAsync(game, input, output, ct, forceCheck: force).ConfigureAwait(false);
        foreach (var file in mirror.Languages.Where(l => l.Outcome == GameDataUpdateOutcome.Updated))
            if (string.Equals(file.Language, input, StringComparison.OrdinalIgnoreCase) ? hadInput : hadOutput)
                updated.Add((file.Game, file.Language));
        bool complete = mirror.Languages.All(l => l.Outcome != GameDataUpdateOutcome.Failed);

        // Without a sign-in there is nothing to ask for, and trying again soon would not help.
        if (license == null || license.IsSignedOut) return new(updated, complete);
        if (!license.IsActivated) return new(updated, Complete: false);

        // Accepted community fixes and fixes still waiting to be sent. Not awaited: they are not needed to start.
        _ = CommunitySync.SyncAsync(license.CurrentActivation?.DeviceSessionJwt, game, output, ct);
        var sync = await new DictionarySyncService(new KaptionApiClient(), license, FileProtectionFactory.Create())
            .SyncAsync(game, output, ct).ConfigureAwait(false);
        Logger.Log.Info($"Subtitle check: {game}/{output} downloaded={sync.Downloaded} upToDate={sync.UpToDate} skipped={sync.Skipped} failed={sync.Failed}");
        if (sync.Downloaded > 0 && hadOutput)
        {
            bool version = sync.VersionChanges.Any(change => Notices.NewStoryRules.IsNewGameVersion(change, out _));
            Unreported.AddOrUpdate((game, output), version, (_, before) => before || version);
        }
        complete &= sync.Failed == 0 && sync.Status is not (DictionarySyncStatus.Offline or DictionarySyncStatus.Failed);

        // Without a public mirror the game's own text comes in the bundle, and its ids belong to that pack: the two are used
        // together or not yet. A first install leaves the bundle to the load, which shows its progress.
        bool usable = true;
        if (hadInput && hadOutput && !GameDataUpdateService.IsUpstreamMirrored(game, input))
        {
            var bundle = await new GamedataSyncService(new KaptionApiClient(), license, FileProtectionFactory.Create())
                .SyncAsync(game, ct, DictionarySyncService.GetInstalledFileVersionId(game, output)).ConfigureAwait(false);
            if (bundle.Downloaded) updated.Add((game, "EN"));
            if (bundle.Failed || bundle.Status == DictionarySyncStatus.Offline) complete = usable = false;
        }
        bool newGameVersion = false;
        if (usable && Unreported.TryRemove((game, output), out newGameVersion)) updated.Add((game, output));
        return new(updated, complete, newGameVersion);
    }
}
