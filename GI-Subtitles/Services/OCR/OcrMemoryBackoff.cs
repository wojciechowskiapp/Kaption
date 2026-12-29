using System;
using OpenCvSharp;

namespace GI_Subtitles.Services.OCR
{
    // Owned by the OCR dispatcher. Avoid polling system memory on the capture path.
    internal sealed class OcrMemoryBackoff
    {
        private int _seconds;
        private long _lastFailure;
        private bool _notified;
        private bool _gpuRead;

        private const int OutOfMemoryResult = unchecked((int)0x8007000E);

        public static bool IsAllocationFailure(Exception error)
        {
            for (; error != null; error = error.InnerException)
                if (error is OpenCVException { Status: ErrorCode.StsNoMem } or OutOfMemoryException ||
                    error.HResult == OutOfMemoryResult ||
                    // ONNX Runtime has no result code of its own for it: DirectML's stands in the message.
                    error.Message?.Contains("8007000E", StringComparison.OrdinalIgnoreCase) == true)
                    return true;
            return false;
        }

        public bool Paused(long now) => _seconds > 0 && now - _lastFailure < _seconds * 1000;

        // The card's allocations have gone away. Keep pauses for capture failures or real RAM pressure.
        public void SwitchedToProcessor(bool memoryNearlyFull)
        {
            if (_gpuRead && !memoryNearlyFull) _seconds = 0;
            _gpuRead = false;
        }

        public (int DelaySeconds, bool Notify) Record(long now, bool gpuRead = false)
        {
            _gpuRead = gpuRead;
            bool repeatedFailure = _seconds != 0 && now - _lastFailure < 60_000;
            _seconds = repeatedFailure ? Math.Min(16, 2 * _seconds) : 2;
            _lastFailure = now;
            bool notify = !_notified && repeatedFailure;
            _notified |= notify;
            return (_seconds, notify);
        }
    }
}
