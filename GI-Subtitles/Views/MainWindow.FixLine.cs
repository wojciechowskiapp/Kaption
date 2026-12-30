using System;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Core.Input;
using GI_Subtitles.Services.Community;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Services.Usage;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    public partial class MainWindow
    {
        private const int HOTKEY_ID_8 = HotkeySettingsManager.FixLineHotkeyId;

        private readonly LastShownLineTracker _lastShownLine = new LastShownLineTracker();
        private TranslationLayers _layers;
        private OptimizedMatcher _layersMatcher;
        private SuggestFixWindow _suggestFixWindow;
        private bool _tellingNothingToFix;

        internal LastShownLineTracker LastShownLine => _lastShownLine;

        internal SuggestFixWindow OpenFixWindow => _suggestFixWindow;

        internal Action<string, string> NothingToFixNotice { get; set; }

        // A matcher change signals a new game or language.
        // Avoid registry lookups on every tick.
        private TranslationLayers LayersFor(OptimizedMatcher matcher)
        {
            if (data?.ActiveLocalPair != null)
            {
                (_layers, _layersMatcher) = (null, null); // the pack's index would stay in memory for nothing
                return null;
            }
            if (_layers == null || !ReferenceEquals(matcher, _layersMatcher))
            {
                var next = GameSwitchPending() ? TranslationLayerRegistry.For(Game, OutputLanguage)
                    : TranslationLayerRegistry.For(Config.Get("Game", "Genshin"), Config.Get("Output", "PL"));
                // Another language (or a startup that was offline): fetch
                // its community fixes, at most every 30 min.
                if (!ReferenceEquals(next, _layers))
                    CommunitySync.RefreshIfStale(next, () => App.LicenseService?.CurrentActivation?.DeviceSessionJwt);
                _layers = next;
                _layersMatcher = matcher;
            }
            return _layers;
        }

        private void RememberShownLine(TranslationLayers layers, string enKey, string shown, string pack) =>
            _lastShownLine.Record(layers.Game, layers.Lang, enKey, shown, pack, _detectedNpcName, DateTime.UtcNow);

        private string _linesOf = App.LicenseService?.LastUserId;

        // What was read, and a correction written about it, stay with the account that read it.
        private void ForgetLinesOfTheLastAccount(bool sessionEnded)
        {
            string account = App.LicenseService?.LastUserId;
            bool another = account != _linesOf;
            _linesOf = account;
            if (another || sessionEnded) _lastShownLine.Clear();
            if (_suggestFixWindow is not { } open) return;
            // The same player may sign in again and finish what they were writing. Until then nobody else reads it.
            if (another || sessionEnded && open.IsUntouched) open.Close();
            else if (sessionEnded) open.Hide();
            else if (!open.IsVisible && App.LicenseService?.IsSignedOut == false) open.Show();
        }

        // Return focus to the game after a hotkey invocation.
        internal void OpenSuggestFix(bool fromHotkey)
        {
            try
            {
                if (data?.ActiveLocalPair != null)
                {
                    TellNothingToFix(fromHotkey ? GetForegroundWindow() : IntPtr.Zero, local: true);
                    return;
                }
                var lines = _lastShownLine.Snapshot();
                var line = lines.Length == 0 ? default : lines[^1];
                var open = _suggestFixWindow;
                if (open is { IsVisible: true })
                {
                    // A new line may replace an untouched form. Preserve any edit in progress.
                    if (line.IsEmpty || line.Equals(open.Line) || !open.IsUntouched)
                    {
                        open.Activate();
                        return;
                    }
                    _suggestFixWindow = null;
                    open.CloseForNewerLine();
                }
                IntPtr returnTo = fromHotkey ? GetForegroundWindow() : IntPtr.Zero;
                if (line.IsEmpty)
                {
                    TellNothingToFix(returnTo);
                    return;
                }
                var layers = TranslationLayerRegistry.For(line.Game, line.Lang);
                if (!layers.IsLoaded) layers.EnsureLoaded();
                var window = new SuggestFixWindow(lines, layers, SuggestionSubmitter.Shared, returnTo);
                window.Closed += (s, e) =>
                {
                    if (ReferenceEquals(_suggestFixWindow, s)) _suggestFixWindow = null;
                };
                _suggestFixWindow = window;
                window.Show();
                window.Activate();
                Count(UsageItems.FixOpen);
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"Fix this line: the window could not open: {ex}");
            }
        }

        // Fullscreen games can suppress balloons. Show one dialog and return focus to the game.
        private void TellNothingToFix(IntPtr returnTo, bool local = false)
        {
            if (_tellingNothingToFix) return;
            var (title, body) = local
                ? (LocalizedString("LocalMap_Title", "Subtitles from local files"),
                    LocalizedString("LocalMap_NoFix", "Community corrections are only available for Kaption packs."))
                : NothingToFixText(
                HotkeySettingsManager.DescribeBinding(HotkeySettingsManager.FixLineHotkeyId), LocalizedString);
            _tellingNothingToFix = true;
            try
            {
                if (NothingToFixNotice != null) NothingToFixNotice(title, body);
                else ModernDialog.Info(owner: null, title: title, body: body);
            }
            finally
            {
                _tellingNothingToFix = false;
            }
            RestoreForeground(returnTo);
        }

        internal static (string Title, string Body) NothingToFixText(string combo, Func<string, string, string> localize)
        {
            string title = localize("fix_Nothing_Title", "No line to fix yet");
            string body = combo == null
                ? localize("fix_Nothing_Body_Tray",
                    "Start translating. When a subtitle you want to fix is on screen, right-click the Kaption icon by the clock and pick Fix the last subtitle.")
                : SuggestFixWindow.FormatOr(localize("fix_Nothing_Body", "Start translating. When a subtitle you want to fix is on screen, press {0}."), combo);
            return (title, body);
        }
    }
}
