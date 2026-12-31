using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using GI_Subtitles.Services.Capture;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test;

[TestClass]
public class MagnifierCaptureTests
{
    [TestMethod, TestCategory("Integration"), TestCategory("RequiresScreen")]
    public void FilterRevealsTheCoveredLineOnlyToTheReader()
    {
        if (!Environment.UserInteractive) Assert.Inconclusive("No interactive desktop.");
        RenderTestKit.RunSta(() =>
        {
            var text = new TextBlock { Text = "A line of text", FontSize = 14, Foreground = Brushes.White, Background = Brushes.Navy };
            var grid = new Grid { Background = Brushes.DeepPink };
            var game = TestWindow(text);
            var panel = TestWindow(grid);
            try
            {
                nint hwnd = new WindowInteropHelper(panel).EnsureHandle();
                // The test output has only the referenced assembly, not the app's self-contained runtime.
                var output = new DirectoryInfo(AppContext.BaseDirectory);
                string exe = Path.GetFullPath(Path.Combine(output.FullName, "../../../GI-Subtitles/bin", output.Name, "Kaption.exe"));
                using var reader = new MagnifierScreenCapture(hwnd, 96 * 24 * 4, exe) { ProbeSize = new(96, 24) };
                Assert.IsTrue(reader.IsAvailable, reader.Failure);
                using var copy = new GdiScreenCapture();
                game.Show();
                panel.Show();
                using var host = new OverlayReadHost(panel, grid, () => reader, hide => { reader.Filtered = hide; return true; }, null);
                host.Wait();
                var bounds = HintWindowHost.Bounds(hwnd);
                int x = bounds.Left, y = bounds.Top;
                if (copy.TryCopyFromLastFrame([new(x, y, 1, 1)], new byte[4]) != FrameCopy.Copied)
                    Assert.Inconclusive("Windows is not sharing the desktop.");
                var result = OverlayReadCheck.Run(host, new() { StepMs = 500, TotalMs = 1200 });
                Assert.AreEqual(OverlayReadState.OutOfFrame, result.State, reader.Failure ?? result.Reason);
                host.Wait(); // let the strip leave the panel before checking the cover colour
                reader.ProbeSize = default;
                using var behind = reader.CaptureRegion(x, y, 96, 24);
                using var plain = copy.CaptureRegion(x, y, 96, 24);
                Assert.IsNotNull(behind, reader.Failure);
                var pixels = from i in Enumerable.Range(2, 90) from j in Enumerable.Range(1, 22) select (i, j);
                Assert.IsTrue(pixels.Any(p => behind.GetPixel(p.i, p.j) is { R: < 30, B: > 90 }), "navy background behind the panel");
                Assert.IsTrue(pixels.Any(p => behind.GetPixel(p.i, p.j).G > 200), "white letters behind the panel");
                Assert.IsTrue(pixels.All(p => plain.GetPixel(p.i, p.j) is { R: > 220, G: < 60, B: > 100 }), "the pink panel is still recorded");
            }
            finally
            {
                panel.Close();
                game.Close();
            }
        });
    }

    [TestMethod]
    public void AReaderNobodyWaitsForGivesUpAtOnce()
    {
        // findstr waits for input and never answers, like a helper that hangs.
        string silent = Path.Combine(Environment.SystemDirectory, "findstr.exe");
        using var stop = new CancellationTokenSource(300);
        var clock = Stopwatch.StartNew();
        using var reader = new MagnifierScreenCapture(1, 4096, silent, stop.Token);
        Assert.IsFalse(reader.IsAvailable);
        Assert.IsTrue(clock.Elapsed < TimeSpan.FromSeconds(4), $"{clock.Elapsed}");
    }

    private static Window TestWindow(UIElement content)
    {
        var window = new Window
        {
            Left = 10, Top = 10, Width = 110, Height = 38, ShowActivated = false, Topmost = true,
            ShowInTaskbar = false, WindowStyle = WindowStyle.None, AllowsTransparency = true, Content = content,
        };
        HintWindowHost.ApplyStyles(new WindowInteropHelper(window).EnsureHandle(), clickThrough: true);
        return window;
    }
}
