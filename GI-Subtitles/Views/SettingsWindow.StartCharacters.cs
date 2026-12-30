using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Usage;
using GI_Subtitles.Services.Today;
using GI_Subtitles.Views.Shell;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // Read once per game and day off the UI thread.
    // A tray launch must not fetch character data until Start is visible.
    public partial class SettingsWindow
    {
        private const int FaceSize = 92;
        private string _facesFor;
        private int _facesRun;

        private void InitializeStartCharacters()
        {
            if (StartCharacters == null) return;
            StartCharacters.Open += OpenCharacterFromStart;
            CharacterCatalogService.CatalogChanged += OnCharacterDataChanged;
            IsVisibleChanged += (_, _) => StartCameIntoView();
            StateChanged += (_, _) => StartCameIntoView();
            NavTabs.SelectionChanged += (_, e) => { if (ReferenceEquals(e.OriginalSource, NavTabs)) StartCameIntoView(); };
            Closed += (_, _) => CharacterCatalogService.CatalogChanged -= OnCharacterDataChanged;
        }

        private void StartCameIntoView()
        {
            UpdateDashboardStatus();
            RefreshStartCharacters();
            CountSpotlight();
        }

        // Raised from the thread that brought the new data.
        private void OnCharacterDataChanged(string game)
        {
            if (Dispatcher.HasShutdownStarted) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                // Also after a read that found nothing: on a new install the data comes later than the page.
                if (!string.Equals(WireId(game), WireId(Config.Get("Game", Game) ?? "Genshin"), StringComparison.OrdinalIgnoreCase)) return;
                _facesFor = null;
                RefreshStartCharacters();
            }));
        }

        // Settings may hold an older name ("Zenless"), and the thread that brings new data uses the game's id ("zzz").
        private static string WireId(string game) => GameRegionProfile.Get(game)?.GameId ?? game;

        private async void RefreshStartCharacters()
        {
            string game = Config.Get("Game", Game) ?? "Genshin";
            if (!StartPageInView()) return;
            // A game without pages on the site has no character data either.
            bool hasPages = GameRegistry.Current.Find(game)?.Site != null;
            StartCharacters.Visibility = hasPages ? Visibility.Visible : Visibility.Collapsed;
            if (!hasPages) return;
            // The day counts too: a character comes out, and "New" ends.
            string wanted = $"{WireId(game)}|{DateTime.UtcNow:yyyy-MM-dd}";
            if (string.Equals(wanted, _facesFor, StringComparison.OrdinalIgnoreCase)) return;
            int run = ++_facesRun;
            _facesFor = wanted;
            try
            {
                var icons = CharacterImageCache.ForGame(game);
                var items = await Task.Run(async () =>
                {
                    // A personal farming plan needs the full skills and material lists.
                    var names = await (FarmCardSettings.IsGame(game) && FarmCardSettings.Uid != null
                        ? CharacterCatalogService.GetAsync(game) : CharacterCatalogService.NamesAsync(game)).ConfigureAwait(false);
                    var now = DateTimeOffset.UtcNow;
                    return NewestCharacters.Pick(names, now, StartCharacters.Most).Select(c =>
                    {
                        var item = CharactersPage.MakeItem(c, names, null, icons);
                        item.IsNew = NewestCharacters.IsNew(c, now);
                        IconImages.Load(item.IconPath, FaceSize); // decoded here, so the page only draws it
                        return item;
                    }).ToList();
                }).ConfigureAwait(true);
                if (run != _facesRun) return; // another game was picked meanwhile
                StartCharacters.Show(items);
                var missing = items.Where(i => i.IconPath == null && i.IconUrl != null).ToList();
                // Nothing to show (a file held for a moment), or the player has left Start: the next look reads and asks again.
                if (items.Count == 0 || (missing.Count > 0 && !StartPageInView()))
                {
                    _facesFor = null;
                    return;
                }
                await Task.WhenAll(missing.Select(async item =>
                {
                    string path = await Task.Run(async () =>
                    {
                        string saved = await icons.GetAsync(item.IconUrl).ConfigureAwait(false);
                        IconImages.Load(saved, FaceSize);
                        return saved;
                    }).ConfigureAwait(true);
                    if (path != null) item.IconPath = path;
                })).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Logger.Log.Info($"Portraits on Start skipped: {ex.Message}");
                if (run != _facesRun) return;
                _facesFor = null; // the next look tries again
            }
        }

        private void OpenCharacterFromStart(string id)
        {
            Count(UsageItems.LinkCharacters);
            if (id != null) CharactersPage.OpenWhenReady(id);
            SelectTabByTag(SettingsNavigation.Characters);
        }
    }
}
