using System;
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

/// <summary>
/// An incomplete pass may find more on retry.
/// Only a game version change signals new story content.
/// </summary>
public sealed record SubtitleRefreshResult(IReadOnlyList<(string Game, string Language)> Updated, bool Complete, bool NewGameVersion = false);

/// <summary>
/// Startup and live checks share this refresh. DictionarySyncService already serializes callers.
/// </summary>
public static class SubtitleRefresh
{
    /// <summary>Force bypasses the mirror's six-hour interval.</summary>
    public static async Task<SubtitleRefreshResult> RunAsync(LicenseService license, string game, string input, string output, bool force, CancellationToken ct)
    {
        bool hadInput = GameDataPaths.HasAnyTextMap(game, input), hadOutput = GameDataPaths.HasAnyTextMap(game, output);
        var updated = new List<(string Game, string Language)>();

        var mirror = await new GameDataUpdateService().CheckAndUpdateAsync(game, input, output, ct, forceCheck: force).ConfigureAwait(false);
        foreach (var file in mirror.Languages.Where(l => l.Outcome == GameDataUpdateOutcome.Updated))
            if (string.Equals(file.Language, input, StringComparison.OrdinalIgnoreCase) ? hadInput : hadOutput)
                updated.Add((file.Game, file.Language));
        bool complete = mirror.Languages.All(l => l.Outcome != GameDataUpdateOutcome.Failed);

        // Without sign-in another immediate attempt cannot help.
        if (license == null || license.IsSignedOut) return new(updated, complete);
        if (!license.IsActivated) return new(updated, Complete: false);

        // Community corrections must not block startup.
        _ = CommunitySync.SyncAsync(license.CurrentActivation?.DeviceSessionJwt, game, output, ct);
        var sync = await new DictionarySyncService(new KaptionApiClient(), license, FileProtectionFactory.Create())
            .SyncAsync(game, output, ct).ConfigureAwait(false);
        Logger.Log.Info($"Subtitle check: {game}/{output} downloaded={sync.Downloaded} upToDate={sync.UpToDate} skipped={sync.Skipped} failed={sync.Failed}");
        // A pack is keyed by the English text, so it translates with or without its bundle.
        bool newPack = sync.Downloaded > 0 && hadOutput;
        if (newPack) updated.Add((game, output));
        complete &= sync.Failed == 0 && sync.Status is not (DictionarySyncStatus.Offline or DictionarySyncStatus.Failed);

        // Without a mirror the game's English text and dialogue order come in the bundle.
        // On first install let the loader fetch the bundle so the player sees progress.
        if (hadInput && hadOutput && !GameDataUpdateService.IsUpstreamMirrored(game, input))
        {
            var bundle = await new GamedataSyncService(new KaptionApiClient(), license, FileProtectionFactory.Create())
                .SyncAsync(game, ct, DictionarySyncService.GetInstalledFileVersionId(game, output)).ConfigureAwait(false);
            if (bundle.Downloaded) updated.Add((game, "EN"));
            if (bundle.Failed || bundle.Status == DictionarySyncStatus.Offline) complete = false;
        }
        return new(updated, complete, newPack && sync.VersionChanges.Any(change => Notices.NewStoryRules.IsNewGameVersion(change, out _)));
    }
}
