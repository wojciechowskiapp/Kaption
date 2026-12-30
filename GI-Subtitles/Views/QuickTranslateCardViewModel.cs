using System;
using CommunityToolkit.Mvvm.ComponentModel;
using GI_Subtitles.Core.Settings;
using GI_Subtitles.Services.QuickTranslate;

namespace GI_Subtitles.Views
{
    // Changes apply to the next Ctrl+Q popup.
    public sealed partial class QuickTranslateCardViewModel : ObservableObject
    {
        private readonly ISettingsStore _store;
        private readonly bool _loaded; // false while the constructor shows the saved values: showing is not a choice

        public QuickTranslateCardViewModel(ISettingsStore store)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            var saved = QuickTranslateSettings.Load(store);
            Mode = saved.CloseMode;
            Seconds = saved.Seconds;
            FontSize = saved.FontSize;
            AutoGuide = saved.AutoGuide;
            _loaded = true;
        }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsAuto), nameof(IsTimed), nameof(IsManual), nameof(IsSecondsRowVisible), nameof(IsPreviewTimerVisible))]
        public partial QuickTranslateCloseMode Mode { get; set; }

        [ObservableProperty]
        public partial int Seconds { get; set; }

        [ObservableProperty]
        public partial int FontSize { get; set; }

        [ObservableProperty]
        public partial bool AutoGuide { get; set; }

        partial void OnAutoGuideChanged(bool value)
        {
            if (_loaded) _store.Set(QuickTranslateSettings.AutoGuideKey, value);
        }

        // WPF writes false for the old radio button too. Commit only the new true value.
        public bool IsAuto { get => Mode == QuickTranslateCloseMode.Auto; set { if (value) Mode = QuickTranslateCloseMode.Auto; } }
        public bool IsTimed { get => Mode == QuickTranslateCloseMode.Timed; set { if (value) Mode = QuickTranslateCloseMode.Timed; } }
        public bool IsManual { get => Mode == QuickTranslateCloseMode.Manual; set { if (value) Mode = QuickTranslateCloseMode.Manual; } }

        public bool IsSecondsRowVisible => Mode == QuickTranslateCloseMode.Timed;

        public bool IsPreviewTimerVisible => Mode != QuickTranslateCloseMode.Manual;

        // Store mode names and integer sizes
        // so older versions can still read them after rollback.
        partial void OnModeChanged(QuickTranslateCloseMode value)
        {
            if (_loaded) _store.Set(QuickTranslateSettings.CloseModeKey, value.ToString());
        }

        partial void OnSecondsChanged(int value)
        {
            if (_loaded) _store.SetDeferred(QuickTranslateSettings.SecondsKey, value);
        }

        partial void OnFontSizeChanged(int value)
        {
            if (_loaded) _store.SetDeferred(QuickTranslateSettings.FontSizeKey, value);
        }
    }
}
