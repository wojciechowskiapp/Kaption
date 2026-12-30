using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GI_Subtitles.Services.Games;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views.Shell
{
    // Pictures of the games, one folder each (Assets/Games). Decoded off the UI thread and frozen for sharing.
    // A missing one leaves the plain surface.
    public static class AmbienceArt
    {
        /// <summary>A face of each game over the dots: signing in.</summary>
        public const string Welcome = "all";
        /// <summary>The dots alone: the licence, whose card fills the window.</summary>
        public const string Dots = "dots";
        /// <summary>The side of the setup window.</summary>
        public const string SetupRail = "rail";
        private const int Heroes = 3;
        private static readonly ConcurrentDictionary<string, Task<ImageSource>> Cache = new(StringComparer.OrdinalIgnoreCase);

        // Unknown spellings use the first game's folder.
        public static string ForGame(string gameTag)
        {
            var registry = GameRegistry.Current;
            return (registry.FindLoose(gameTag) ?? registry.Default)?.Look?.Ambience ?? "genshin";
        }

        public static string World(string gameTag) => ForGame(gameTag) + "/world";

        /// <summary>The wide strip on Start: another place of the same game every day.</summary>
        public static string Hero(string gameTag, DateTime day) => $"{ForGame(gameTag)}/hero{day.DayOfYear % Heroes + 1}";

        public static string Scene(string gameTag, string scene) => $"{ForGame(gameTag)}/{scene}";

        public static Task<ImageSource> LoadAsync(string asset) => Cache.GetOrAdd(asset, a => Task.Run(() => Decode(PackUri(a))));

        // Decode at tile size to avoid retaining a full-size image for every game.
        public static Task<ImageSource> LoadSmallAsync(string asset) =>
            Cache.GetOrAdd(asset + "@small", _ => Task.Run(() => Decode(PackUri(asset), 480)));

        private static Uri PackUri(string asset) =>
            new($"pack://application:,,,/{typeof(AmbienceArt).Assembly.GetName().Name};component/Assets/Games/{FileOf(asset)}", UriKind.Absolute);

        internal static string FileOf(string asset) => asset + ".jpg";

        public static ImageSource LoadFile(string path) => Decode(new Uri(path, UriKind.Absolute));

        private static ImageSource Decode(Uri uri, int width = 0)
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = uri;
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                if (width > 0) bmp.DecodePixelWidth = width;
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch (Exception ex)
            {
                Logger.Log.Info($"Game picture {uri} unavailable: {ex.Message}");
                return null;
            }
        }
    }
}
