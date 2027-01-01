using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using GI_Subtitles.Common;

namespace GI_Subtitles.Services.Capture
{
    /// <summary>
    /// A region outside this output needs GDI until the region changes.
    /// Retrying DXGI cannot fix it.
    /// </summary>
    public sealed class DxgiRegionOutsideOutputException : InvalidOperationException
    {
        public DxgiRegionOutsideOutputException(string message) : base(message) { }
    }

    /// <summary>
    /// Desktop Duplication requires Windows 8 and WDDM 1.2 or later. Another client may prevent access.
    /// A read takes about 1 ms at 2560x1440 versus 5–15 ms with GDI.
    /// </summary>
    public sealed class DxgiScreenCapture : IScreenCapture
    {
        private IntPtr _device;
        private IntPtr _context;
        private IntPtr _duplication;
        // The held frame stays on the card. Only the rectangles somebody reads cross into memory.
        private IntPtr _frameTexture;
        private IntPtr _stagingTexture;
        private Rectangle _staged; // the part of the held frame that already crossed
        private readonly int _adapterIndex;
        private readonly int _outputIndex;
        private int _outputLeft;
        private int _outputTop;
        private int _outputWidth;
        private int _outputHeight;
        private bool _initialized;
        private bool _disposed;
        private bool _hasValidFrame;

        public bool LastFrameWasNew { get; private set; }

        private static long _frameSerial;

        /// <summary>
        /// A second capture can overwrite LastFrameWasNew on the same tick.
        /// This serial survives timeouts across readers.
        /// </summary>
        public static long FrameSerial => System.Threading.Interlocked.Read(ref _frameSerial);

        /// <summary>
        /// Count redraws on the capture thread.
        /// Pointer-only frames reuse the picture and cannot prove overlay exclusion.
        /// </summary>
        public long PictureSerial { get; private set; }

        /// <summary>
        /// Recreating duplication invalidates earlier evidence about overlay visibility.
        /// </summary>
        public long Restarts { get; private set; }

        public bool IsAvailable => _initialized;

        /// <summary>The screen this reader copies, in desktop pixels.</summary>
        public Rectangle OutputBounds => new(_outputLeft, _outputTop, _outputWidth, _outputHeight);

        public bool HoldsFrame => true;

        private const int NotRotated = 1; // DXGI_MODE_ROTATION_IDENTITY; 0 is unspecified
        private static string _lastFailure;

        // A laptop can list its fast card first although the screen hangs on the other one.
        private static (int Adapter, int Output)? _screenCard;
        private static long _cardsTriedAt = long.MinValue / 2;
        private const int CardsRestMs = 600_000;

        /// <summary>The reader of the main screen, from whichever card can copy it. Not available when none can.</summary>
        public static DxgiScreenCapture ForScreen(Rectangle screen)
        {
            if (_screenCard is { } card)
            {
                var known = new DxgiScreenCapture(card.Adapter, card.Output, screen);
                if (known.IsAvailable) return known;
                known.Dispose(); // a lock passes, so the card is asked again next time; after docking the search finds another
            }
            var usual = new DxgiScreenCapture();
            if (usual.IsAvailable || Environment.TickCount64 - _cardsTriedAt < CardsRestMs) return usual;
            _cardsTriedAt = Environment.TickCount64;
            var tried = new List<string>();
            foreach (var gpu in EnumerateAdapters())
            {
                for (int output = 0; output < 4 && !gpu.IsSoftware; output++)
                {
                    if (gpu.Index == 0 && output == 0) continue;
                    var other = new DxgiScreenCapture(gpu.Index, output, screen);
                    if (other.IsAvailable)
                    {
                        usual.Dispose();
                        _screenCard = (gpu.Index, output);
                        Logger.Log.Info($"The screen is copied by its own card: {gpu.Description}.");
                        return other;
                    }
                    tried.Add($"{gpu.Index}/{output} {other._failure}");
                    other.Dispose();
                }
            }
            Logger.Log.Info($"No other card can copy the screen: {string.Join(", ", tried)}.");
            return usual;
        }

        private readonly string _failure;

        /// <param name="only">Not available unless the output shows exactly this part of the desktop. Such a try is not logged.</param>
        public DxgiScreenCapture(int adapterIndex = 0, int outputIndex = 0, Rectangle only = default)
        {
            _adapterIndex = adapterIndex;
            _outputIndex = outputIndex;
            try
            {
                Initialize(adapterIndex, outputIndex, only);
                _initialized = true;
                _lastFailure = null;
                Logger.Log.Info(
                    $"DXGI Desktop Duplication initialized (adapter={adapterIndex}, output={outputIndex}, " +
                    $"bounds={_outputLeft},{_outputTop} {_outputWidth}x{_outputHeight})");
            }
            catch (Exception ex)
            {
                _initialized = false;
                _failure = ex.Message;
                // Tried again every 30 s for as long as the cause lasts: one line per cause is enough.
                if (only.IsEmpty && System.Threading.Interlocked.Exchange(ref _lastFailure, ex.Message) != ex.Message)
                    Logger.Log.Warn($"DXGI init failed (will use GDI fallback): {ex.Message}");
                Cleanup();
            }
        }

        public Bitmap CaptureRegion(int x, int y, int width, int height)
        {
            if (!_initialized)
                throw new InvalidOperationException("DXGI not initialized");
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));

            EnsureRegionBelongsToOutput(x, y, width, height);

            if (!AcquireFrameIntoStaging()) return null;

            Bitmap bitmap = null;
            try
            {
                bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                var result = CopyStagingIntoBitmap(x, y, width, height, bitmap);
                if (result == null)
                {
                    bitmap.Dispose();
                    return null;
                }
                return result;
            }
            catch
            {
                bitmap?.Dispose();
                throw;
            }
        }

        public Bitmap CaptureRegionInto(int x, int y, int width, int height, Bitmap destination)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            if (!_initialized)
                throw new InvalidOperationException("DXGI not initialized");
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));

            if (destination.Width < width || destination.Height < height)
                throw new ArgumentException(
                    $"Destination Bitmap too small: got {destination.Width}x{destination.Height}, need >= {width}x{height}",
                    nameof(destination));

            // DXGI BGRA8 matches Format32bppArgb on little-endian Windows without a byte swap.
            if (destination.PixelFormat != PixelFormat.Format32bppArgb)
            {
                throw new ArgumentException(
                    $"Destination Bitmap pixel format {destination.PixelFormat} is not supported by DXGI capture; use Format32bppArgb.",
                    nameof(destination));
            }

            EnsureRegionBelongsToOutput(x, y, width, height);

            if (!AcquireFrameIntoStaging()) return null;

            return CopyStagingIntoBitmap(x, y, width, height, destination);
        }

        private bool AcquireFrameIntoStaging()
        {
            IntPtr desktopResource = IntPtr.Zero;
            DXGI_OUTDUPL_FRAME_INFO frameInfo;

            try
            {
                int hr = IDXGIOutputDuplication_AcquireNextFrame(
                    _duplication, 16, out frameInfo, out desktopResource);

                if (hr == DXGI_ERROR_WAIT_TIMEOUT)
                {
                    // A timeout can reuse a previous frame, but staging contains
                    // uninitialized pixels until the first copy.
                    LastFrameWasNew = false;
                    return _hasValidFrame;
                }

                if (hr < 0)
                {
                    if (hr == DXGI_ERROR_ACCESS_LOST)
                    {
                        Logger.Log.Warn("DXGI access lost — reinitializing");
                        Cleanup();
                        try { Initialize(_adapterIndex, _outputIndex, default); _initialized = true; }
                        catch (Exception ex)
                        {
                            _initialized = false;
                            Logger.Log.Warn($"DXGI reinitialization failed: {ex.Message}");
                        }
                        Restarts++;
                    }
                    else
                    {
                        Logger.Log.Warn($"DXGI AcquireNextFrame failed: 0x{hr:X8}");
                    }
                    return false;
                }

                LastFrameWasNew = true;
                System.Threading.Interlocked.Increment(ref _frameSerial);

                IntPtr desktopTexture = IntPtr.Zero;
                hr = IUnknown_QueryInterface(desktopResource, ref IID_ID3D11Texture2D, out desktopTexture);
                bool copied = false;
                if (hr >= 0 && desktopTexture != IntPtr.Zero)
                {
                    ID3D11DeviceContext_CopyResource(_context, _frameTexture, desktopTexture);
                    _staged = Rectangle.Empty;
                    copied = true;
                    _hasValidFrame = true;
                    if (frameInfo.LastPresentTime != 0) PictureSerial++;
                    Marshal.Release(desktopTexture);
                }
                else
                {
                    Logger.Log.Warn($"DXGI frame texture query failed: 0x{hr:X8}");
                }

                IDXGIOutputDuplication_ReleaseFrame(_duplication);
                Marshal.Release(desktopResource);
                desktopResource = IntPtr.Zero;
                return copied;
            }
            catch (Exception ex)
            {
                if (desktopResource != IntPtr.Zero)
                {
                    try { IDXGIOutputDuplication_ReleaseFrame(_duplication); } catch { }
                    Marshal.Release(desktopResource);
                }
                Logger.Log.Error($"DXGI capture error: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// A second AcquireNextFrame could block the UI for another 16 ms.
        /// Reuse the held frame for all rectangles.
        /// </summary>
        public FrameCopy TryCopyFromLastFrame(ReadOnlySpan<Rectangle> regions, Span<byte> destination)
        {
            int need = FrameRegions.BytesFor(regions);
            if (destination.Length < need) throw new ArgumentException("The destination is smaller than the rectangles.", nameof(destination));
            if (!_initialized || !_hasValidFrame || _stagingTexture == IntPtr.Zero) return FrameCopy.NoFrame;
            foreach (Rectangle r in regions)
            {
                if (!TryTranslateRegionToOutput(r.X, r.Y, r.Width, r.Height, _outputLeft, _outputTop, _outputWidth, _outputHeight, out _, out _))
                    return FrameCopy.OutsideOutput;
            }
            if (regions.Length == 0) return FrameCopy.Copied;

            foreach (Rectangle r in regions)
            {
                var area = new Rectangle(r.X - _outputLeft, r.Y - _outputTop, r.Width, r.Height);
                if (!_staged.Contains(area)) CopyToStaging(area);
            }

            int hr = ID3D11DeviceContext_Map(_context, _stagingTexture, 0, D3D11_MAP_READ, 0, out D3D11_MAPPED_SUBRESOURCE mapped);
            if (hr < 0) return FrameCopy.NoFrame;
            try
            {
                unsafe
                {
                    fixed (byte* dst = destination)
                    {
                        byte* to = dst;
                        foreach (Rectangle r in regions)
                        {
                            int rowBytes = r.Width * FrameRegions.BytesPerPixel;
                            byte* from = (byte*)mapped.pData + (long)(r.Y - _outputTop) * mapped.RowPitch
                                         + (long)(r.X - _outputLeft) * FrameRegions.BytesPerPixel;
                            for (int row = 0; row < r.Height; row++)
                            {
                                Buffer.MemoryCopy(from, to, rowBytes, rowBytes);
                                from += mapped.RowPitch;
                                to += rowBytes;
                            }
                        }
                    }
                }
            }
            finally
            {
                ID3D11DeviceContext_Unmap(_context, _stagingTexture, 0);
            }
            return FrameCopy.Copied;
        }

        private void CopyToStaging(Rectangle area)
        {
            var box = new D3D11_BOX { Left = (uint)area.Left, Top = (uint)area.Top, Right = (uint)area.Right, Bottom = (uint)area.Bottom, Back = 1 };
            ID3D11DeviceContext_CopySubresourceRegion(_context, _stagingTexture, (uint)area.Left, (uint)area.Top, _frameTexture, ref box);
        }

        private Bitmap CopyStagingIntoBitmap(int x, int y, int width, int height, Bitmap destination)
        {
            if (_stagingTexture == IntPtr.Zero) return null;

            // The picker uses virtual desktop pixels and DXGI uses output-local pixels.
            // Clamping a region from another monitor would leave stale pixels in the OCR input.
            if (!TryTranslateRegionToOutput(
                x, y, width, height,
                _outputLeft, _outputTop, _outputWidth, _outputHeight,
                out int sx, out int sy))
            {
                throw new DxgiRegionOutsideOutputException(
                    $"Capture region {x},{y} {width}x{height} is outside DXGI output " +
                    $"{_outputLeft},{_outputTop} {_outputWidth}x{_outputHeight}.");
            }
            var area = new Rectangle(sx, sy, width, height);
            if (!_staged.Contains(area))
            {
                CopyToStaging(area);
                _staged = area;
            }

            D3D11_MAPPED_SUBRESOURCE mapped;
            int hr = ID3D11DeviceContext_Map(_context, _stagingTexture, 0,
                D3D11_MAP_READ, 0, out mapped);
            if (hr < 0) return null;

            try
            {
                int sw = width;
                int sh = height;

                // Pooled bitmaps can be larger than the region.
                var bmpData = destination.LockBits(
                    new Rectangle(0, 0, sw, sh),
                    ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);

                try
                {
                    unsafe
                    {
                        byte* srcBase = (byte*)mapped.pData + sy * mapped.RowPitch + sx * 4;
                        byte* dstBase = (byte*)bmpData.Scan0;
                        int copyBytes = sw * 4;

                        for (int row = 0; row < sh; row++)
                        {
                            Buffer.MemoryCopy(
                                srcBase + row * mapped.RowPitch,
                                dstBase + row * bmpData.Stride,
                                copyBytes, copyBytes);
                        }
                    }
                }
                finally
                {
                    destination.UnlockBits(bmpData);
                }

                return destination;
            }
            finally
            {
                ID3D11DeviceContext_Unmap(_context, _stagingTexture, 0);
            }
        }

        private static void Check(int hr, string call)
        {
            if (hr < 0) throw new InvalidOperationException($"{call} failed: 0x{hr:X8}", Marshal.GetExceptionForHR(hr));
        }

        private void Initialize(int adapterIndex, int outputIndex, Rectangle only)
        {
            IntPtr factory;
            int hr = CreateDXGIFactory1(ref IID_IDXGIFactory1, out factory);
            Check(hr, "CreateDXGIFactory1");

            try
            {
                IntPtr adapter;
                hr = IDXGIFactory1_EnumAdapters1(factory, adapterIndex, out adapter);
                Check(hr, "EnumAdapters1");

                try
                {
                    IntPtr output;
                    hr = IDXGIAdapter1_EnumOutputs(adapter, outputIndex, out output);
                    Check(hr, "EnumOutputs");

                    try
                    {
                        int descSize = Marshal.SizeOf(typeof(DXGI_OUTPUT_DESC));
                        IntPtr descPtr = Marshal.AllocHGlobal(descSize);
                        try
                        {
                            IDXGIOutput_GetDesc(output, descPtr);
                            var outputDesc = (DXGI_OUTPUT_DESC)Marshal.PtrToStructure(descPtr, typeof(DXGI_OUTPUT_DESC));
                            _outputLeft = outputDesc.DesktopCoordinates.Left;
                            _outputTop = outputDesc.DesktopCoordinates.Top;
                            _outputWidth = outputDesc.DesktopCoordinates.Right - outputDesc.DesktopCoordinates.Left;
                            _outputHeight = outputDesc.DesktopCoordinates.Bottom - outputDesc.DesktopCoordinates.Top;
                            Logger.Log.Debug(
                                $"DXGI output: origin={_outputLeft},{_outputTop}, size={_outputWidth}x{_outputHeight}, " +
                                $"rotation={outputDesc.Rotation}");
                            // Windows hands over the picture as the panel is built, not as it is turned: the text would come
                            // from another part of the screen, upside down or on its side.
                            if (outputDesc.Rotation > NotRotated) throw new NotSupportedException("the display is rotated");
                        }
                        finally { Marshal.FreeHGlobal(descPtr); }
                        if (!only.IsEmpty && OutputBounds != only) throw new NotSupportedException("another screen");

                        // Last, because a device takes time and a card without this screen needs none.
                        int[] featureLevels = { 0xb000 }; // D3D_FEATURE_LEVEL_11_0
                        hr = D3D11CreateDevice(adapter, 0, IntPtr.Zero,
                            0, featureLevels, featureLevels.Length, 7, out _device, out _, out _context);
                        Check(hr, "D3D11CreateDevice");

                        IntPtr output1;
                        hr = IUnknown_QueryInterface(output, ref IID_IDXGIOutput1, out output1);
                        Check(hr, "QI IDXGIOutput1");

                        try
                        {
                            hr = IDXGIOutput1_DuplicateOutput(output1, _device, out _duplication);
                            Check(hr, "DuplicateOutput");
                        }
                        finally { Marshal.Release(output1); }
                    }
                    finally { Marshal.Release(output); }

                    CreateTextures();
                }
                finally { Marshal.Release(adapter); }
            }
            finally { Marshal.Release(factory); }
        }

        private void CreateTextures()
        {
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)_outputWidth,
                Height = (uint)_outputHeight,
                MipLevels = 1,
                ArraySize = 1,
                Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleCount = 1,
                SampleQuality = 0,
                Usage = D3D11_USAGE_STAGING,
                BindFlags = 0,
                CPUAccessFlags = D3D11_CPU_ACCESS_READ,
                MiscFlags = 0
            };

            int hr = ID3D11Device_CreateTexture2D(_device, ref desc, IntPtr.Zero, out _stagingTexture);
            Check(hr, "CreateTexture2D");

            desc.Usage = D3D11_USAGE_DEFAULT;
            desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
            desc.CPUAccessFlags = 0;
            hr = ID3D11Device_CreateTexture2D(_device, ref desc, IntPtr.Zero, out _frameTexture);
            Check(hr, "CreateTexture2D");
        }

        private void Cleanup()
        {
            _hasValidFrame = false;
            _initialized = false;
            if (_duplication != IntPtr.Zero) { Marshal.Release(_duplication); _duplication = IntPtr.Zero; }
            _staged = Rectangle.Empty;
            if (_frameTexture != IntPtr.Zero) { Marshal.Release(_frameTexture); _frameTexture = IntPtr.Zero; }
            if (_stagingTexture != IntPtr.Zero) { Marshal.Release(_stagingTexture); _stagingTexture = IntPtr.Zero; }
            if (_context != IntPtr.Zero) { Marshal.Release(_context); _context = IntPtr.Zero; }
            if (_device != IntPtr.Zero) { Marshal.Release(_device); _device = IntPtr.Zero; }
        }

        /// <summary>
        /// Failure to identify the GPU for diagnostics must never block engine startup.
        /// </summary>
        public static bool TryGetAdapterName(int adapterIndex, out string name)
        {
            name = null;
            IntPtr factory = IntPtr.Zero;
            IntPtr adapter = IntPtr.Zero;
            try
            {
                int hr = CreateDXGIFactory1(ref IID_IDXGIFactory1, out factory);
                if (hr < 0 || factory == IntPtr.Zero) return false;

                hr = IDXGIFactory1_EnumAdapters1(factory, Math.Max(0, adapterIndex), out adapter);
                if (hr < 0 || adapter == IntPtr.Zero) return false;

                int descSize = Marshal.SizeOf(typeof(DXGI_ADAPTER_DESC1));
                IntPtr descPtr = Marshal.AllocHGlobal(descSize);
                try
                {
                    hr = IDXGIAdapter1_GetDesc1(adapter, descPtr);
                    if (hr < 0) return false;

                    var desc = (DXGI_ADAPTER_DESC1)Marshal.PtrToStructure(descPtr, typeof(DXGI_ADAPTER_DESC1));
                    if (string.IsNullOrWhiteSpace(desc.Description)) return false;

                    // DedicatedVideoMemory is a SIZE_T in bytes.
                    // Report MB to help spot integrated GPUs.
                    ulong dedicatedMb = (ulong)desc.DedicatedVideoMemory / (1024UL * 1024UL);
                    name = $"{desc.Description.Trim()} (vendor 0x{desc.VendorId:X4}, " +
                           $"device 0x{desc.DeviceId:X4}, {dedicatedMb} MB dedicated)";
                    return true;
                }
                finally { Marshal.FreeHGlobal(descPtr); }
            }
            catch (Exception ex)
            {
                if (Logger.IsDebugEnabled)
                {
                    Logger.Log.Debug($"DXGI adapter description unavailable: {ex.Message}");
                }
                return false;
            }
            finally
            {
                if (adapter != IntPtr.Zero) Marshal.Release(adapter);
                if (factory != IntPtr.Zero) Marshal.Release(factory);
            }
        }

        // DirectML device IDs follow EnumAdapters1 order.
        internal static IReadOnlyList<GpuAdapterInfo> EnumerateAdapters()
        {
            var adapters = new List<GpuAdapterInfo>();
            IntPtr factory = IntPtr.Zero;
            try
            {
                if (CreateDXGIFactory1(ref IID_IDXGIFactory1, out factory) < 0 || factory == IntPtr.Zero) return adapters;
                for (int index = 0; index < MaxEnumeratedAdapters; index++)
                {
                    // DXGI_ERROR_NOT_FOUND ends the list.
                    if (IDXGIFactory1_EnumAdapters1(factory, index, out IntPtr adapter) < 0 || adapter == IntPtr.Zero) break;
                    try
                    {
                        if (TryDescribeAdapter(adapter, index, out GpuAdapterInfo info)) adapters.Add(info);
                    }
                    finally { Marshal.Release(adapter); }
                }
            }
            catch (Exception ex)
            {
                if (Logger.IsDebugEnabled) Logger.Log.Debug($"DXGI adapter enumeration failed: {ex.Message}");
            }
            finally
            {
                if (factory != IntPtr.Zero) Marshal.Release(factory);
            }
            return adapters;
        }

        // GPU preference ranking requires IDXGIFactory6 (Windows 10 1803 or later).
        internal static IReadOnlyList<long> EnumerateAdapterLuidsByPreference(DxgiGpuPreference preference)
        {
            IntPtr factory = IntPtr.Zero;
            IntPtr factory6 = IntPtr.Zero;
            try
            {
                if (CreateDXGIFactory1(ref IID_IDXGIFactory1, out factory) < 0 || factory == IntPtr.Zero) return null;
                if (IUnknown_QueryInterface(factory, ref IID_IDXGIFactory6, out factory6) < 0 || factory6 == IntPtr.Zero)
                    return null;

                var luids = new List<long>();
                for (int index = 0; index < MaxEnumeratedAdapters; index++)
                {
                    if (IDXGIFactory6_EnumAdapterByGpuPreference(
                            factory6, index, (int)preference, ref IID_IDXGIAdapter1, out IntPtr adapter) < 0
                        || adapter == IntPtr.Zero) break;
                    try
                    {
                        // Here index is the ranking position, not a device id; only the LUID is used.
                        if (TryDescribeAdapter(adapter, index, out GpuAdapterInfo info)) luids.Add(info.Luid);
                    }
                    finally { Marshal.Release(adapter); }
                }
                return luids;
            }
            catch (Exception ex)
            {
                if (Logger.IsDebugEnabled) Logger.Log.Debug($"DXGI adapter ranking failed: {ex.Message}");
                return null;
            }
            finally
            {
                if (factory6 != IntPtr.Zero) Marshal.Release(factory6);
                if (factory != IntPtr.Zero) Marshal.Release(factory);
            }
        }

        private const int MaxEnumeratedAdapters = 16;

        private static bool TryDescribeAdapter(IntPtr adapter, int index, out GpuAdapterInfo info)
        {
            info = null;
            IntPtr descPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(DXGI_ADAPTER_DESC1)));
            try
            {
                if (IDXGIAdapter1_GetDesc1(adapter, descPtr) < 0) return false;
                var desc = (DXGI_ADAPTER_DESC1)Marshal.PtrToStructure(descPtr, typeof(DXGI_ADAPTER_DESC1));
                long luid = ((long)desc.AdapterLuid.HighPart << 32) | desc.AdapterLuid.LowPart;
                info = new GpuAdapterInfo(
                    index,
                    (desc.Description ?? "").Trim(),
                    desc.VendorId,
                    desc.DeviceId,
                    (ulong)desc.DedicatedVideoMemory / (1024UL * 1024UL),
                    luid,
                    GpuAdapterInfo.LooksSoftware(desc.Flags, desc.VendorId, desc.DeviceId));
                return true;
            }
            finally { Marshal.FreeHGlobal(descPtr); }
        }

        // One duplication surface cannot span monitors.
        internal static bool TryTranslateRegionToOutput(
            int x, int y, int width, int height,
            int outputLeft, int outputTop, int outputWidth, int outputHeight,
            out int localX, out int localY)
        {
            localX = 0;
            localY = 0;
            if (width <= 0 || height <= 0 || outputWidth <= 0 || outputHeight <= 0)
                return false;

            long right = (long)x + width;
            long bottom = (long)y + height;
            long outputRight = (long)outputLeft + outputWidth;
            long outputBottom = (long)outputTop + outputHeight;

            if (x < outputLeft || y < outputTop || right > outputRight || bottom > outputBottom)
                return false;

            localX = x - outputLeft;
            localY = y - outputTop;
            return true;
        }

        private void EnsureRegionBelongsToOutput(int x, int y, int width, int height)
        {
            if (TryTranslateRegionToOutput(
                x, y, width, height,
                _outputLeft, _outputTop, _outputWidth, _outputHeight,
                out _, out _))
            {
                return;
            }

            throw new DxgiRegionOutsideOutputException(
                $"Capture region {x},{y} {width}x{height} is outside DXGI output " +
                $"{_outputLeft},{_outputTop} {_outputWidth}x{_outputHeight}; use GDI fallback.");
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                Cleanup();
                _disposed = true;
            }
        }

        private const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
        private const int DXGI_ERROR_ACCESS_LOST = unchecked((int)0x887A0026);
        private const int DXGI_FORMAT_B8G8R8A8_UNORM = 87;
        private const int D3D11_USAGE_DEFAULT = 0;
        private const int D3D11_USAGE_STAGING = 3;
        private const int D3D11_BIND_SHADER_RESOURCE = 8;
        private const int D3D11_CPU_ACCESS_READ = 0x20000;
        private const int D3D11_MAP_READ = 1;

        private static Guid IID_IDXGIFactory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        private static Guid IID_IDXGIFactory6 = new Guid("c1b6694f-ff09-44a9-b03c-77900a0a1d17");
        private static Guid IID_IDXGIAdapter1 = new Guid("29038f61-3839-4626-91fd-086879011a05");
        private static Guid IID_IDXGIOutput1 = new Guid("00cddea8-939b-4b83-a340-a685226666cc");
        private static Guid IID_ID3D11Texture2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

        [DllImport("dxgi.dll")]
        private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

        [DllImport("d3d11.dll")]
        private static extern int D3D11CreateDevice(IntPtr pAdapter, int DriverType,
            IntPtr Software, uint Flags, int[] pFeatureLevels, int FeatureLevels,
            int SDKVersion, out IntPtr ppDevice, out int pFeatureLevel, out IntPtr ppImmediateContext);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int QueryInterfaceDelegate(IntPtr self, ref Guid riid, out IntPtr ppvObject);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int EnumAdapters1Delegate(IntPtr self, int index, out IntPtr ppAdapter);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int EnumAdapterByGpuPreferenceDelegate(
            IntPtr self, int index, int gpuPreference, ref Guid riid, out IntPtr ppvAdapter);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int EnumOutputsDelegate(IntPtr self, int index, out IntPtr ppOutput);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetDesc1Delegate(IntPtr self, IntPtr pDesc);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetDescDelegate(IntPtr self, IntPtr pDesc);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DuplicateOutputDelegate(IntPtr self, IntPtr pDevice, out IntPtr ppOutputDuplication);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int AcquireNextFrameDelegate(IntPtr self, int timeoutMs,
            out DXGI_OUTDUPL_FRAME_INFO pFrameInfo, out IntPtr ppDesktopResource);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ReleaseFrameDelegate(IntPtr self);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void CopyResourceDelegate(IntPtr self, IntPtr pDstResource, IntPtr pSrcResource);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void CopySubresourceRegionDelegate(IntPtr self, IntPtr dst, uint dstSubresource, uint x, uint y, uint z, IntPtr src, uint srcSubresource, ref D3D11_BOX box);

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_BOX { public uint Left, Top, Front, Right, Bottom, Back; }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int MapDelegate(IntPtr self, IntPtr pResource, int subresource,
            int mapType, int mapFlags, out D3D11_MAPPED_SUBRESOURCE pMappedResource);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void UnmapDelegate(IntPtr self, IntPtr pResource, int subresource);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateTexture2DDelegate(IntPtr self, ref D3D11_TEXTURE2D_DESC pDesc,
            IntPtr pInitialData, out IntPtr ppTexture2D);

        // COM slots include inherited methods.
        // IDXGIFactory2 through 5 occupy slots 14–28 before GPU preference.

        private static T GetVtblDelegate<T>(IntPtr obj, int slot) where T : Delegate
        {
            IntPtr vtbl = Marshal.ReadIntPtr(obj);
            IntPtr fn = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
            return (T)Marshal.GetDelegateForFunctionPointer(fn, typeof(T));
        }

        private static int IUnknown_QueryInterface(IntPtr obj, ref Guid riid, out IntPtr ppv)
            => GetVtblDelegate<QueryInterfaceDelegate>(obj, 0)(obj, ref riid, out ppv);

        private static int IDXGIFactory1_EnumAdapters1(IntPtr factory, int index, out IntPtr ppAdapter)
            => GetVtblDelegate<EnumAdapters1Delegate>(factory, 12)(factory, index, out ppAdapter);

        private static int IDXGIFactory6_EnumAdapterByGpuPreference(
            IntPtr factory6, int index, int gpuPreference, ref Guid riid, out IntPtr ppAdapter)
            => GetVtblDelegate<EnumAdapterByGpuPreferenceDelegate>(factory6, 29)(
                factory6, index, gpuPreference, ref riid, out ppAdapter);

        private static int IDXGIAdapter1_EnumOutputs(IntPtr adapter, int index, out IntPtr ppOutput)
            => GetVtblDelegate<EnumOutputsDelegate>(adapter, 7)(adapter, index, out ppOutput);

        private static int IDXGIAdapter1_GetDesc1(IntPtr adapter, IntPtr descPtr)
            => GetVtblDelegate<GetDesc1Delegate>(adapter, 10)(adapter, descPtr);

        private static void IDXGIOutput_GetDesc(IntPtr output, IntPtr descPtr)
            => GetVtblDelegate<GetDescDelegate>(output, 7)(output, descPtr);

        private static int IDXGIOutput1_DuplicateOutput(IntPtr output1, IntPtr device, out IntPtr ppDuplication)
            => GetVtblDelegate<DuplicateOutputDelegate>(output1, 22)(output1, device, out ppDuplication);

        private static int IDXGIOutputDuplication_AcquireNextFrame(IntPtr dup, int timeoutMs,
            out DXGI_OUTDUPL_FRAME_INFO info, out IntPtr resource)
            => GetVtblDelegate<AcquireNextFrameDelegate>(dup, 8)(dup, timeoutMs, out info, out resource);

        private static int IDXGIOutputDuplication_ReleaseFrame(IntPtr dup)
            => GetVtblDelegate<ReleaseFrameDelegate>(dup, 14)(dup);

        private static void ID3D11DeviceContext_CopyResource(IntPtr ctx, IntPtr dst, IntPtr src)
            => GetVtblDelegate<CopyResourceDelegate>(ctx, 47)(ctx, dst, src);

        private static void ID3D11DeviceContext_CopySubresourceRegion(IntPtr ctx, IntPtr dst, uint x, uint y, IntPtr src, ref D3D11_BOX box)
            => GetVtblDelegate<CopySubresourceRegionDelegate>(ctx, 46)(ctx, dst, 0, x, y, 0, src, 0, ref box);

        private static int ID3D11DeviceContext_Map(IntPtr ctx, IntPtr resource, int sub,
            int mapType, int flags, out D3D11_MAPPED_SUBRESOURCE mapped)
            => GetVtblDelegate<MapDelegate>(ctx, 14)(ctx, resource, sub, mapType, flags, out mapped);

        private static void ID3D11DeviceContext_Unmap(IntPtr ctx, IntPtr resource, int sub)
            => GetVtblDelegate<UnmapDelegate>(ctx, 15)(ctx, resource, sub);

        private static int ID3D11Device_CreateTexture2D(IntPtr device, ref D3D11_TEXTURE2D_DESC desc,
            IntPtr init, out IntPtr ppTexture)
            => GetVtblDelegate<CreateTexture2DDelegate>(device, 5)(device, ref desc, init, out ppTexture);

        [StructLayout(LayoutKind.Sequential)]
        private struct DXGI_OUTDUPL_FRAME_INFO
        {
            public long LastPresentTime;
            public long LastMouseUpdateTime;
            public int AccumulatedFrames;
            public int RectsCoalesced;
            public int ProtectedContentMaskedOut;
            public DXGI_OUTDUPL_POINTER_SHAPE_INFO PointerShapeInfo;
            public int TotalMetadataBufferSize;
            public int PointerShapeBufferSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DXGI_OUTDUPL_POINTER_SHAPE_INFO
        {
            public int Type;
            public int Width;
            public int Height;
            public int Pitch;
            public POINT HotSpot;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DXGI_ADAPTER_DESC1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string Description;
            public uint VendorId;
            public uint DeviceId;
            public uint SubSysId;
            public uint Revision;
            // SIZE_T — must be pointer-sized or the struct layout shifts on x64.
            public UIntPtr DedicatedVideoMemory;
            public UIntPtr DedicatedSystemMemory;
            public UIntPtr SharedSystemMemory;
            public LUID AdapterLuid;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DXGI_OUTPUT_DESC
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string DeviceName;
            public RECT DesktopCoordinates;
            public int AttachedToDesktop;
            public int Rotation;
            public IntPtr Monitor;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_MAPPED_SUBRESOURCE
        {
            public IntPtr pData;
            public int RowPitch;
            public int DepthPitch;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_TEXTURE2D_DESC
        {
            public uint Width;
            public uint Height;
            public uint MipLevels;
            public uint ArraySize;
            public int Format;
            public uint SampleCount;
            public uint SampleQuality;
            public int Usage;
            public uint BindFlags;
            public uint CPUAccessFlags;
            public uint MiscFlags;
        }
    }
}
