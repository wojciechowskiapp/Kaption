using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using GI_Subtitles.Services.Games;
using OpenCvSharp;

namespace GI_Subtitles.Services.Assist.Table
{
    public enum TableRowState
    {
        Empty,
        Read,
        Refused,
    }

    public readonly record struct TableRow(TableRowState State, DateTime Time, string Rank, byte[] Signature, AssistRefusal Refusal);

    // Page zero means the number could not be read.
    public sealed class TablePage
    {
        public AssistOutcome Outcome { get; init; }
        public AssistRefusal Refusal { get; init; }
        /// <summary>The first row that was refused, from 1; 0 when it was the page number or the filter.</summary>
        public int RefusedRow { get; init; }
        public int Number { get; init; }
        /// <summary>The number of pages the game prints beside the page number; 0 when the format has none.</summary>
        public int Total { get; init; }
        public TableRow[] Rows { get; init; } = Array.Empty<TableRow>();
        public byte[] Filter { get; init; }
    }

    // Infer rank from ink colour and keep names only as ink grids.
    // Use nonblocking line recognition without text detection and refuse uncertain rows.
    public sealed class TablePageReader
    {
        public const int SignatureColumns = 24, SignatureRows = 4;
        public const double DefaultMinScore = 0.6;

        private readonly GameAssistBox _box;
        private readonly GameAssistTable _table;
        private readonly (string Id, int Lo, int Hi, int MinSat, int MaxSat)[] _ranks;
        private readonly string _timeFormat;
        private readonly double _minScore;

        // Cache partial results for this page so a busy engine need not start over.
        private ulong _cacheFor;
        private readonly Dictionary<int, (string Text, float Score)> _cache = new Dictionary<int, (string, float)>();
        private readonly int[] _histogram = new int[256 * 3];
        private int[] _inkRows = new int[256];
        private readonly int[] _grid = new int[SignatureColumns * SignatureRows];
        private readonly int[] _rankInk;

        public TablePageReader(GameAssistBox box, GameAssistTable table)
        {
            _box = box ?? throw new ArgumentNullException(nameof(box));
            _table = table ?? throw new ArgumentNullException(nameof(table));
            if (!Usable(box, table)) throw new ArgumentException("The table block is incomplete.", nameof(table));
            var ranks = new List<(string, int, int, int, int)>();
            foreach (var rank in table.Ranks)
                ranks.Add((rank.Key, rank.Value.Hue[0], rank.Value.Hue[1], rank.Value.MinSat, rank.Value.MaxSat ?? 255));
            _ranks = ranks.ToArray();
            _rankInk = new int[_ranks.Length];
            _timeFormat = TableText.Squeeze(table.Time.Format);
            _minScore = table.MinScore > 0 ? table.MinScore : DefaultMinScore;
        }

        public static bool Usable(GameAssistBox box, GameAssistTable t)
        {
            if (box == null || t == null || box.W <= 0 || box.H <= 0) return false;
            if (t.Rows == null || t.Rows.PerPage < 1 || t.Rows.Height < 4 || t.Rows.Y < 0) return false;
            if (t.Rows.Y + t.Rows.PerPage * t.Rows.Height > box.H) return false;
            if (!Inside(t.Name, box) || !Inside(t.Time, box) || string.IsNullOrWhiteSpace(t.Time.Format)) return false;
            if (!Inside(t.Page, box) || (t.Filter != null && !Inside(t.Filter, box))) return false;
            if (t.Page.Format != GameAssistTableCell.FormatNumber && t.Page.Format != GameAssistTableCell.FormatNumberOfTotal) return false;
            if (t.InkContrast < 1 || t.InkContrast > 255 || !(t.MinShare > 0.5) || t.MinShare > 1) return false;
            if (t.Name.InkHeight != null && (t.Name.InkHeight.Length != 2 || t.Name.InkHeight[0] > t.Name.InkHeight[1])) return false;
            if (t.Ranks == null || t.Ranks.Count == 0) return false;
            foreach (GameAssistRank rank in t.Ranks.Values)
            {
                if (rank?.Hue == null || rank.Hue.Length != 2 || rank.Hue[0] < 0 || rank.Hue[1] > 179 || rank.Hue[0] > rank.Hue[1]) return false;
            }
            return true;
        }

        private static bool Inside(GameAssistTableColumn c, GameAssistBox box) => c != null && c.X >= 0 && c.W > 0 && c.X + c.W <= box.W;

        private static bool Inside(GameAssistTableCell c, GameAssistBox box) =>
            c != null && c.X >= 0 && c.Y >= 0 && c.W > 0 && c.H > 0 && c.X + c.W <= box.W && c.Y + c.H <= box.H;

        public int PerPage => _table.Rows.PerPage;

        // Ignore pixels between cells when checking whether a page changed.
        public ulong Fingerprint(AssistPixels pixels)
        {
            ulong hash = 14695981039346656037UL;
            ReadOnlySpan<byte> all = pixels.Span;
            for (int row = 0; row < _table.Rows.PerPage; row++)
            {
                hash = Mix(hash, all, pixels.Stride, NameCell(pixels, row));
                hash = Mix(hash, all, pixels.Stride, TimeCell(pixels, row));
            }
            hash = Mix(hash, all, pixels.Stride, Cell(pixels, _table.Page));
            if (_table.Filter != null) hash = Mix(hash, all, pixels.Stride, Cell(pixels, _table.Filter));
            return hash;
        }

        private static ulong Mix(ulong hash, ReadOnlySpan<byte> all, int stride, Rect cell)
        {
            for (int y = cell.Top; y < cell.Bottom; y++)
            {
                ReadOnlySpan<uint> row = MemoryMarshal.Cast<byte, uint>(all.Slice(y * stride + cell.Left * 4, cell.Width * 4));
                foreach (uint pixel in row) hash = (hash ^ pixel) * 1099511628211UL;
            }
            return hash;
        }

        public TablePage Read(AssistPixels pixels, ulong fingerprint, AssistLineReader read)
        {
            if (read == null) return new TablePage { Outcome = AssistOutcome.Busy };
            if (fingerprint != _cacheFor)
            {
                _cache.Clear();
                _cacheFor = fingerprint;
            }
            using Mat picture = pixels.AsMat();
            ReadOnlySpan<byte> all = pixels.Span;
            double perCanvasY = pixels.Height / (double)_box.H;

            byte[] filter = null;
            if (_table.Filter != null)
            {
                Rect at = Cell(pixels, _table.Filter);
                Ink(all, pixels.Stride, at, ranks: false, out _);
                filter = Signature(at);
            }

            // The page number first: without it nothing on the page can be placed in the history.
            int number = 0;
            Rect pageCell = Cell(pixels, _table.Page);
            InkStats pageInk = Ink(all, pixels.Stride, pageCell, ranks: false, out _);
            if (!pageInk.Any) return new TablePage { Outcome = AssistOutcome.Refused, Refusal = AssistRefusal.NothingBeside, Filter = filter };
            switch (ReadTwice(picture, pageCell, pageInk, key: -1, read, out string pageText))
            {
                case Twice.Busy: return new TablePage { Outcome = AssistOutcome.Busy };
                case Twice.Disagree: return new TablePage { Outcome = AssistOutcome.Refused, Refusal = AssistRefusal.Disagrees, Filter = filter };
                case Twice.Unsure: return new TablePage { Outcome = AssistOutcome.Refused, Refusal = AssistRefusal.NotTheShape, Filter = filter };
            }
            if (!TableText.TryPageNumber(pageText, _table.Page.Format, out number, out int total))
                return new TablePage { Outcome = AssistOutcome.Refused, Refusal = AssistRefusal.NotTheShape, Filter = filter };

            var rows = new TableRow[_table.Rows.PerPage];
            int refusedRow = 0;
            AssistRefusal refusal = AssistRefusal.None;
            bool ended = false;
            for (int i = 0; i < rows.Length; i++)
            {
                TableRow row = ReadRow(picture, all, pixels, i, perCanvasY, read, out bool busy);
                if (busy) return new TablePage { Outcome = AssistOutcome.Busy };
                // A filled row under an empty one is not a list this reader knows.
                if (row.State == TableRowState.Read && ended) row = Refuse(AssistRefusal.NotTheShape);
                if (row.State == TableRowState.Empty) ended = true;
                if (row.State == TableRowState.Refused && refusedRow == 0)
                {
                    refusedRow = i + 1;
                    refusal = row.Refusal;
                }
                rows[i] = row;
            }
            return new TablePage
            {
                Outcome = refusedRow == 0 ? AssistOutcome.Read : AssistOutcome.Refused, Refusal = refusal, RefusedRow = refusedRow,
                Number = number, Total = total, Rows = rows, Filter = filter,
            };
        }

        private TableRow ReadRow(Mat picture, ReadOnlySpan<byte> all, AssistPixels pixels, int index, double perCanvasY, AssistLineReader read, out bool busy)
        {
            busy = false;
            Rect nameCell = NameCell(pixels, index), timeCell = TimeCell(pixels, index);
            InkStats name = Ink(all, pixels.Stride, nameCell, ranks: true, out int rank);
            byte[] signature = name.Any ? Signature(nameCell) : null;
            InkStats time = Ink(all, pixels.Stride, timeCell, ranks: false, out _);
            if (!name.Any && !time.Any) return new TableRow(TableRowState.Empty, default, null, null, AssistRefusal.None);
            if (!name.Any || !time.Any) return Refuse(AssistRefusal.NothingBeside);
            // Ink on the row's own edge: the list is not where the manifest says (it scrolled, or it is another list).
            if (name.TouchesEdge || time.TouchesEdge) return Refuse(AssistRefusal.NotTheShape);
            if (_table.Name.InkHeight != null)
            {
                double tall = (name.Bottom - name.Top + 1) / perCanvasY;
                if (tall < _table.Name.InkHeight[0] || tall > _table.Name.InkHeight[1]) return Refuse(AssistRefusal.NotTheShape);
            }
            if (rank < 0) return Refuse(AssistRefusal.UnknownName);

            switch (ReadTwice(picture, timeCell, time, key: index, read, out string text))
            {
                case Twice.Busy:
                    busy = true;
                    return default;
                case Twice.Disagree: return Refuse(AssistRefusal.Disagrees);
                case Twice.Unsure: return Refuse(AssistRefusal.NotTheShape);
            }
            if (!TableText.TryTime(text, _timeFormat, out DateTime when)) return Refuse(AssistRefusal.NotTheShape);
            return new TableRow(TableRowState.Read, when, _ranks[rank].Id, signature, AssistRefusal.None);
        }

        private static TableRow Refuse(AssistRefusal why) => new TableRow(TableRowState.Refused, default, null, null, why);

        private enum Twice
        {
            Agree,
            Busy,
            Disagree,
            Unsure,
        }

        // Require the tight crop and a wider double-size crop
        // to agree exactly to reject isolated OCR errors.
        private Twice ReadTwice(Mat picture, Rect cell, InkStats ink, int key, AssistLineReader read, out string text)
        {
            text = null;
            string first = null;
            for (int pass = 0; pass < 2; pass++)
            {
                int cacheKey = (key + 1) * 2 + pass;
                if (!_cache.TryGetValue(cacheKey, out (string Text, float Score) got))
                {
                    int tall = ink.Bottom - ink.Top + 1;
                    int pad = Math.Max(2, pass == 0 ? tall / 4 : tall * 3 / 5);
                    var cut = new Rect(cell.Left + ink.Left - pad, cell.Top + ink.Top - pad, ink.Right - ink.Left + 1 + pad * 2, tall + pad * 2)
                        .Intersect(new Rect(0, 0, picture.Width, picture.Height));
                    if (cut.Width <= 0 || cut.Height <= 0) return Twice.Unsure;
                    double grow = (pass == 0 ? 48.0 : 96.0) / cut.Height;
                    using var roi = new Mat(picture, cut);
                    using var bgr = new Mat();
                    Cv2.CvtColor(roi, bgr, ColorConversionCodes.BGRA2BGR);
                    using var line = new Mat();
                    Cv2.Resize(bgr, line, new Size(Math.Max(1, (int)Math.Round(cut.Width * grow)), Math.Max(1, (int)Math.Round(cut.Height * grow))), 0, 0,
                        grow > 1 ? InterpolationFlags.Cubic : InterpolationFlags.Area);
                    if (!read(line, out string seen, out float score)) return Twice.Busy;
                    got = (seen ?? "", score);
                    _cache[cacheKey] = got;
                }
                if (got.Score < _minScore) return Twice.Unsure;
                string squeezed = TableText.Squeeze(got.Text);
                if (pass == 0) first = squeezed;
                else if (!string.Equals(first, squeezed, StringComparison.Ordinal)) return Twice.Disagree;
            }
            text = first;
            return Twice.Agree;
        }

        private readonly record struct InkStats(bool Any, int Left, int Top, int Right, int Bottom, bool TouchesEdge);

        // Median background colour works on both dark and light lists.
        // A rank needs the configured share of ink.
        private InkStats Ink(ReadOnlySpan<byte> all, int stride, Rect cell, bool ranks, out int rank)
        {
            rank = -1;
            Array.Clear(_histogram);
            for (int y = cell.Top; y < cell.Bottom; y++)
            {
                ReadOnlySpan<byte> row = all.Slice(y * stride + cell.Left * 4, cell.Width * 4);
                for (int x = 0; x < row.Length; x += 4)
                {
                    _histogram[row[x]]++;
                    _histogram[256 + row[x + 1]]++;
                    _histogram[512 + row[x + 2]]++;
                }
            }
            int half = cell.Width * cell.Height / 2;
            int backB = Median(_histogram, 0, half), backG = Median(_histogram, 256, half), backR = Median(_histogram, 512, half);

            if (_inkRows.Length < cell.Height) _inkRows = new int[cell.Height];
            Array.Clear(_inkRows, 0, cell.Height);
            Array.Clear(_grid);
            Array.Clear(_rankInk);
            int contrast = _table.InkContrast, total = 0, left = int.MaxValue, right = -1;
            for (int y = 0; y < cell.Height; y++)
            {
                ReadOnlySpan<byte> row = all.Slice((cell.Top + y) * stride + cell.Left * 4, cell.Width * 4);
                int gridRow = y * SignatureRows / cell.Height * SignatureColumns;
                for (int x = 0; x < cell.Width; x++)
                {
                    int b = row[x * 4], g = row[x * 4 + 1], r = row[x * 4 + 2];
                    if (Math.Abs(b - backB) < contrast && Math.Abs(g - backG) < contrast && Math.Abs(r - backR) < contrast) continue;
                    total++;
                    _inkRows[y]++;
                    if (x < left) left = x;
                    if (x > right) right = x;
                    _grid[gridRow + x * SignatureColumns / cell.Width]++;
                    if (ranks)
                    {
                        int at = RankOf(b, g, r);
                        if (at >= 0) _rankInk[at]++;
                    }
                }
            }
            // A few stray pixels are not ink: a row needs two, a cell a two-thousandth of its area (a four-letter name passes).
            if (total < Math.Max(12, cell.Width * cell.Height / 2000)) return default;
            int top = 0, bottom = cell.Height - 1;
            while (top < cell.Height && _inkRows[top] < 2) top++;
            while (bottom > top && _inkRows[bottom] < 2) bottom--;
            if (top >= cell.Height) return default;
            if (ranks)
            {
                for (int i = 0; i < _rankInk.Length; i++)
                {
                    if (_rankInk[i] >= total * _table.MinShare) rank = i;
                }
            }
            bool touches = top == 0 || bottom == cell.Height - 1;
            return new InkStats(true, left, top, right, bottom, touches);
        }

        private static int Median(int[] histogram, int from, int half)
        {
            int seen = 0;
            for (int v = 0; v < 256; v++)
            {
                seen += histogram[from + v];
                if (seen > half) return v;
            }
            return 255;
        }

        /// <summary>The rank whose colour this pixel has: hue as OpenCV counts it (0 to 179), saturation 0 to 255.</summary>
        private int RankOf(int b, int g, int r)
        {
            int max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), spread = max - min;
            int saturation = max == 0 ? 0 : spread * 255 / max;
            int hue = 0;
            if (spread > 0)
            {
                double degrees = max == r ? 60.0 * (g - b) / spread : max == g ? 120 + 60.0 * (b - r) / spread : 240 + 60.0 * (r - g) / spread;
                if (degrees < 0) degrees += 360;
                hue = (int)(degrees / 2) % 180;
            }
            for (int i = 0; i < _ranks.Length; i++)
            {
                if (saturation >= _ranks[i].MinSat && saturation <= _ranks[i].MaxSat && hue >= _ranks[i].Lo && hue <= _ranks[i].Hi) return i;
            }
            return -1;
        }

        // Store coverage per cell from 0 to 255 so signatures compare across window sizes.
        private byte[] Signature(Rect cell)
        {
            var signature = new byte[_grid.Length];
            double perCell = cell.Width / (double)SignatureColumns * (cell.Height / (double)SignatureRows);
            for (int i = 0; i < signature.Length; i++) signature[i] = (byte)Math.Min(255, (int)Math.Round(_grid[i] * 255 / perCell));
            return signature;
        }

        private Rect NameCell(AssistPixels pixels, int row) => RowCell(pixels, _table.Name, row);

        private Rect TimeCell(AssistPixels pixels, int row) => RowCell(pixels, _table.Time, row);

        private Rect RowCell(AssistPixels pixels, GameAssistTableColumn column, int row) =>
            Place(pixels, column.X, _table.Rows.Y + row * _table.Rows.Height, column.W, _table.Rows.Height);

        private Rect Cell(AssistPixels pixels, GameAssistTableCell cell) => Place(pixels, cell.X, cell.Y, cell.W, cell.H);

        /// <summary>Canvas pixels inside the box to pixels of the picture, which is the box at this window's scale.</summary>
        private Rect Place(AssistPixels pixels, int x, int y, int w, int h)
        {
            double sx = pixels.Width / (double)_box.W, sy = pixels.Height / (double)_box.H;
            int left = Math.Clamp((int)Math.Round(x * sx), 0, pixels.Width - 1), top = Math.Clamp((int)Math.Round(y * sy), 0, pixels.Height - 1);
            int right = Math.Clamp((int)Math.Round((x + w) * sx), left + 1, pixels.Width), bottom = Math.Clamp((int)Math.Round((y + h) * sy), top + 1, pixels.Height);
            return new Rect(left, top, right - left, bottom - top);
        }
    }

    // Never substitute letters for digits. Require the exact declared format.
    public static class TableText
    {
        // OCR spacing varies. Ignore spaces and normalize full-width characters.
        public static string Squeeze(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string folded = text.Normalize(NormalizationForm.FormKC);
            var kept = new StringBuilder(folded.Length);
            foreach (char c in folded)
            {
                if (!char.IsWhiteSpace(c)) kept.Append(c);
            }
            return kept.ToString();
        }

        // Each y, M, d, H, m or s matches one digit. Other characters are literal.
        public static bool TryTime(string text, string format, out DateTime time)
        {
            time = default;
            string s = Squeeze(text);
            if (string.IsNullOrEmpty(format) || s.Length != format.Length) return false;
            int year = 0, month = 0, day = 0, hour = 0, minute = 0, second = 0;
            bool hasYear = false, hasMonth = false, hasDay = false;
            for (int i = 0; i < format.Length; i++)
            {
                char f = format[i], c = s[i];
                if ("yMdHms".IndexOf(f) < 0)
                {
                    if (c != f) return false;
                    continue;
                }
                if (c < '0' || c > '9') return false;
                int digit = c - '0';
                switch (f)
                {
                    case 'y': year = year * 10 + digit; hasYear = true; break;
                    case 'M': month = month * 10 + digit; hasMonth = true; break;
                    case 'd': day = day * 10 + digit; hasDay = true; break;
                    case 'H': hour = hour * 10 + digit; break;
                    case 'm': minute = minute * 10 + digit; break;
                    default: second = second * 10 + digit; break;
                }
            }
            if (!hasYear || !hasMonth || !hasDay) return false;
            if (year < 2000 || year > 2200 || month < 1 || month > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)) return false;
            if (hour > 23 || minute > 59 || second > 59) return false;
            time = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified);
            return true;
        }

        // The game shows either n or n/m, where n cannot exceed m.
        public static bool TryPageNumber(string text, string format, out int number, out int total)
        {
            number = total = 0;
            string s = Squeeze(text);
            int slash = s.IndexOf('/');
            bool withTotal = format == GameAssistTableCell.FormatNumberOfTotal;
            if (withTotal != (slash >= 0)) return false;
            ReadOnlySpan<char> page = withTotal ? s.AsSpan(0, slash) : s.AsSpan();
            if (!Digits(page, out int n) || n < 1) return false;
            int of = 0;
            if (withTotal && (!Digits(s.AsSpan(slash + 1), out of) || n > of)) return false;
            number = n;
            total = of;
            return true;
        }

        private static bool Digits(ReadOnlySpan<char> s, out int value)
        {
            value = 0;
            if (s.Length == 0 || s.Length > 4) return false;
            foreach (char c in s)
            {
                if (c < '0' || c > '9') return false;
                value = value * 10 + (c - '0');
            }
            return true;
        }
    }
}
