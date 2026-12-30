using System;
using System.Collections.Generic;

namespace GI_Subtitles.Views.Shell
{
    // Map saved tab IDs to the current page and section so existing deep links still work.
    public static class SettingsNavigation
    {
        public const string Home = "Dashboard", Game = "Game", Look = "Appearance", Hotkeys = "Hotkeys",
                            Characters = "Characters", Learn = "Learn", Help = "Help", Tavern = "Tavern", More = "More";

        /// <summary>Every page, in the TabItem order of SettingsWindow.xaml.</summary>
        public static readonly IReadOnlyList<string> Pages = new[] { Home, Game, Look, Characters, Learn, More, Hotkeys, Tavern, Help };

        public static readonly IReadOnlyList<string> Rail = new[] { Home, Game, Characters, Learn, More };

        public const string SectionPacks = "Packs", SectionRegion = "Region", SectionAdvanced = "Advanced",
                            SectionCommunity = "Community", SectionLog = "Log", SectionChat = "Chat",
                            SectionPrivacy = "Privacy";

        private static readonly Dictionary<string, (string Page, string Section)> Map = new(StringComparer.OrdinalIgnoreCase)
        {
            [Home] = (Home, null),
            ["Home"] = (Home, null),
            ["Start"] = (Home, null),
            [Game] = (Game, null),
            ["Translations"] = (Game, SectionPacks),
            ["Regions"] = (Game, SectionRegion),
            ["General"] = (Game, SectionAdvanced),
            [Look] = (Look, null),
            [Hotkeys] = (Hotkeys, null),
            [Characters] = (Characters, null),
            [Learn] = (Learn, null),
            [Help] = (Help, null),
            [Tavern] = (Tavern, null),
            [More] = (More, null),
            [SectionCommunity] = (More, SectionCommunity),
            ["Logs"] = (Help, SectionLog),
            [SectionChat] = (Tavern, SectionChat),
            [SectionPrivacy] = (Help, SectionPrivacy),
        };

        public static (string Page, string Section) Resolve(string id) =>
            !string.IsNullOrWhiteSpace(id) && Map.TryGetValue(id.Trim(), out var hit) ? hit : (null, null);

    }
}
