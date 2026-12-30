using System;
using System.Collections.Generic;
using GI_Subtitles.Core.Pooling;
using GI_Subtitles.Models;
using OpenCvSharp;

namespace GI_Subtitles.Services.OCR
{
    /// <summary>
    /// On the capture thread, check for letters beyond a possible whole line, allowing trailing punctuation.
    /// Snow and sparkles change half the full-frame comparisons even on finished Genshin lines.
    /// </summary>
    public sealed class TypingWatch
    {
        // Distances use row heights and ink uses lit pixels per height squared. In seven Genshin scenes this held
        // 620 of 626 unfinished lines and released 247 of 250 finished lines immediately, all by the second look.
        private const double Before = 1.0, LastMarks = 1.2, Beyond = 3.0, MinInk = 0.02;

        private IReadOnlyList<TextBlockInfo> _rows;
        private bool _pictureMoving, _lookedSinceRead, _stillTyping;
        private double _inkAtLastLook;
        private int _read, _unchangedLooks;

        /// <summary>
        /// A read ID distinguishes a held match from a later read
        /// of the same words. Zero means no hold.
        /// </summary>
        public int HeldRead => _stillTyping ? _read : 0;

        public void ReadStarted(bool pictureMoving)
        {
            _pictureMoving = pictureMoving;
            _lookedSinceRead = false;
        }

        /// <summary>
        /// A frame captured during OCR can settle the question immediately.
        /// Cached reads lack row boxes.
        /// </summary>
        public void ReadFinished(Mat read, Mat latest, IReadOnlyList<TextBlockInfo> rows)
        {
            _rows = rows;
            _inkAtLastLook = -1;
            _unchangedLooks = 0;
            _read++;
            _stillTyping = _pictureMoving && (rows == null || !_lookedSinceRead || GoesOn(read, latest));
        }

        /// <summary>
        /// After two unchanged frames the gate stops reading. Waiting longer could hide the line forever.
        /// Without row boxes, only the whole frame can tell us whether the line changed.
        /// </summary>
        public bool Look(Mat read, Mat now, bool pictureChanged)
        {
            _lookedSinceRead = true;
            if (!_stillTyping) return false;
            _unchangedLooks = pictureChanged ? 0 : _unchangedLooks + 1;
            if (_unchangedLooks < 2 && (_rows == null ? pictureChanged : GoesOn(read, now))) return false;
            _stillTyping = false;
            return true;
        }

        public void Reset()
        {
            _rows = null;
            _stillTyping = _pictureMoving = _lookedSinceRead = false;
        }

        // Check every row because a stray glyph below the text can become the last row.
        private bool GoesOn(Mat read, Mat now)
        {
            if (read == null || now == null || read.Size() != now.Size() || read.Type() != now.Type()) return true;
            double ink = 0;
            bool farther = false;
            foreach (TextBlockInfo row in _rows)
            {
                double near = NewInk(read, now, row.BoundingRect, -Before, LastMarks);
                if (near <= MinInk) continue;
                ink += near;
                farther |= NewInk(read, now, row.BoundingRect, LastMarks, Beyond) > MinInk;
            }
            bool stopped = _inkAtLastLook >= 0 && Math.Abs(ink - _inkAtLastLook) <= MinInk;
            _inkAtLastLook = ink;
            return ink > 0 && (farther || !stopped);
        }

        private static double NewInk(Mat read, Mat now, System.Drawing.RectangleF row, double from, double to)
        {
            double height = row.Height;
            int left = (int)Math.Max(0, Math.Max(row.Left, row.Right + from * height));
            int right = (int)Math.Min(now.Cols, row.Right + to * height);
            int top = (int)Math.Max(0, row.Top), bottom = (int)Math.Min(now.Rows, row.Bottom);
            if (right <= left || bottom <= top) return 0;

            var place = new Rect(left, top, right - left, bottom - top);
            using Mat before = new Mat(read, place), after = new Mat(now, place);
            Mat fresh = MatPool.Default.Rent(place.Height, place.Width, now.Type());
            try
            {
                Cv2.Subtract(after, before, fresh);
                return Cv2.CountNonZero(fresh) / (height * height);
            }
            finally { MatPool.Default.Return(fresh); }
        }
    }
}
