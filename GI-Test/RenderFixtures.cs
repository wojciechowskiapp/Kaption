using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GI_Subtitles.Models;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Themes;
using GI_Subtitles.Views;
using GI_Subtitles.Views.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Border = System.Windows.Controls.Border;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    // Guide and showcase renders share the live game list and version so published screenshots match the app.
    internal static class RenderFixtures
    {
        public static IReadOnlyList<GameRegionProfile> LiveProfiles =>
            GameRegionProfile.RegisteredProfiles.Where(p => !GameRegistry.IsBeta(p.GameId)).ToList();

        // The latest What's new entry supplies the release label.
        public static string PreviewVersion
        {
            get
            {
                string path = Path.Combine(RepoRoot(), "GI-Subtitles", "Resources", "WhatsNew", "entries.json");
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var versions = new List<Version>();
                foreach (var entry in doc.RootElement.GetProperty("entries").EnumerateArray())
                    if (entry.TryGetProperty("since", out var since) && Version.TryParse(since.GetString(), out var v)) versions.Add(v);
                Assert.IsTrue(versions.Count > 0, "the What's new entries name a release");
                return "v" + versions.Max().ToString(3);
            }
        }

        // Pack versions come from api.kaption.one/api/app/supported-versions on 19 November 2026.
        // Star Rail is one revision behind. Unknown games appear as pending downloads.
        private static readonly Dictionary<string, (string Installed, string Latest)> PackVersions = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Genshin"] = ("7.2.0-r12", "7.2.0-r12"),
            ["StarRail"] = ("4.7.0-r2", "4.7.0-r3"),
            ["ZZZ"] = (null, "3.3.0-r8"),
            ["WuWa"] = (null, "3.8.0"),
        };

        public static SettingsWindow.PackCardRow[] PackRows(Border host, CultureInfo culture, bool downloadingLast = false)
        {
            string L(string key, string fallback) => host.TryFindResource(key) as string ?? fallback;
            var profiles = LiveProfiles;
            return profiles.Select((profile, i) =>
            {
                PackVersions.TryGetValue(profile.GameId, out var v);
                bool downloading = downloadingLast && i == profiles.Count - 1;
                string installed = downloading ? "3.3.0-r2" : v.Installed, latest = v.Latest ?? "1.0.0";
                var (text, brush, isDownload, sub) = SettingsWindow.PackRowStatus(PackStatus.Compare(installed, latest), downloading, i == 0, installed, latest, L, culture);
                return new SettingsWindow.PackCardRow
                {
                    Name = profile.DisplayName, Version = sub, Status = text, StatusBrush = host.TryFindResource(brush) as Brush,
                    Accent = host.TryFindResource(GameLook.AccentBrushKey(profile.GameId)) as Brush ?? new SolidColorBrush(GameLook.AccentOf(profile.GameId)),
                    GameId = profile.GameId, IsActive = i == 0, IsDownload = isDownload, Tooltip = isDownload ? L("shell_Packs_Download_Tip", "") : null,
                };
            }).ToArray();
        }

        public static List<TranslationPackInfo> PackList()
        {
            var packs = new List<TranslationPackInfo>();
            foreach (var profile in LiveProfiles.Take(2))
            {
                PackVersions.TryGetValue(profile.GameId, out var v);
                bool installed = v.Installed != null && v.Installed == v.Latest;
                packs.Add(new TranslationPackInfo
                {
                    Game = profile.GameId.ToLowerInvariant(), Language = "pl", GameDisplayName = profile.DisplayName, LanguageDisplayName = "Polski",
                    DirectionLabel = "English → Polski", IsActiveTarget = packs.Count == 0, RemoteVersion = v.Latest,
                    Source = installed ? TranslationPackSource.PaidCached : TranslationPackSource.RemoteAvailable,
                    LocalPath = installed ? $@"C:\Users\Gracz\AppData\Roaming\Kaption\{profile.GameId}\TextMapPL.gisub" : null,
                    LocalSize = installed ? 92_901_376 : 0, LocalModifiedAt = DateTime.Now.AddHours(-3), LocalVersion = installed ? v.Installed : null,
                    RemoteSize = 64_487_424, RemoteUnlocked = true,
                });
            }
            return packs;
        }

        // Fixtures/scenes contains copies of site images.
        // Missing files must fail the render instead of producing blank previews.
        public static string Scene(string file)
        {
            string path = Path.Combine(RepoRoot(), "GI-Test", "Fixtures", "scenes", file);
            Assert.IsTrue(File.Exists(path), "the scene fixture is in GI-Test/Fixtures/scenes: " + path);
            return path;
        }

        // The preview uses a real Genshin dialogue scene with Polish subtitles.
        public static string DialogueScene() => Scene("en-pl-npc-dialog.jpg");

        // Exclude beta games without packs from published screenshots.
        public static void OfferLiveGamesOnly(Window window)
        {
            foreach (string panelName in new[] { "GamePicker", "StartGameTiles", "GameRadios" })
            {
                if (window.FindName(panelName) is not Panel panel) continue;
                foreach (var child in panel.Children.OfType<FrameworkElement>().ToList())
                    if (child.Tag is string tag && GameRegistry.IsBeta(tag)) panel.Children.Remove(child);
            }
        }
    }
}
