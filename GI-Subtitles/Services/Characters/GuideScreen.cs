using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using GI_Subtitles.Services.Capture;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Experiments;
using OpenCvSharp.Extensions;
using PaddleOCRSharp;

namespace GI_Subtitles.Services.Characters
{
    internal sealed record GuideMatches(List<CharacterRecord> Characters, List<QuestGuide> Quests);

    internal static class GuideScreen
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        internal static bool IsForeground(IntPtr window) => window != IntPtr.Zero && window == GetForegroundWindow();

        internal static bool OnOneMonitor(Rectangle client) =>
            DialogueAreaPlacement.MonitorBounds().Any(m => m.Contains(client));

        /// <summary>The game's window by its process; the tests count the calls through it.</summary>
        internal static Func<GameRegionProfile, (GameWindowState State, GameWindowDetector.WindowInfo? Window)> FindClient { get; set; } =
            GameWindowDetector.FindGameClient;

        // Never accept the title fallback. FindGameClient verifies the process, and for shared launchers the title too.
        // The scan is an experiment: while its switch is off no game is looked for, whoever asks.
        internal static (GameWindowState State, IntPtr Handle) FindGame(string game)
        {
            if (!ExperimentSwitches.ScreenScanOn) return (GameWindowState.NotFound, IntPtr.Zero);
            var profile = GameRegionProfile.Get(game);
            if (profile.ProcessNames is not { Length: > 0 }) return (GameWindowState.NotFound, IntPtr.Zero);
            var (state, window) = FindClient(profile);
            return (state, window?.Handle ?? IntPtr.Zero);
        }

        internal static Rectangle Area(Rectangle client)
        {
            if (!DialogueAreaPlacement.IsUsable(client) || (long)client.Width * client.Height > 9_000_000)
                return Rectangle.Empty;
            // Keep the bottom strip containing the player ID out of the scan.
            return new Rectangle(client.X, client.Y, client.Width, (int)(client.Height * .92));
        }

        internal static GuideMatches Read(IntPtr initial, string game, PaddleOCREngine engine,
            IReadOnlyList<Rectangle> masks, CharacterCatalog catalog, QuestGuide[] quests, CancellationToken token,
            Rectangle? watchedClient = null, QuestWatch watch = null, Func<bool> canStop = null)
        {
            if (!ExperimentSwitches.ScreenScanOn) return null; // off: no capture, whoever calls
            token.ThrowIfCancellationRequested();
            var expected = FindGame(game).Handle;
            if (expected == IntPtr.Zero || (initial != IntPtr.Zero && initial != expected) || GetForegroundWindow() != expected ||
                !GameWindowDetector.TryGetClientArea(expected, out var client)) return null;
            var area = Area(client);
            if (area.IsEmpty || (watchedClient.HasValue && client != watchedClient.Value) ||
                !OnOneMonitor(client)) return null;
            using var capture = new GdiScreenCapture();
            if (watch != null && canStop?.Invoke() != true) return null;
            token.ThrowIfCancellationRequested();
            if (GetForegroundWindow() != expected || watch?.CanCapture(Environment.TickCount64) == false) return null;
            using var shot = capture.CaptureRegion(area.X, area.Y, area.Width, area.Height);
            if (shot == null || GetForegroundWindow() != expected ||
                !GameWindowDetector.TryGetClientArea(expected, out var after) || client != after) return null;
            OverlayMask.Apply(shot, area, masks);
            token.ThrowIfCancellationRequested();
            using var frame = shot.ToMat();
            var result = engine.DetectTextFromMat(frame, token);
            token.ThrowIfCancellationRequested();
            var lines = result?.TextBlocks?.Where(b => b.Score >= .65f).Select(b => b.Text).ToArray() ?? [];
            return quests == null
                ? new GuideMatches(GuideScan.Characters(catalog.Characters, lines), [])
                : new GuideMatches([], GuideScan.Quests(quests, lines));
        }
    }
}
