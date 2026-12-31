using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace GI_Subtitles.Services.Capture;

internal sealed class MagnifierWorker(MemoryMappedViewAccessor pixels)
{
    internal const string Argument = "--read-behind-subtitles";

    private readonly Dictionary<Size, (nint Control, nint Panel)> _controls = [];
    private nint _host;
    private int _reading;
    private Size _size;
    private bool _received;
    private ScalingCallback _callback;

    internal static void Run()
    {
        SetErrorMode(0x0001 | 0x0002); // No critical-error or crash dialog over the game.
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return;
        try
        {
            using var input = new BinaryReader(Console.OpenStandardInput());
            using var buffer = MemoryMappedFile.OpenExisting(Guid.ParseExact(input.ReadString(), "N").ToString("N"));
            using var view = buffer.CreateViewAccessor();
            if (!MagInitialize()) throw new InvalidOperationException("MagInitialize refused");
            var worker = new MagnifierWorker(view);
            try { worker.Listen(input); }
            finally
            {
                if (worker._host != 0) DestroyWindow(worker._host);
                MagUninitialize();
            }
        }
        catch (Exception ex) { Console.WriteLine(ex.Message); }
    }

    private void Listen(BinaryReader input)
    {
        _host = CreateWindowExW(0x08080080, "Static", "", 0x80000000, 0, 0, 0, 0, 0, 0, 0, 0);
        if (_host == 0) throw new InvalidOperationException("No magnifier host");
        _callback = Receive;
        var dispatcher = Dispatcher.CurrentDispatcher;
        // Keep pumping window messages even while the game is in the background. EOF also closes an orphan.
        _ = Task.Run(() =>
        {
            try
            {
                Console.WriteLine("ok");
                while (true)
                {
                    var area = new Rectangle(input.ReadInt32(), input.ReadInt32(), input.ReadInt32(), input.ReadInt32());
                    nint panel = (nint)input.ReadInt64();
                    dispatcher.Invoke(() => Capture(area, panel));
                    Console.WriteLine("ok");
                }
            }
            catch (EndOfStreamException) { }
            catch (Exception ex) { Console.WriteLine(ex.Message); }
            finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Send); }
        });
        Dispatcher.Run();
    }

    private void Capture(Rectangle area, nint panel)
    {
        if (area.Width <= 0 || area.Height <= 0 || FrameRegions.BytesFor(area) > pixels.Capacity)
            throw new InvalidOperationException("Invalid magnifier rectangle");
        nint desktop = OpenInputDesktop(0, false, 1 /* DESKTOP_READOBJECTS */);
        if (desktop == 0) throw new InvalidOperationException("The desktop is unavailable");
        CloseDesktop(desktop);

        // Growing a control can crash in memcpy. Destroying and replacing one repeatedly leaks
        // native handles on Windows 10. A new layout gets a new helper and a fresh proof.
        if (!_controls.TryGetValue(area.Size, out var slot))
        {
            if (_controls.Count == 2) throw new InvalidOperationException("Capture layout changed");
            slot.Control = CreateWindowExW(0, "Magnifier", "", 0x50000000, 0, 0, area.Width, area.Height, _host, 0, 0, 0);
            if (slot.Control == 0 || !MagSetImageScalingCallback(slot.Control, _callback))
                throw new InvalidOperationException("No magnifier control or callback");
            _controls.Add(area.Size, slot);
        }
        if (slot.Panel != panel)
        {
            if (!MagSetWindowFilterList(slot.Control, 0, panel == 0 ? 0 : 1, ref panel))
                throw new InvalidOperationException("MagSetWindowFilterList refused");
            _controls[area.Size] = (slot.Control, panel);
        }

        _size = area.Size;
        _reading = Environment.CurrentManagedThreadId;
        _received = false;
        bool ok = MagSetWindowSource(slot.Control, new Rect(area.Left, area.Top, area.Right, area.Bottom));
        _reading = 0;
        if (!ok || !_received) throw new InvalidOperationException(ok ? "No complete magnifier picture" : "MagSetWindowSource refused");
    }

    private static readonly Guid Rgba = new("f5c7ad2d-6a8d-43dd-a7a8-a29935261ae9");

    private unsafe int Receive(nint window, nint source, Header image, nint destination, Header output, Rect full, Rect clipped, nint dirty)
    {
        if (_reading != Environment.CurrentManagedThreadId || source == 0 || image.Format != Rgba || image.Width != _size.Width || image.Height != _size.Height
            || image.Stride != image.Width * 4 || image.Offset != 0 || image.Bytes != image.Stride * image.Height) return 0;
        Buffer.MemoryCopy((void*)source, (void*)pixels.SafeMemoryMappedViewHandle.DangerousGetHandle(), pixels.Capacity, (long)image.Bytes);
        _received = true;
        return 1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Rect(int Left, int Top, int Right, int Bottom);

    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public uint Width, Height;
        public Guid Format;
        public uint Stride, Offset;
        public nuint Bytes;
    }

    private delegate int ScalingCallback(nint window, nint source, Header image, nint destination, Header output, Rect full, Rect clipped, nint dirty);

    [DllImport("user32.dll")] private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("kernel32.dll")] private static extern uint SetErrorMode(uint mode);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowExW(uint ex, string cls, string name, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("Magnification.dll")] private static extern bool MagInitialize();
    [DllImport("Magnification.dll")] private static extern bool MagUninitialize();
    [DllImport("Magnification.dll")] private static extern bool MagSetWindowSource(nint window, Rect area);
    [DllImport("Magnification.dll")] private static extern bool MagSetWindowFilterList(nint window, uint mode, int count, ref nint panel);
    [DllImport("Magnification.dll")] private static extern bool MagSetImageScalingCallback(nint window, ScalingCallback callback);
}
