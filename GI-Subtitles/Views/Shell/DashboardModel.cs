using System;
using System.Globalization;
using GI_Subtitles.Services.Automation;
using GI_Subtitles.Services.Detection;

namespace GI_Subtitles.Views.Shell
{
    public enum StartCardKind
    {
        Stopped,
        Translating,
        WaitingForGame,
        Downloading,
        BuildingIndex,
        StartingReader,
        ReaderFailed,
        // .NET caches an ONNX Runtime load failure until the process restarts.
        ReaderUnavailable,
        Offline,
        DeviceLimit,
        PackMissing,
        PackUnreadable,
        // A beta with no published pack needs no download prompt.
        PackComing,
        AutoStartBlocked,
        // Deferring restart leaves the previous game's data loaded.
        GameSwitchPending,
        RestartPending,
        // Consistently black frames can indicate exclusive fullscreen.
        SessionFullScreen,
        SessionNoMatch,
        SessionNoDialogue,
        /// <summary>The first line this install has ever shown: said once.</summary>
        FirstLineWorks,
        // Offer the running game without changing the player's selection.
        OtherGameRunning,
        SessionLost,
    }

    public enum SessionProblem
    {
        None,
        SignedOut,
        NoAnswer,
        // A wrong local date can invalidate the server certificate.
        WrongClock,
    }

    public enum StartCardAction { None, Start, Stop, StartAnyway, Retry, RetryReader, RestartApp, OpenAccount, OpenPacks, DownloadPack, DownloadAgain, ResolveGate, OpenBorderlessGuide, OpenLanguageGuide, CheckArea, SwitchGame }

    public enum ReaderState { Loading, Ready, Failed, Unavailable }

    public sealed class StartCardInputs
    {
        public bool Translating { get; init; }
        public int LinesThisSession { get; init; }
        public bool Downloading { get; init; }
        public double? DownloadFraction { get; init; }
        public long? DownloadBytesTotal { get; init; }
        public bool IndexBuilding { get; init; }
        public int IndexSeconds { get; init; }
        public ReaderState Reader { get; init; }
        public string ReaderErrorCode { get; init; }
        // A failed replacement can leave a working reader. Keep Start available.
        public bool ReaderUsable { get; init; }
        public bool ReaderOnCpu { get; init; }
        public bool Offline { get; init; }
        public bool PackOnDisk { get; init; }
        public bool PackMissing { get; init; }
        public bool PackUnreadable { get; init; }
        // Only a damaged file warrants downloading again. Other load failures can be retried.
        public bool PackDamaged { get; init; }
        // Kaption cannot download missing files imported by the player.
        public bool OwnSubtitles { get; init; }
        public bool AutoStart { get; init; }
        public bool PackComing { get; init; }
        public GI_Subtitles.Services.Translation.DictionarySyncStatus? PackSyncStatus { get; init; }
        public long PackMissingBytes { get; init; }
        public bool DeviceLimit { get; init; }
        public SessionProblem Session { get; init; }
        public bool WaitingForGame { get; init; }
        public string GameName { get; init; }
        public string OtherRunningGame { get; init; }
        // Name words-only mode so the absence of subtitles does not look like a failure.
        public bool WordsOnly { get; init; }
        public StartGate AutoStartBlockedBy { get; init; }
        public bool GameSwitchPending { get; init; }
        public string LoadedGameName { get; init; }
        public bool RestartPending { get; init; }
        public string RestartDetail { get; init; }
        public RegionAutoFillNote RegionAutoFill { get; init; }
        public bool AreaAutomatic { get; init; }
        public AreaHold AreaHold { get; init; }
        public SessionCheckKind SessionCheck { get; init; }
        public bool FirstLineShown { get; init; }
    }

    public enum RegionAutoFillNote
    {
        None,
        Set,
        // Offer manual selection if no usable game window appeared this session.
        Failed,
        Adjusted,
        TooBig,
        Outside,
    }

    public enum RegionNoteAction { KeepWidened, KeepExact, UseGameFrame, KeepMine }

    public sealed class StartCardState
    {
        public StartCardKind Kind { get; init; }
        public StartCardAction Action { get; init; }
        // Installed subtitles remain usable offline.
        public bool ShowOfflineNote { get; init; }
        public bool ShowCpuNote { get; init; }
        public bool ShowProgress { get; init; }
        public double Progress { get; init; }
        public StartGate Gate { get; init; }
        public bool ShowRegionAutoSetNote { get; init; }
        public bool RegionAdjusted { get; init; }
        public RegionAutoFillNote RegionNote { get; init; }
        public AreaHold AreaHold { get; init; }
        // Never ask players to adjust a frame the app manages automatically.
        public bool AreaAutomatic { get; init; }
        public bool RegionAutoFailed { get; init; }
        public bool OffersStartAnyway { get; init; }
    }

    public static class StartCardModel
    {
        // Reserve the gradient for starting and stopping translation.
        public static bool IsGradientAction(StartCardAction action) => action is StartCardAction.Start or StartCardAction.Stop;

        // Both black frames and unmatched lines can mean a misplaced region.
        // Offer area adjustment as a second fix.
        public static bool OffersAreaAsSecondFix(StartCardKind kind, bool areaAutomatic = false) =>
            !areaAutomatic && kind is StartCardKind.SessionFullScreen or StartCardKind.SessionNoMatch;

        public static (RegionNoteAction First, RegionNoteAction Second)? NoteActions(RegionAutoFillNote note) => note switch
        {
            RegionAutoFillNote.Adjusted => (RegionNoteAction.KeepWidened, RegionNoteAction.KeepExact),
            RegionAutoFillNote.TooBig or RegionAutoFillNote.Outside => (RegionNoteAction.UseGameFrame, RegionNoteAction.KeepMine),
            _ => null,
        };

        private static bool HasKnownProblem(StartCardInputs i) =>
            i.GameSwitchPending || (i.Offline && !i.PackOnDisk) || i.Reader == ReaderState.Unavailable || i.PackMissing || i.PackUnreadable;

        public static SessionCheckKind SessionCheckOf(StartCardKind kind) => kind switch
        {
            StartCardKind.SessionFullScreen => SessionCheckKind.FullScreen,
            StartCardKind.SessionNoMatch => SessionCheckKind.NoMatch,
            StartCardKind.SessionNoDialogue => SessionCheckKind.NoDialogue,
            _ => SessionCheckKind.None,
        };

        public static bool IsTranslating(StartCardKind kind) => kind is StartCardKind.Translating or StartCardKind.SessionFullScreen
            or StartCardKind.SessionNoMatch or StartCardKind.SessionNoDialogue or StartCardKind.FirstLineWorks;

        // Show blocking problems first.
        // Running translation takes priority over background downloads.
        public static StartCardState Compute(StartCardInputs i)
        {
            bool cpuNote = i.ReaderOnCpu && i.Reader == ReaderState.Ready;
            bool offlineNote = i.Offline && i.PackOnDisk;
            bool areaNote = i.RegionAutoFill is RegionAutoFillNote.Set or RegionAutoFillNote.Adjusted
                or RegionAutoFillNote.TooBig or RegionAutoFillNote.Outside;
            bool adjusted = i.RegionAutoFill == RegionAutoFillNote.Adjusted;
            RegionAutoFillNote note = areaNote ? i.RegionAutoFill : RegionAutoFillNote.None;
            if (i.DeviceLimit)
                return new StartCardState { Kind = StartCardKind.DeviceLimit, Action = StartCardAction.OpenAccount };
            if (i.Translating && i.Reader == ReaderState.Failed)
                return new StartCardState { Kind = StartCardKind.ReaderFailed, Action = StartCardAction.RetryReader };
            if (i.Translating)
            {
                // A known failure overrides session advice.
                // A failed reader cannot diagnose a language mismatch.
                SessionCheckKind sessionCheck = HasKnownProblem(i) ? SessionCheckKind.None : i.SessionCheck;
                (StartCardKind kind, StartCardAction action) = sessionCheck switch
                {
                    SessionCheckKind.FullScreen => (StartCardKind.SessionFullScreen, StartCardAction.OpenBorderlessGuide),
                    SessionCheckKind.NoMatch => (StartCardKind.SessionNoMatch, StartCardAction.OpenLanguageGuide),
                    SessionCheckKind.NoDialogue => (StartCardKind.SessionNoDialogue, StartCardAction.CheckArea),
                    _ => (i.FirstLineShown ? StartCardKind.FirstLineWorks : StartCardKind.Translating, StartCardAction.Stop),
                };
                if (kind == StartCardKind.SessionNoDialogue && i.AreaAutomatic) action = StartCardAction.Stop;
                // The area note would sit under a sentence that already talks about the area.
                bool check = sessionCheck != SessionCheckKind.None;
                return new StartCardState { Kind = kind, Action = action, ShowOfflineNote = offlineNote, ShowCpuNote = cpuNote, ShowRegionAutoSetNote = areaNote && !check && i.AreaHold == AreaHold.None, RegionAdjusted = adjusted, RegionNote = note, AreaHold = i.AreaHold, AreaAutomatic = i.AreaAutomatic };
            }
            if (i.Session != SessionProblem.None)
                return new StartCardState { Kind = StartCardKind.SessionLost, Action = StartCardAction.ResolveGate, Gate = StartGate.Session };
            // A pending switch outranks messages about downloads
            // the current process cannot use.
            if (i.GameSwitchPending)
                return new StartCardState { Kind = StartCardKind.GameSwitchPending, Action = StartCardAction.RestartApp };
            if (i.RestartPending)
                return new StartCardState { Kind = StartCardKind.RestartPending, Action = StartCardAction.RestartApp };
            if (i.Offline && !i.PackOnDisk)
                return new StartCardState { Kind = StartCardKind.Offline, Action = StartCardAction.Retry };
            if (i.Downloading)
                return new StartCardState
                {
                    Kind = StartCardKind.Downloading,
                    ShowProgress = i.DownloadFraction.HasValue,
                    Progress = Math.Clamp(i.DownloadFraction ?? 0, 0, 1),
                };
            if (i.Reader == ReaderState.Unavailable)
                return new StartCardState { Kind = StartCardKind.ReaderUnavailable, Action = StartCardAction.RestartApp };
            if (i.Reader == ReaderState.Failed && !i.ReaderUsable)
                return new StartCardState { Kind = StartCardKind.ReaderFailed, Action = StartCardAction.RetryReader };
            if (i.PackUnreadable)
                return new StartCardState { Kind = StartCardKind.PackUnreadable, Action = i.PackDamaged && !i.Offline ? StartCardAction.DownloadAgain : StartCardAction.Retry };
            // Offer the game actually running
            // before requesting a missing pack for the selected game.
            if (i.OtherRunningGame != null && !i.IndexBuilding && i.Reader != ReaderState.Loading)
                return new StartCardState { Kind = StartCardKind.OtherGameRunning, Action = StartCardAction.SwitchGame, OffersStartAnyway = !i.PackMissing, ShowOfflineNote = offlineNote, ShowCpuNote = cpuNote };
            if (i.PackMissing && i.PackComing)
                return new StartCardState { Kind = StartCardKind.PackComing, Action = StartCardAction.None, ShowOfflineNote = offlineNote };
            if (i.PackMissing)
                return new StartCardState { Kind = StartCardKind.PackMissing, Action = i.OwnSubtitles ? StartCardAction.OpenPacks : StartCardAction.DownloadPack, ShowOfflineNote = offlineNote };
            if (i.IndexBuilding)
                return new StartCardState { Kind = StartCardKind.BuildingIndex, ShowOfflineNote = offlineNote };
            if (i.Reader == ReaderState.Loading)
                return new StartCardState { Kind = StartCardKind.StartingReader, ShowOfflineNote = offlineNote };
            // Explain any blocked gate before promising automatic startup.
            if (i.AutoStartBlockedBy is not (StartGate.None or StartGate.GameRunning))
                return new StartCardState
                {
                    Kind = StartCardKind.AutoStartBlocked, Action = StartCardAction.ResolveGate, Gate = i.AutoStartBlockedBy,
                    ShowOfflineNote = offlineNote, ShowCpuNote = cpuNote, ShowRegionAutoSetNote = areaNote, RegionAdjusted = adjusted, RegionNote = note,
                    RegionAutoFailed = i.AutoStartBlockedBy == StartGate.Region && i.RegionAutoFill == RegionAutoFillNote.Failed,
                };
            // Start lets a surviving reader prove it works. Keep Retry as a secondary action.
            if (i.Reader == ReaderState.Failed)
                return new StartCardState { Kind = StartCardKind.ReaderFailed, Action = i.WaitingForGame ? StartCardAction.StartAnyway : StartCardAction.Start, ShowOfflineNote = offlineNote };
            if (i.WaitingForGame)
                return new StartCardState { Kind = StartCardKind.WaitingForGame, Action = StartCardAction.StartAnyway, ShowOfflineNote = offlineNote, ShowCpuNote = cpuNote, ShowRegionAutoSetNote = areaNote, RegionAdjusted = adjusted, RegionNote = note };
            return new StartCardState { Kind = StartCardKind.Stopped, Action = StartCardAction.Start, ShowOfflineNote = offlineNote, ShowCpuNote = cpuNote, ShowRegionAutoSetNote = areaNote, RegionAdjusted = adjusted, RegionNote = note };
        }
    }

    public enum PackFreshness { Unknown, UpToDate, UpdateAvailable, NotInstalled }

    public static class PackStatus
    {
        // Compare pack versions by game release and revision (7.1.0-r5).
        // Fall back to text for unrecognized versions.
        public static PackFreshness Compare(string installed, string latest)
        {
            if (string.IsNullOrWhiteSpace(installed)) return PackFreshness.NotInstalled;
            if (string.IsNullOrWhiteSpace(latest)) return PackFreshness.Unknown;
            if (TryParse(installed, out var a) && TryParse(latest, out var b))
                return a.CompareTo(b) >= 0 ? PackFreshness.UpToDate : PackFreshness.UpdateAvailable;
            return string.Equals(installed.Trim(), latest.Trim(), StringComparison.OrdinalIgnoreCase)
                ? PackFreshness.UpToDate : PackFreshness.UpdateAvailable;
        }

        private static bool TryParse(string s, out (Version game, int rev) v)
        {
            v = default;
            string t = s.Trim();
            int dash = t.IndexOf("-r", StringComparison.OrdinalIgnoreCase);
            string head = dash >= 0 ? t.Substring(0, dash) : t;
            int rev = 0;
            if (dash >= 0 && !int.TryParse(t.Substring(dash + 2), NumberStyles.None, CultureInfo.InvariantCulture, out rev)) return false;
            if (!Version.TryParse(head.Contains('.') ? head : head + ".0", out var parsed)) return false;
            // Treat 7.1 and 7.1.0 as equal
            // because Version ranks a missing component below zero.
            var game = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build), Math.Max(0, parsed.Revision));
            v = (game, rev);
            return true;
        }

        private static int CompareTo(this (Version game, int rev) a, (Version game, int rev) b)
        {
            int c = a.game.CompareTo(b.game);
            return c != 0 ? c : a.rev.CompareTo(b.rev);
        }

        public static string FormatSize(long bytes, CultureInfo culture)
        {
            if (bytes <= 0) return "0 MB";
            double mb = bytes / (1024.0 * 1024.0);
            if (mb >= 1024) return (mb / 1024).ToString(mb >= 10 * 1024 ? "0" : "0.0", culture) + " GB";
            return mb.ToString(mb >= 10 ? "0" : "0.0", culture) + " MB";
        }
    }

    public static class Plural
    {
        // Polish uses the few form for counts ending in 2–4 except 12–14.
        // English uses it for all counts except one.
        public static string Format(string forms, long n, CultureInfo culture)
        {
            if (string.IsNullOrEmpty(forms)) return n.ToString("N0", culture);
            string[] f = forms.Split('|');
            string pick = f.Length switch
            {
                1 => f[0],
                2 => n == 1 ? f[0] : f[1],
                _ => culture.TwoLetterISOLanguageName == "pl" ? f[PolishIndex(n)] : (n == 1 ? f[0] : f[1]),
            };
            return string.Format(culture, pick, n);
        }

        public static int PolishIndex(long n)
        {
            if (n == 1) return 0;
            long d = Math.Abs(n) % 10, h = Math.Abs(n) % 100;
            return d >= 2 && d <= 4 && (h < 12 || h > 14) ? 1 : 2;
        }
    }

    public static class ReleaseNoteTitle
    {
        public static string Build(string gameName, string gameVersion, string kind, string tagline,
                                   string newVersionFormat, string newVersionNoTaglineFormat, string revisionFormat)
        {
            bool isNew = string.Equals(kind, "new_version", StringComparison.OrdinalIgnoreCase);
            if (isNew && !string.IsNullOrWhiteSpace(tagline))
                return string.Format(CultureInfo.CurrentCulture, newVersionFormat, gameName, gameVersion, tagline.Trim());
            return string.Format(CultureInfo.CurrentCulture, isNew ? newVersionNoTaglineFormat : revisionFormat, gameName, gameVersion);
        }
    }
}
