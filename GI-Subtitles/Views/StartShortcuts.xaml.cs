using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using GI_Subtitles.Services.Cards;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Codes;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Usage;
using GI_Subtitles.Views.Shell;

namespace GI_Subtitles.Views
{
    // Build links from the game manifest so shortcuts remain available offline.
    public partial class StartShortcuts : UserControl
    {
        public StartShortcuts() => InitializeComponent();

        internal event Action<string> OpenUrl;
        internal event Action OpenBuildCard;

        internal void Apply(GameManifest game, string language, Func<string, string, string> L)
        {
            bool polish = CharacterPageLink.IsPolish(language);
            string hub = game?.IsListed == true && CharacterPageLink.IsValidSlug(game.Site?.Hub) ? game.Site.Hub + "/" : "";
            string Page(string pl, string en) => $"{CharacterPageLink.Site}/{(polish ? "pl/" + pl : en)}/{hub}";
            string Section(string pl, string en) => $"{CharacterPageLink.Site}/{(polish ? "pl/" + pl : en)}/";

            AllTools.Tag = hub.Length > 0 ? Page("gry", "games") : polish ? $"{CharacterPageLink.Site}/pl/" : $"{CharacterPageLink.Site}/";
            OnlineCodes.Tag = CodesLinks.AllCodesUrl(game, language) ?? Section("kody", "codes");
            Builds.Tag = Page("postacie", "characters");
            Endgame.Tag = Section("endgame", "endgame");
            string quests = game?.Site?.Quests; // the part of the game's quest list the tile opens
            Quests.Tag = Page("questy", "quests") + (string.IsNullOrEmpty(quests) ? "" : "#" + quests);
            Banners.Tag = Page("banery", "banners");
            Guess.Tag = Page("zgadnij", "guess");
            Planner.Tag = Section("narzedzia", "tools");
            TierList.Tag = Page("tier-lista", "tier-list");
            Library.Tag = Section("biblioteka", "library");

            string currency = game?.Site?.Currency;
            Tile.SetHint(OnlineCodes, string.IsNullOrWhiteSpace(currency) ? L("start_Tools_Codes_Hint", "Free rewards")
                : string.Format(CultureInfo.CurrentUICulture, L("start_Tools_Codes_Hint_Format", "Free {0}"), currency));

            // Two places change with the game: not every game has quest guides on the site, and the card maker knows three.
            Swap(Quests, Banners, hub.Length > 0 && !string.IsNullOrEmpty(quests));
            Swap(BuildCard, Planner, BuildCardLink.CardGame(game?.GameId) != null);
        }

        // Preserve keyboard focus when another tile takes the same slot.
        private static void Swap(Button first, Button second, bool showFirst)
        {
            Button shown = showFirst ? first : second, hidden = showFirst ? second : first;
            bool focused = System.Windows.Input.Keyboard.FocusedElement == hidden;
            shown.Visibility = Visibility.Visible;
            if (focused) shown.Focus();
            hidden.Visibility = Visibility.Collapsed;
        }

        private void Open_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Visibility: Visibility.Visible, Tag: string url }) return;
            OpenUrl?.Invoke(url);
            UsageCounters.Default.Add(
                sender == OnlineCodes ? UsageItems.CodesOpen
                : sender == Library ? UsageItems.LinkLibrary
                : sender == Quests ? UsageItems.LinkQuests
                : sender == Builds ? UsageItems.LinkBuilds
                : sender == Endgame ? UsageItems.LinkEndgame
                : sender == TierList ? UsageItems.LinkTierList
                : sender == Guess ? UsageItems.LinkGuess
                : sender == Banners ? UsageItems.LinkBanners
                : sender == Planner ? UsageItems.LinkTools
                : UsageItems.LinkOther);
        }

        private void BuildCard_Click(object sender, RoutedEventArgs e) => OpenBuildCard?.Invoke();
    }
}
