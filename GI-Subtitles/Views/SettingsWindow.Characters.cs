using System.Linq;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Translation;

namespace GI_Subtitles.Views
{
    public partial class SettingsWindow : ICharacterPageHost
    {
        internal System.Collections.Generic.IReadOnlyList<System.Drawing.Rectangle> ScanMasks() =>
            OverlayScreenAreas?.Invoke() ?? System.Array.Empty<System.Drawing.Rectangle>();

        OptimizedMatcher ICharacterPageHost.CharacterPack => Matcher;
        bool ICharacterPageHost.IsCharacterPackReady => IsMatcherReady;
        string ICharacterPageHost.CharacterGame => Config.Get("Game", Game) ?? "Genshin";
        string ICharacterPageHost.QuickTranslateShortcut =>
            _hotkeys?.FirstOrDefault(h => h.Id == Services.Hints.HintCatalog.KeyQuickTranslate &&
                                         h.SelectedKey != '\0' && !_hotkeysRefused.Contains(h.Id))?.GetHotkeyText();

        // Normalize case and diacritics but preserve whitespace.
        internal static string FoldForSearch(string s) => CharactersPage.FoldForSearch(s);

        internal static bool NeedsRetranslation(object translatedWith, object current, bool currentReady) =>
            CharactersPage.NeedsRetranslation(translatedWith, current, currentReady);
    }
}
