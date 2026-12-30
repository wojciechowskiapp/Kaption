using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Cards;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Views.Shell;
using GI_Subtitles.Services.Usage;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    // The build page uses a screen reading or the last saved UID.
    // Players can review and forget it in Privacy.
    public partial class SettingsWindow
    {
        private bool _buildCardBusy;

        internal Action<string> OpenUrl { get; set; } = OpenUrlInBrowser;

        internal Func<string, Task<UidReadResult>> ReadUidFromScreen { get; set; }

        internal Func<string, PaddleOCRSharp.PaddleOCREngine, IReadOnlyList<System.Drawing.Rectangle>, TimeSpan, UidReadResult> ReadGameScreen { get; set; }
            = (game, reader, exclude, budget) => UidReader.ReadFromGame(game, reader, exclude, budget);

        // Mask overlay bounds in physical screen pixels along with this window.
        internal Func<IReadOnlyList<System.Drawing.Rectangle>> OverlayScreenAreas { get; set; }

        private async void OpenBuildCardFromStart() => await OpenBuildCardAsync(ShowStartBuildCardNote);

        Task ICharacterPageHost.OpenBuildCardAsync(Action<string> showNote) => OpenBuildCardAsync(showNote);

        // Ignore repeat clicks while reading the UID.
        internal async Task OpenBuildCardAsync(Action<string> showNote)
        {
            if (_buildCardBusy) return;
            _buildCardBusy = true;
            try
            {
                string game = GameRegionProfile.Get(Config.Get("Game", "Genshin") ?? "Genshin").GameId;
                if (BuildCardMemory.Recall(game) == null)
                    showNote?.Invoke(L("card_Reading", "Reading the UID from the game screen…"));
                var reader = ReadUidFromScreen ?? ReadUidOffTheScreenAsync;
                BuildCardTarget target = await BuildCardEntry.ResolveAsync(game, SiteLanguage(), () => reader(game));
                OpenUrl?.Invoke(target.Url);
                Count(UsageItems.BuildCard);
                showNote?.Invoke(BuildCardLine(target, game, Engine == EngineStatus.Failed, L));
                string how = target.Source switch
                {
                    UidSource.Remembered => "the remembered UID",
                    UidSource.Screen => "the UID read from the screen",
                    _ => "no UID",
                };
                Logger.Log.Info($"Build card opened for {game} with {how}.");
                OnPlayerChanged();
                if (target.Source == UidSource.Screen && IsVisible) RefreshFarmBlock(); // offered there, and it may set the server
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Build card: {ex.GetType().Name}: {ex.Message}");
                showNote?.Invoke(null);
            }
            finally
            {
                _buildCardBusy = false;
            }
        }

        // Tell players which UID was saved and how to forget it.
        // Star Rail and ZZZ show the UID in their menus.
        internal static string BuildCardLine(BuildCardTarget target, string gameId, bool readerFailed, Func<string, string, string> L)
        {
            if (target.Uid != null)
                return string.Format(CultureInfo.CurrentCulture, L("card_Opened_Format", "Opened with UID {0}. Not yours? Forget it under More › Help › Privacy."), target.Uid);
            if (target.ReadOutcome == UidReadOutcome.NoReader && !readerFailed)
                return L("card_Reader_Loading", "The text reader is still loading. Try again in a moment.");
            string line = L("card_Uid_NotRead", "Couldn't read the UID from the game screen. Type it on the page.");
            if (!UidReader.ShowsUidOnlyInMenus(gameId)) return line;
            string menu = L("card_Uid_MenuHint", "In Star Rail and ZZZ open the game menu (Esc), the UID is shown there.");
            return line + " " + menu;
        }

        // The page's language follows the strings in use, like the Characters page's own link.
        private string SiteLanguage() => TryFindResource("Char_SiteLocale") as string ?? UiLanguage.Current;

        // Allow more time during translation
        // because a dialogue pass may still hold the shared reader.
        private Task<UidReadResult> ReadUidOffTheScreenAsync(string game)
        {
            var reader = Engine == EngineStatus.Ready ? engine : null;
            var exclude = CaptureExclusions();
            bool translating = IsOcrRunning?.Invoke() == true;
            TimeSpan budget = UidReader.BudgetFor(translating);
            var read = ReadGameScreen ?? ((g, r, x, b) => UidReader.ReadFromGame(g, r, x, b));
            return Task.Run(() =>
            {
                UidReadResult result = read(game, reader, exclude, budget);
                Logger.Log.Info($"Build card UID read for {game}: {result.Outcome}" +
                                (result.Corner == UidCorner.None ? "" : $" ({result.Corner})") +
                                $" in {result.Elapsed.TotalMilliseconds:0} ms of a {budget.TotalMilliseconds:0} ms budget" +
                                (translating ? " (translating)" : "") + $", {exclude.Count} area(s) masked.");
                return result;
            });
        }

        private IReadOnlyList<System.Drawing.Rectangle> CaptureExclusions()
        {
            var areas = new List<System.Drawing.Rectangle>(OwnWindowArea());
            try
            {
                foreach (var area in OverlayScreenAreas?.Invoke() ?? Array.Empty<System.Drawing.Rectangle>())
                    if (area.Width > 0 && area.Height > 0) areas.Add(area);
            }
            catch (Exception ex)
            {
                Logger.Log.Info($"Build card: overlay bounds unavailable: {ex.Message}");
            }
            return areas;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowBounds
        {
            public int Left, Top, Right, Bottom;
        }

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out WindowBounds rect);

        // Include this window in the mask because it can cover the UID.
        private IReadOnlyList<System.Drawing.Rectangle> OwnWindowArea()
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero || !IsVisible || WindowState == WindowState.Minimized || !GetWindowRect(hwnd, out var r))
                    return Array.Empty<System.Drawing.Rectangle>();
                return new[] { System.Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom) };
            }
            catch (Exception ex)
            {
                Logger.Log.Info($"Build card: own window bounds unavailable: {ex.Message}");
                return Array.Empty<System.Drawing.Rectangle>();
            }
        }

        private void ShowStartBuildCardNote(string text)
        {
            if (BuildCardNote == null) return;
            BuildCardNote.Text = text ?? string.Empty;
            BuildCardNote.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void RefreshBuildCardMemory() =>
            ApplyBuildCardMemoryTo(FindName, BuildCardMemory.All(), L, CultureInfo.CurrentUICulture, BuildCardMemory.RemovalOwed);

        // Keep removal available after a failed attempt even if there is no visible UID.
        internal static void ApplyBuildCardMemoryTo(Func<string, object> find, IReadOnlyList<(string GameId, string Uid)> remembered,
            Func<string, string, string> L, CultureInfo culture, bool removalOwed = false)
        {
            remembered ??= Array.Empty<(string, string)>();
            if (find("BuildCardMemoryText") is TextBlock text)
                text.Text = removalOwed && remembered.Count == 0
                    ? L("FarmBlock_ForgetFailed", "Windows is still holding a file with your data. Try again in a moment.")
                    : remembered.Count == 0
                    ? L("card_Memory_None", "No UID saved. Next time Kaption reads it from the game screen.")
                    : string.Format(culture, L("card_Memory_Format", "Saved: {0}"),
                        string.Join(" · ", remembered.Select(r => $"{GameRegionProfile.DisplayNameOf(r.GameId)} {r.Uid}")));
            if (find("BuildCardForgetButton") is UIElement forget) forget.IsEnabled = remembered.Count > 0 || removalOwed;
        }

        private void BuildCardForget_Click(object sender, RoutedEventArgs e)
        {
            bool owed = BuildCardMemory.RemovalOwed;
            int forgotten = BuildCardMemory.ForgetAll(out bool gone);
            Logger.Log.Info($"Build card: forgot {forgotten} remembered UID(s).");
            OnPlayerChanged();
            if (IsVisible) RefreshFarmBlock(); // the Characters page shows the same UID
            if (gone && (forgotten > 0 || owed) && BuildCardMemoryText != null)
                BuildCardMemoryText.Text = L("card_Forget_Done", "Forgotten. Next time Kaption reads the UID from the game screen.");
            ShowStartBuildCardNote(null);
        }
    }
}
