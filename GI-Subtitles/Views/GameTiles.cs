using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Views.Shell;

namespace GI_Subtitles.Views
{
    internal static class GameTiles
    {
        private static readonly ConcurrentDictionary<string, ImageSource> Logos = new(StringComparer.OrdinalIgnoreCase);

        internal static List<T> Build<T>(Panel host, IEnumerable<GameRegionProfile> games) where T : ButtonBase, new()
        {
            host.Children.Clear();
            var tiles = new List<T>();
            foreach (GameRegionProfile game in games)
            {
                var tile = new T { Tag = game.GameId };
                GamePickerContent.Apply(tile, game);
                tile.SetResourceReference(FrameworkElement.StyleProperty, "PictureTile");
                Tile.SetLogo(tile, LogoOf(game.GameId));
                _ = ShowArtAsync(tile, game.GameId);
                host.Children.Add(tile);
                tiles.Add(tile);
            }
            return tiles;
        }

        internal static void Choose(IEnumerable<ButtonBase> tiles, string gameId)
        {
            foreach (ButtonBase tile in tiles) Tile.SetIsChosen(tile, string.Equals(tile.Tag as string, gameId, StringComparison.OrdinalIgnoreCase));
        }

        // Newer packs arrive automatically with the game.
        internal static void ShowPacks(IEnumerable<ButtonBase> tiles, IReadOnlyList<SettingsWindow.PackCardRow> rows, Func<string, string, string> L)
        {
            foreach (ButtonBase tile in tiles)
            {
                var row = rows.FirstOrDefault(r => string.Equals(r.GameId, tile.Tag as string, StringComparison.OrdinalIgnoreCase));
                Tile.SetHint(tile, row == null || string.IsNullOrEmpty(row.Status) ? null
                    : row.IsDownload ? L("shell_Tile_NewerPack", "newer pack ready") : row.Status);
            }
        }

        private static async Task ShowArtAsync(DependencyObject tile, string gameId) =>
            Tile.SetArt(tile, await AmbienceArt.LoadSmallAsync(AmbienceArt.Scene(gameId, "game")).ConfigureAwait(true));

        // Only listed games may name an embedded icon. Keep the name visible if art is missing.
        private static ImageSource LogoOf(string gameId) =>
            GameRegistry.Current.Find(gameId) is { } game ? Logos.GetOrAdd(game.Id, ReadLogo) : null;

        private static ImageSource ReadLogo(string id)
        {
            using var stream = typeof(GameTiles).Assembly.GetManifestResourceStream($"Kaption.GameIcons.{id}.png");
            if (stream == null) return null;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.DecodePixelWidth = 96;
            image.EndInit();
            image.Freeze();
            return image;
        }
    }
}
