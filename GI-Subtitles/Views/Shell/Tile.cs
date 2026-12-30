using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;

namespace GI_Subtitles.Views.Shell
{
    public static class Tile
    {
        public static readonly DependencyProperty ArtProperty = DependencyProperty.RegisterAttached(
            "Art", typeof(ImageSource), typeof(Tile), new PropertyMetadata(null));
        public static ImageSource GetArt(DependencyObject d) => (ImageSource)d.GetValue(ArtProperty);
        public static void SetArt(DependencyObject d, ImageSource value) => d.SetValue(ArtProperty, value);

        /// <summary>Which picture of the chosen game the tile shows ("codes", "endgame"): a file name in Assets/Games/[game].</summary>
        public static readonly DependencyProperty SceneProperty = DependencyProperty.RegisterAttached(
            "Scene", typeof(string), typeof(Tile), new PropertyMetadata(null, OnSceneChanged));
        public static string GetScene(DependencyObject d) => (string)d.GetValue(SceneProperty);
        public static void SetScene(DependencyObject d, string value) => d.SetValue(SceneProperty, value);

        /// <summary>The game whose pictures the tiles below show. Set once on the pages, inherited by every tile.</summary>
        public static readonly DependencyProperty GameProperty = DependencyProperty.RegisterAttached(
            "Game", typeof(string), typeof(Tile), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits, OnSceneChanged));
        public static string GetGame(DependencyObject d) => (string)d.GetValue(GameProperty);
        public static void SetGame(DependencyObject d, string value) => d.SetValue(GameProperty, value);

        /// <summary>Loads a scene; the render tests read the files directly.</summary>
        internal static Func<string, Task<ImageSource>> SceneSource { get; set; } = AmbienceArt.LoadAsync;

        private static async void OnSceneChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            string scene = (string)d.GetValue(SceneProperty), game = GetGame(d);
            if (scene == null || game == null) return;
            ImageSource art = await SceneSource(AmbienceArt.Scene(game, scene)).ConfigureAwait(true);
            if (GetGame(d) == game && GetScene(d) == scene) SetArt(d, art); // another game may have been chosen meanwhile
        }

        public static readonly DependencyProperty LogoProperty = DependencyProperty.RegisterAttached(
            "Logo", typeof(ImageSource), typeof(Tile), new PropertyMetadata(null));
        public static ImageSource GetLogo(DependencyObject d) => (ImageSource)d.GetValue(LogoProperty);
        public static void SetLogo(DependencyObject d, ImageSource value) => d.SetValue(LogoProperty, value);

        public static readonly DependencyProperty HintProperty = DependencyProperty.RegisterAttached(
            "Hint", typeof(string), typeof(Tile), new PropertyMetadata(null));
        public static string GetHint(DependencyObject d) => (string)d.GetValue(HintProperty);
        public static void SetHint(DependencyObject d, string value) => d.SetValue(HintProperty, value);

        public static readonly DependencyProperty IsChosenProperty = DependencyProperty.RegisterAttached(
            "IsChosen", typeof(bool), typeof(Tile), new PropertyMetadata(false));
        public static bool GetIsChosen(DependencyObject d) => (bool)d.GetValue(IsChosenProperty);
        public static void SetIsChosen(DependencyObject d, bool value) => d.SetValue(IsChosenProperty, value);
    }
}
