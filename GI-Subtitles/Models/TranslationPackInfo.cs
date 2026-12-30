using System;
using System.ComponentModel;

namespace GI_Subtitles.Models
{
    public enum TranslationPackSource
    {
        // A cache alone cannot establish the source of a local translation.
        LocalCache,
        // DictionarySync encrypts downloaded packs with a machine-bound key.
        PaidCached,
        // The current tier allows download from /api/license/files.
        RemoteAvailable,
        // Show locked packs so players can see what a higher tier unlocks.
        RemoteLocked,
        // Only a target-language check can report a missing pack. Inventory scans list existing packs.
        Missing,
    }

    public enum PackUse
    {
        InUse,
        // Subtitles keep using the previous pack until loading finishes.
        Loading,
        AfterRestart,
        // The selected pack may be unavailable locally or unreadable.
        SelectedOnly,
    }

    // Combines local files and server offers for one game and target language.
    public sealed class TranslationPackInfo : INotifyPropertyChanged
    {
        // Matches Config["Game"].
        public string Game { get; set; }

        // Two-letter target code from Config["Output"].
        public string Language { get; set; }

        public string GameDisplayName { get; set; }

        public string LanguageDisplayName { get; set; }

        private string _directionLabel;
        // OCR input language applies to the whole app. Hide the direction until the source is known.
        public string DirectionLabel
        {
            get => _directionLabel;
            set { if (_directionLabel != value) { _directionLabel = value; Raise(nameof(DirectionLabel)); Raise(nameof(HasDirection)); } }
        }

        public bool HasDirection => !string.IsNullOrEmpty(_directionLabel);

        private TranslationPackSource _source;
        public TranslationPackSource Source
        {
            get => _source;
            set { if (_source != value) { _source = value; Raise(nameof(Source)); Raise(nameof(SourceLabel)); Raise(nameof(RowTooltip)); } }
        }

        private string _localPath;
        public string LocalPath
        {
            get => _localPath;
            set { if (_localPath != value) { _localPath = value; Raise(nameof(LocalPath)); Raise(nameof(IsInstalled)); Raise(nameof(RowTooltip)); } }
        }

        private long _localSize;
        /// <summary>On-disk size in bytes. 0 if not installed.</summary>
        public long LocalSize
        {
            get => _localSize;
            set { if (_localSize != value) { _localSize = value; Raise(nameof(LocalSize)); Raise(nameof(SizeLabel)); } }
        }

        private DateTime? _localModifiedAt;
        public DateTime? LocalModifiedAt
        {
            get => _localModifiedAt;
            set { if (_localModifiedAt != value) { _localModifiedAt = value; Raise(nameof(LocalModifiedAt)); Raise(nameof(ModifiedLabel)); } }
        }

        private string _sourceFilePath;
        // A sibling TextMap<Lang>.json or .gisub is the likely source.
        // An orphan cache has no verifiable origin.
        public string SourceFilePath
        {
            get => _sourceFilePath;
            set { if (_sourceFilePath != value) { _sourceFilePath = value; Raise(nameof(SourceFilePath)); Raise(nameof(HasLocalSource)); Raise(nameof(SourceLabel)); } }
        }

        // Bytes, or zero when unknown.
        public long SourceFileSize { get; set; }

        public DateTime? SourceModifiedAt { get; set; }

        public bool HasLocalSource => !string.IsNullOrEmpty(SourceFilePath);

        /// <summary>Backend file_version_id when this pack is listed on /api/license/files.</summary>
        public string RemoteFileVersionId { get; set; }

        private string _remoteVersion;
        public string RemoteVersion
        {
            get => _remoteVersion;
            set { if (_remoteVersion != value) { _remoteVersion = value; Raise(nameof(RemoteVersion)); Raise(nameof(CanUpdate)); Raise(nameof(VersionLabel)); } }
        }

        private string _localVersion;
        // Only paid-dicts\manifest.json supplies a comparable version.
        // Local caches cannot be checked for staleness.
        public string LocalVersion
        {
            get => _localVersion;
            set { if (_localVersion != value) { _localVersion = value; Raise(nameof(LocalVersion)); Raise(nameof(CanUpdate)); Raise(nameof(VersionLabel)); } }
        }

        /// <summary>Wire size of the .gisub-dist in bytes when known.</summary>
        public long RemoteSize { get; set; }

        // Null for unlisted packs.
        public string RemoteMinTier { get; set; }

        /// <summary>Whether the caller's effective_tier is sufficient to download.</summary>
        public bool RemoteUnlocked { get; set; }

        public bool IsInstalled => !string.IsNullOrEmpty(LocalPath);

        public string StatusLabel
        {
            get
            {
                switch (Source)
                {
                    case TranslationPackSource.LocalCache: return L("shell_Pack_Status_Local", "On this PC");
                    case TranslationPackSource.PaidCached: return L("shell_Pack_Status_Installed", "Installed");
                    case TranslationPackSource.RemoteAvailable: return L("shell_Pack_Status_Available", "Available");
                    case TranslationPackSource.RemoteLocked: return L("shell_Pack_Status_Locked", "Locked");
                    case TranslationPackSource.Missing: return L("shell_Pack_Status_Missing", "Not installed");
                    default: return "?";
                }
            }
        }

        public string SourceLabel
        {
            get
            {
                switch (Source)
                {
                    case TranslationPackSource.LocalCache:
                        return HasLocalSource
                            ? L("shell_Pack_Source_Local", "Built from a source file on this PC.")
                            : L("shell_Pack_Source_LocalUnknown", "Found on this PC, origin unknown (probably from an older install).");
                    case TranslationPackSource.PaidCached:
                        return L("shell_Pack_Source_Paid", "Downloaded from Kaption and locked to this PC.");
                    case TranslationPackSource.RemoteAvailable:
                        return L("shell_Pack_Source_Available", "Ready to download.");
                    case TranslationPackSource.RemoteLocked:
                        return RemoteMinTier != null
                            ? string.Format(L("shell_Pack_Source_Locked_Format", "Needs {0}. Upgrade to unlock."), RemoteMinTier)
                            : L("shell_Pack_Source_LockedNoTier", "Locked on your plan.");
                    case TranslationPackSource.Missing:
                        return L("shell_Pack_Source_Missing", "Nothing on this PC and nothing to download on your plan.");
                    default: return string.Empty;
                }
            }
        }

        public string VersionLabel => !string.IsNullOrEmpty(LocalVersion) ? LocalVersion : RemoteVersion ?? string.Empty;

        // Keep technical details in the tooltip so the row fits on one line.
        public string RowTooltip => string.IsNullOrEmpty(LocalPath) ? SourceLabel : SourceLabel + "\n" + LocalPath;

        public string SizeLabel
        {
            get
            {
                long bytes = LocalSize > 0 ? LocalSize : RemoteSize;
                if (bytes <= 0) return string.Empty;
                return FormatSize(bytes);
            }
        }

        public string ModifiedLabel
        {
            get
            {
                if (!LocalModifiedAt.HasValue) return string.Empty;
                var dt = LocalModifiedAt.Value;
                var age = DateTime.Now - dt;
                if (age.TotalSeconds < 60) return L("shell_Pack_JustNow", "just now");
                if (age.TotalMinutes < 60) return string.Format(L("shell_Pack_MinAgo_Format", "{0} min ago"), (int)age.TotalMinutes);
                if (age.TotalHours < 24) return string.Format(L("shell_Pack_HoursAgo_Format", "{0} h ago"), (int)age.TotalHours);
                if (age.TotalDays < 7) return string.Format(L("shell_Pack_DaysAgo_Format", "{0} d ago"), (int)age.TotalDays);
                return dt.ToString("yyyy-MM-dd");
            }
        }

        public bool CanOpenFolder => IsInstalled;

        // Reserve downloads for missing packs. Sync Now can replace a local cache.
        public bool CanDownload =>
            Source == TranslationPackSource.RemoteAvailable && !IsInstalled;

        public bool CanUpdate =>
            Source == TranslationPackSource.PaidCached
            && !string.IsNullOrEmpty(RemoteVersion)
            && !string.IsNullOrEmpty(LocalVersion)
            && !string.Equals(RemoteVersion, LocalVersion, StringComparison.Ordinal)
            && RemoteUnlocked;

        private bool _isActiveTarget;
        // The configured target may differ from the pack currently supplying subtitles.
        public bool IsActiveTarget
        {
            get => _isActiveTarget;
            set
            {
                if (_isActiveTarget != value)
                {
                    _isActiveTarget = value;
                    Raise(nameof(IsActiveTarget));
                    Raise(nameof(ActiveLabel));
                    Raise(nameof(RowHighlightOpacity));
                }
            }
        }

        private PackUse _use;
        public PackUse Use
        {
            get => _use;
            set { if (_use != value) { _use = value; Raise(nameof(Use)); Raise(nameof(ActiveLabel)); } }
        }

        public string ActiveLabel => !_isActiveTarget ? string.Empty : _use switch
        {
            PackUse.Loading => L("shell_Pack_Loading", "Loading…"),
            PackUse.AfterRestart => L("Dash_Status_RestartRequired", "Selected, restart required"),
            PackUse.SelectedOnly => L("shell_Pack_Selected", "Selected"),
            _ => L("shell_Pack_Active", "In use"),
        };

        /// <summary>Resource lookup for hosts without a WPF Application (render tests); the app leaves it null.</summary>
        internal static Func<string, object> Lookup;

        private static string L(string key, string fallback)
            => (Lookup?.Invoke(key) ?? System.Windows.Application.Current?.TryFindResource(key)) as string ?? fallback;

        public double RowHighlightOpacity => _isActiveTarget ? 0.08 : 0.0;

        public event PropertyChangedEventHandler PropertyChanged;

        private void Raise(string name)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        private static string FormatSize(long bytes)
        {
            const long KB = 1024;
            const long MB = KB * 1024;
            const long GB = MB * 1024;
            if (bytes >= GB) return $"{bytes / (double)GB:0.##} GB";
            if (bytes >= MB) return $"{bytes / (double)MB:0.#} MB";
            if (bytes >= KB) return $"{bytes / (double)KB:0.#} KB";
            return $"{bytes} B";
        }
    }
}
