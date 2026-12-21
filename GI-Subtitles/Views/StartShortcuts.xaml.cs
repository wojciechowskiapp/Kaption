using System;
using System.Windows;
using System.Windows.Controls;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Codes;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Views
{
    /// <summary>Start page shortcuts use the existing codes reader. The row makes no requests of its own.</summary>
    public partial class StartShortcuts : UserControl
    {
        public StartShortcuts() => InitializeComponent();

        internal event Action<string> OpenUrl;
        internal Func<string> LessonUrl { get; set; }
        private GameCodesCard _card;

        internal void Apply(GameManifest game, GameCodesCard card, string language, bool leavingCodes = false)
        {
            _card = card;
            // WPF can defer reevaluating keyboard focus after a button disappears.
            // Remember the actual tab stop before changing any visibility.
            Button focused = System.Windows.Input.Keyboard.FocusedElement as Button;
            bool polish = CharacterPageLink.IsPolish(language);
            Library.Tag = polish ? "https://kaption.one/pl/biblioteka/" : "https://kaption.one/library/";
            Learn.Tag = polish ? "https://learn.kaption.one/pl/" : "https://learn.kaption.one/";
            Quests.Tag = polish ? "https://kaption.one/pl/questy/genshin-impact/#primogems"
                : "https://kaption.one/quests/genshin-impact/#primogems";
            Quests.Visibility = game?.Id == "genshin" ? Visibility.Visible : Visibility.Collapsed;
            // The game's page on the site groups its other tools (puzzle, banners, guides, planner).
            bool hub = game?.IsListed == true && CharacterPageLink.IsValidSlug(game.Site?.Hub);
            AllTools.Tag = hub ? $"{CharacterPageLink.Site}/{(polish ? "pl/gry" : "games")}/{game.Site.Hub}/" : null;
            AllTools.Visibility = hub ? Visibility.Visible : Visibility.Collapsed;

            bool active = card?.Current?.Visible == true && card.Current.Game == game?.Id;
            OnlineCodes.Tag = CodesLinks.AllCodesUrl(game, language);
            LocalCodes.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            OnlineCodes.Visibility = !active && OnlineCodes.Tag != null ? Visibility.Visible : Visibility.Collapsed;
            Visibility = Visibility.Visible;
            // Return a lost tab stop when a focused code expires. Background refreshes
            // must never activate the window or take focus from an unrelated control.
            if ((focused == Quests || focused == AllTools) && focused.Visibility == Visibility.Collapsed) Library.Focus();
            else if (leavingCodes || ((focused == LocalCodes || focused == OnlineCodes) &&
                     focused.Visibility == Visibility.Collapsed))
            {
                var target = active ? LocalCodes : OnlineCodes.Tag == null ? Library : OnlineCodes;
                target.Focus();
            }
        }

        private void Open_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Visibility: Visibility.Visible, Tag: string url })
                OpenUrl?.Invoke(sender == Learn && LessonUrl != null ? LessonUrl() : url);
        }

        private void LocalCodes_Click(object sender, RoutedEventArgs e)
        {
            if (LocalCodes.Visibility == Visibility.Visible) _card?.Reveal();
        }
    }
}
