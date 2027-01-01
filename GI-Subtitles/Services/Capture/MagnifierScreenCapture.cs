using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Threading;
using GI_Subtitles.Core.Monitors;
using Microsoft.Win32;

namespace GI_Subtitles.Services.Capture;

// Native faults in the scaling callback cannot be caught in managed code. Only the helper
// loads Magnification.dll. Its private, page-file backed buffer holds one rectangle.
internal sealed class MagnifierScreenCapture : IScreenCapture
{
    // A cold start of the helper on a slow PC with a game running takes seconds, and so does the first picture of a laptop
    // with two graphics cards. A later one never should.
    private const int StartMs = 10_000, ReadMs = 1_200;

    private readonly nint _panel;
    private Process _worker;
    private MemoryMappedFile _buffer;
    private MemoryMappedViewAccessor _pixels;
    private BinaryWriter _request;
    private volatile bool _sessionChanged;
    private readonly CancellationTokenSource _start;

    /// <summary>Windows was locked or the user changed. The next reader works again.</summary>
    internal bool SessionChanged => _sessionChanged;
    public bool IsAvailable => _worker != null && Failure == null;
    public string Failure { get; private set; }
    /// <summary>It gave no picture in time. Another try may.</summary>
    internal bool TooSlow { get; private set; }
    /// <summary>How long the first pictures took.</summary>
    internal long FirstPictureMs { get; private set; }
    public bool HoldsFrame => false;
    public FrameCopy TryCopyFromLastFrame(ReadOnlySpan<Rectangle> regions, Span<byte> destination) => FrameCopy.NoFrame;

    internal bool Filtered { get; set; } = true;
    internal Size ProbeSize { get; set; }

    /// <summary>Starts another process, waits for it and for its first picture of every area: never on the window's thread.
    /// A lock or <paramref name="stop"/> ends the wait.</summary>
    internal MagnifierScreenCapture(nint panel, int capacity, string executable = null, CancellationToken stop = default, params ReadOnlySpan<Rectangle> areas)
    {
        _panel = panel;
        var started = Stopwatch.StartNew(); // one deadline for the start and the first pictures
        _start = CancellationTokenSource.CreateLinkedTokenSource(stop);
        try
        {
            SystemEvents.SessionSwitch += OnSessionSwitch;
            if (panel == 0 || !Environment.Is64BitProcess) throw new InvalidOperationException("No panel or native 64-bit reader");
            string name = Guid.NewGuid().ToString("N");
            _buffer = MemoryMappedFile.CreateNew(name, capacity);
            _pixels = _buffer.CreateViewAccessor(0, capacity, MemoryMappedFileAccess.Read);
            _worker = Process.Start(new ProcessStartInfo(executable ?? Path.Combine(AppContext.BaseDirectory, "Kaption.exe"), MagnifierWorker.Argument)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            });
            _request = new BinaryWriter(_worker.StandardInput.BaseStream);
            _request.Write(name);
            Reply(StartMs, _start.Token);
            var clock = Stopwatch.StartNew();
            foreach (var area in areas)
                if (!area.IsEmpty) Ask(area, Math.Max(1, StartMs - (int)started.ElapsedMilliseconds), _start.Token);
            FirstPictureMs = clock.ElapsedMilliseconds;
        }
        catch (Exception ex)
        {
            Failure = ex.Message;
            Dispose();
        }
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        _sessionChanged = true;
        _start.Cancel();
    }

    private void Ask(Rectangle area, int timeout, CancellationToken stop = default)
    {
        _request.Write(area.X);
        _request.Write(area.Y);
        _request.Write(area.Width);
        _request.Write(area.Height);
        _request.Write(Filtered ? _panel.ToInt64() : 0L);
        Reply(timeout, stop);
    }

    private void Reply(int timeout, CancellationToken stop = default)
    {
        _request.Flush();
        string reply = _worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromMilliseconds(timeout), stop).GetAwaiter().GetResult();
        if (reply != "ok") throw new IOException(reply ?? "Magnifier helper exited");
    }

    public Bitmap CaptureRegion(int x, int y, int width, int height)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        if (CaptureRegionInto(x, y, width, height, bitmap) != null) return bitmap;
        bitmap.Dispose();
        return null;
    }

    public unsafe Bitmap CaptureRegionInto(int x, int y, int width, int height, Bitmap destination)
    {
        if (!IsAvailable) return null;
        try
        {
            if (_sessionChanged) throw new InvalidOperationException("Windows session changed");
            var area = new Rectangle(x, y, width, height);
            var screen = Screen.FromRectangle(area).Bounds;
            // Check the actual control that will read the dialogue. Take just the strip from its picture.
            if (!ProbeSize.IsEmpty)
                area = new Rectangle(Math.Min(x, screen.Right - ProbeSize.Width), Math.Min(y, screen.Bottom - ProbeSize.Height),
                    ProbeSize.Width, ProbeSize.Height);
            if (width <= 0 || height <= 0 || area.Width > screen.Width || area.Height > screen.Height
                || !screen.Contains(area) || !area.Contains(new Rectangle(x, y, width, height)) || FrameRegions.BytesFor(area) > _pixels.Capacity)
                throw new InvalidOperationException("Capture area changed or crosses displays");

            Ask(area, ReadMs);

            BitmapData bits = destination.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                byte* source = (byte*)_pixels.SafeMemoryMappedViewHandle.DangerousGetHandle() + ((y - area.Y) * area.Width + x - area.X) * 4;
                for (int row = 0; row < height; row++)
                    new ReadOnlySpan<byte>(source + row * area.Width * 4, width * 4)
                        .CopyTo(new Span<byte>((byte*)bits.Scan0 + row * bits.Stride, width * 4));
            }
            finally { destination.UnlockBits(bits); }
            return destination;
        }
        catch (Exception ex)
        {
            Failure = ex.Message;
            TooSlow = ex is TimeoutException;
            Dispose();
            return null;
        }
    }

    public void Dispose()
    {
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        if (_worker != null)
        {
            try
            {
                _worker.StandardInput.Close();
                if (!_worker.WaitForExit(150)) _worker.Kill();
            }
            catch (Exception ex) { Failure ??= ex.Message; }
            _worker.StandardOutput.Dispose();
            _worker.Dispose();
            _worker = null;
        }
        _pixels?.Dispose();
        _buffer?.Dispose();
    }
}
