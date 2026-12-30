using System;

namespace GI_Subtitles.Services.Diagnostics
{
    // On the UI thread, measure from the first visual change through typing, retries and waits for OCR.
    // Moving backgrounds can add one extra read to the estimate.
    public sealed class LineClock
    {
        private DateTime _changed;             // the picture first differed from the last read; default = it does not
        private DateTime _changedWhileReading; // the same, noticed while a read was running
        private DateTime _ofRead;              // _changed as the running read found it
        private DateTime _line;                // when the line on screen began
        private string _text;

        public void Tick(bool reading, bool changedVsPrevious, bool changedVsRead, DateTime now)
        {
            if (reading)
            {
                if (changedVsPrevious && _changedWhileReading == default) _changedWhileReading = now;
                return;
            }
            if (!changedVsRead) _changed = _changedWhileReading = default;
            else if (_changed == default) _changed = _changedWhileReading == default ? now : _changedWhileReading;
        }

        // Manual Ctrl+1 reads have no known start time.
        public void ReadStarted(bool known)
        {
            _ofRead = known ? _changed : default;
            _changed = _changedWhileReading = default;
        }

        /// <summary>The read gave no answer: its line still waits.</summary>
        public void ReadFailed()
        {
            if (_ofRead != default) _changed = _ofRead;
        }

        public void ReadFinished(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length < 2)
            {
                _text = null;
                _line = default;
                return;
            }
            // More of the same line keeps the line's start.
            if (!RunStats.SameLine(_text, text)) _line = _ofRead;
            _text = text;
        }

        /// <summary>The line was shown: how late, in milliseconds, or null when its start is not known.</summary>
        public double? Shown(DateTime now)
        {
            DateTime since = _line;
            _line = default; // the same line shown again has no start of its own
            return since == default || now < since ? null : (now - since).TotalMilliseconds;
        }

        public void Reset()
        {
            _changed = _changedWhileReading = _ofRead = _line = default;
            _text = null;
        }
    }
}
