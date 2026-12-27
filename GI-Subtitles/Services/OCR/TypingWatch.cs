using System;
using System.Collections.Generic;
using GI_Subtitles.Core.Pooling;
using GI_Subtitles.Models;
using OpenCvSharp;

namespace GI_Subtitles.Services.OCR
{
    /// <summary>
    /// Whether the line that was read last is still being typed. "Another" is a whole short line of the pack and the
    /// start of "Another reader joins the fray...", and nothing in the read tells them apart. The next captured picture
    /// does: a line being typed gets new letters just right of the ones that were read.
    ///
    /// <para>A read often misses only the last mark or two ("Whaaa.." for "Whaaa...!?"), and its match is right. So a line
    /// that stopped just past the read is whole as well; a longer one runs on by several letters between two looks.</para>
    ///
    /// <para>Only those places are compared. The whole picture will not do: on a Genshin line that is finished, snow
    /// and sparkles still change it in half of the looks, and a short line would wait for them.</para>
    ///
    /// <para>Owned by the capture tick's thread. The pictures are the change gate's own binarised frames, so a look
    /// costs one small comparison per row, and only while a line waits.</para>
    /// </summary>
    public sealed class TypingWatch
    {
        // In row heights: where new letters are looked for around a row's right edge, and from where on they are too many
        // for the last marks of the same line. Ink is lit pixels per height squared; a letter has more than MinInk.
        // On the pixels of 7 Genshin scenes 620 of 626 unfinished lines were held and all 250 finished ones let go by the
        // second look, 247 of them at the first.
        private const double Before = 1.0, LastMarks = 1.2, Beyond = 3.0, MinInk = 0.02;

        private IReadOnlyList<TextBlockInfo> _rows;
        private bool _pictureMoving, _lookedSinceRead, _stillTyping;
        private double _inkAtLastLook;
        private int _read, _unchangedLooks;

        /// <summary>
        /// The number of the last read while it may be the start of a longer line, else 0: its match for a whole line is
        /// not to be shown yet. The number changes with every read, so the resolver can tell a second one.
        /// </summary>
        public int HeldRead => _stillTyping ? _read : 0;

        /// <param name="pictureMoving">The picture never settled before this read (<see cref="OcrTriggerGate.Decision.Forced"/>).</param>
        public void ReadStarted(bool pictureMoving)
        {
            _pictureMoving = pictureMoving;
            _lookedSinceRead = false;
        }

        /// <summary>
        /// The read of <paramref name="read"/> is back. A picture captured while it ran answers at once.
        /// </summary>
        /// <param name="latest">The newest captured picture; it may be the one that was read.</param>
        /// <param name="rows">The body rows of the read; null when the text came from the picture cache.</param>
        public void ReadFinished(Mat read, Mat latest, IReadOnlyList<TextBlockInfo> rows)
        {
            _rows = rows;
            _inkAtLastLook = -1;
            _unchangedLooks = 0;
            _read++;
            _stillTyping = _pictureMoving && (rows == null || !_lookedSinceRead || GoesOn(read, latest));
        }

        /// <summary>
        /// One capture tick. True when the waiting line turns out to be whole: show it now.
        /// </summary>
        /// <param name="pictureChanged">
        /// The gate's word on the whole picture. Unchanged twice, it will not read again: waiting longer would keep the line
        /// off the screen for good. For a read without rows it is the only word.
        /// </param>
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

        /// <summary>Every row counts, not only the last: a stray glyph under the line is a row of its own.</summary>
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

        /// <summary>Pixels lit now and dark in the read, between two distances from the row's right edge.</summary>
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
