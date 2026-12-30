namespace GI_Subtitles.Services.Rendering
{
    // Share defaults with the benchmark renderer so its output matches the app.
    public static class SubtitleOverlayDefaults
    {
        /// <summary>Config "Size": subtitle font size in DIPs.</summary>
        public const int FontSize = 22;

        public const string FontFamily = OverlayFonts.SourceSans;

        // Older builds wrote Segoe UI automatically, even without a user choice.
        public const string LegacyFontFamily = "Segoe UI";

        /// <summary>Config "SubtitleBgOpacity": alpha of the black panel, 0-255.</summary>
        public const int BackgroundOpacity = 176;

        /// <summary>Config "MaxOverlayWidth" (DIPs) and "MaxOverlayHeight" (0 = auto).</summary>
        public const int MaxOverlayWidth = 900;
        public const int MaxOverlayHeight = 0;

        public const bool AutoShrinkText = true;
        public const double MinFontSize = 12;

        public const int PreferredMaxLines = 2;

        /// <summary>Config "UiRefreshInterval": UI timer period in ms.</summary>
        public const int UiRefreshIntervalMs = 150;

        public const double IdleHideSeconds = 1.0;

        /// <summary>The "subtitles show up here" box leaves after this long with the game in front.</summary>
        public const double ReadyBoxSeconds = 12;

        public const int WordSampleStarts = 3;
        public const double WordsOnSeconds = 3;

        /// <summary>A line asked for with Ctrl+1 while translation is stopped stays this long.</summary>
        public const double ForcedLineSeconds = 8;

        /// <summary>A panel let go this close (DIPs) to where it was grabbed was clicked, not moved.</summary>
        public const double DragThreshold = 3;

        // Windows reduced motion disables fades and resizing animations.
        public const int IdleFadeOutMs = 160;
        public const int ContainerFadeInMs = 120;
        public const int TextFadeInMs = 120;

        public const int ResizeMs = 140;

        /// <summary>Text that comes back within this window repaints without a fade.</summary>
        public const double RecentRestoreSeconds = 3.0;
    }
}
