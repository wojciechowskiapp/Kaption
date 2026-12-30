using System;
using System.Text.RegularExpressions;

namespace GI_Subtitles.Services.OCR
{
    // Driver resets, sleep or GPU switches can invalidate DirectML
    // sessions permanently (KAPTION-DESKTOP-1).
    internal static class OcrDeviceLoss
    {
        // ONNX Runtime embeds bare DXGI hex codes in localized Windows messages.
        private static readonly int[] DeviceGoneResults =
        {
            unchecked((int)0x887A0005), unchecked((int)0x887A0006), unchecked((int)0x887A0007), unchecked((int)0x887A0020),
        };

        private static readonly Regex DeviceGoneCode = new(
            @"(?<![0-9A-Fa-f])(?:0x)?887A00(?:05|06|07|20)(?![0-9A-Fa-f])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        public static bool IsDeviceLost(Exception error)
        {
            if (error == null) return false;
            if (Array.IndexOf(DeviceGoneResults, error.HResult) >= 0) return true;
            if (!string.IsNullOrEmpty(error.Message) && DeviceGoneCode.IsMatch(error.Message)) return true;
            if (error is AggregateException aggregate)
            {
                foreach (Exception inner in aggregate.InnerExceptions)
                    if (IsDeviceLost(inner)) return true;
                return false;
            }
            return IsDeviceLost(error.InnerException);
        }
    }

    internal enum OcrDeviceLossAction
    {
        RebuildOnGpu,
        RebuildOnProcessor,
    }

    // A second loss during cooldown suggests an unstable driver.
    // Stay on CPU for the session to avoid a rebuild loop.
    internal sealed class OcrDeviceLossPolicy
    {
        public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(10);

        private readonly object _gate = new();
        private DateTime? _lastGpuRebuildUtc;

        public OcrDeviceLossAction Decide(DateTime utcNow)
        {
            lock (_gate)
            {
                // Treat backward clock changes conservatively as inside the cooldown.
                if (_lastGpuRebuildUtc is DateTime last && (utcNow < last || utcNow - last < Cooldown))
                    return OcrDeviceLossAction.RebuildOnProcessor;
                _lastGpuRebuildUtc = utcNow;
                return OcrDeviceLossAction.RebuildOnGpu;
            }
        }
    }
}
