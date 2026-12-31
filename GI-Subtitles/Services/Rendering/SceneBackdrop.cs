using System;
using System.Drawing;
using OpenCvSharp;

namespace GI_Subtitles.Services.Rendering
{
    /// <summary>
    /// The scene behind the panel as a handful of coloured cells, which the panel stretches into a soft background. It comes from the
    /// frame the reader already has, so it costs no second look at the screen.
    /// </summary>
    public static class SceneBackdrop
    {
        public const int Columns = 24, Rows = 4, Bytes = Columns * Rows * 4;
        public const byte Alpha = 255;
        private const int Across = 8, Down = 6;
        // The letters of all games are brighter than this. A cell with fewer free samples than Enough holds little else.
        private const int Letter = 200, Enough = 8;

        /// <summary>
        /// Fills <paramref name="cells"/> (BGRA) from the part of the frame under the background, which may reach past the frame. What lies
        /// within <paramref name="reach"/> pixels of a letter is its edge or shadow and does not count. No cell gets brighter than <paramref name="mostLight"/>.
        /// </summary>
        public static unsafe void Read(Mat frame, Rectangle area, double reach, double mostLight, byte[] cells)
        {
            int channels = frame.Channels();
            if (frame.Empty() || channels < 3 || area.Width <= 0 || area.Height <= 0) return;
            byte* data = (byte*)frame.Data;
            long step = frame.Step();
            int bottom = frame.Rows - 1, right = frame.Cols - 1;
            Span<int> seen = stackalloc int[Across * Down], free = stackalloc int[Across * Down];
            Span<bool> guessed = stackalloc bool[Columns * Rows];
            Span<(int X, int Y)> around = stackalloc (int, int)[16];
            for (int i = 0; i < around.Length; i++)
            {
                double far = i < 8 ? reach : reach / 2, turn = i * Math.PI / 4;
                around[i] = ((int)Math.Round(far * Math.Cos(turn)), (int)Math.Round(far * Math.Sin(turn)));
            }
            byte* At(int x, int y) => data + Math.Clamp(y, 0, bottom) * step + Math.Clamp(x, 0, right) * channels;
            static int Light(byte* p) => (p[0] * 19 + p[1] * 183 + p[2] * 54) >> 8;
            for (int row = 0; row < Rows; row++)
            for (int column = 0; column < Columns; column++)
            {
                int count = 0;
                for (int i = 0; i < seen.Length; i++)
                {
                    int x = area.X + (int)((column + (i % Across + 0.5) / Across) * area.Width / Columns);
                    int y = area.Y + (int)((row + (i / Across + 0.5) / Down) * area.Height / Rows);
                    byte* p = At(x, y);
                    // Brightness in front, so that sorting puts the letters and their outline at the two ends.
                    int light = Light(p);
                    seen[i] = light << 23 | (p[2] >> 1) << 16 | p[1] << 8 | p[0];
                    bool letter = light > Letter;
                    for (int j = 0; j < around.Length && !letter; j++) letter = Light(At(x + around[j].X, y + around[j].Y)) > Letter;
                    if (!letter) free[count++] = seen[i];
                }
                bool guess = guessed[row * Columns + column] = count < Enough;
                var colours = guess ? seen : free[..count];
                colours.Sort();
                // Words in colour are darker than white ones, so the brighter part is left out.
                int blue = 0, green = 0, red = 0, from = colours.Length / (guess ? 10 : 5), to = colours.Length * (guess ? 35 : 60) / 100;
                foreach (int colour in colours[from..to]) (blue, green, red) = (blue + (colour & 255), green + (colour >> 8 & 255), red + (colour >> 16 & 127) * 2);
                Store(cells, (row * Columns + column) * 4, blue / (to - from), green / (to - from), red / (to - from), mostLight);
            }
            TakeOutHeavyLetters(cells, guessed);
        }

        // Some games write so thick that a cell holds nothing but letters. They only stand in the middle rows and are brighter than what is above and below.
        private static void TakeOutHeavyLetters(byte[] cells, Span<bool> guessed)
        {
            int below = (Rows - 1) * Columns * 4;
            for (int row = 1; row < Rows - 1; row++)
            for (int column = 0; column < Columns * 4; column += 4)
            {
                int at = row * Columns * 4 + column;
                int Light(int cell) => cells[cell] + 4 * cells[cell + 1] + 2 * cells[cell + 2];
                if (!guessed[at / 4] || Light(at) <= Math.Max(Light(column), Light(below + column))) continue;
                for (int i = 0; i < 3; i++) cells[at + i] = (byte)((cells[column + i] + cells[below + column + i]) / 2);
            }
        }

        private static void Store(byte[] cells, int at, int blue, int green, int red, double mostLight)
        {
            double b = Math.Pow(blue / 255.0, 2.2), g = Math.Pow(green / 255.0, 2.2), r = Math.Pow(red / 255.0, 2.2);
            double light = 0.0722 * b + 0.7152 * g + 0.2126 * r;
            double keep = light > mostLight ? Math.Pow(mostLight / light, 1 / 2.2) : 1;
            (cells[at], cells[at + 1], cells[at + 2], cells[at + 3]) = ((byte)(blue * keep), (byte)(green * keep), (byte)(red * keep), Alpha);
        }

        private const int Visible = 8, NewScene = 20; // the largest change of one cell, and the change of all cells on average

        /// <summary>Moves <paramref name="shown"/> towards the newest colours: half the way while the scene drifts, at once for a new one. False when nobody would see it.</summary>
        public static bool Follow(byte[] shown, byte[] seen)
        {
            int most = 0, sum = 0;
            for (int cell = 0; cell < Bytes; cell += 4)
            {
                int change = 0;
                for (int i = cell; i < cell + 3; i++) change = Math.Max(change, Math.Abs(shown[i] - seen[i]));
                (most, sum) = (Math.Max(most, change), sum + change);
            }
            if (most < Visible) return false;
            bool cut = sum >= NewScene * Columns * Rows; // a flash in one place is no new scene
            for (int i = 0; i < Bytes; i++) shown[i] = cut ? seen[i] : (byte)((shown[i] + seen[i] + 1) / 2);
            return true;
        }

        // One dot of the picture covers this much of the screen, in DIPs. The colours are soft, so more dots would show nothing new.
        private const double DotWidth = 8, DotHeight = 3;

        /// <summary>
        /// The cells as one picture (premultiplied BGRA) for an area of <paramref name="width"/> by <paramref name="height"/> DIPs. They flow
        /// into each other without an edge, and the picture fades out at its sides, so the card draws it once and needs no mask.
        /// </summary>
        public static (int Columns, int Rows, byte[] Pixels) Paint(byte[] cells, double width, double height, double fadeLeft, double fadeRight,
            double fadeAbove, double fadeBelow, System.Windows.Rect frame = default)
        {
            // The same screen point always looks up the same cells, even when the next line is shorter.
            if (frame.Width <= 0 || frame.Height <= 0) frame = new(-fadeLeft, -fadeAbove, width, height);
            int columns = Math.Max(Columns, (int)(width / DotWidth)), rows = Math.Max(Rows, (int)(height / DotHeight));
            var pixels = new byte[columns * rows * 4];
            Span<int> first = new int[columns];
            Span<float> across = new float[columns * 4], shown = new float[columns], down = stackalloc float[4], line = stackalloc float[Columns * 3];
            for (int x = 0; x < columns; x++)
            {
                double at = (x + 0.5) * width / columns;
                shown[x] = Fade(Math.Min(at / fadeLeft, (width - at) / fadeRight));
                double inColumns = (at - fadeLeft - frame.X) * Columns / frame.Width;
                first[x] = (int)Math.Floor(inColumns - 0.5) - 1;
                Blend(inColumns, across.Slice(x * 4, 4));
            }
            for (int y = 0; y < rows; y++)
            {
                double at = (y + 0.5) * height / rows;
                float shownHere = Math.Min(Fade(at / fadeAbove), Fade((height - at) / fadeBelow));
                double inRows = (at - fadeAbove - frame.Y) * Rows / frame.Height;
                Blend(inRows, down);
                int row = (int)Math.Floor(inRows - 0.5) - 1;
                line.Clear();
                for (int i = 0; i < 4; i++)
                {
                    int from = Math.Clamp(row + i, 0, Rows - 1) * Columns * 4;
                    for (int to = 0; to < line.Length; to++) line[to] += down[i] * cells[from + to / 3 * 4 + to % 3];
                }
                for (int x = 0; x < columns; x++)
                {
                    int column = first[x], to = (y * columns + x) * 4;
                    float blue = 0, green = 0, red = 0, alpha = shownHere * shown[x];
                    for (int j = 0; j < 4; j++)
                    {
                        int from = Math.Clamp(column + j, 0, Columns - 1) * 3;
                        float part = across[x * 4 + j];
                        (blue, green, red) = (blue + part * line[from], green + part * line[from + 1], red + part * line[from + 2]);
                    }
                    (pixels[to], pixels[to + 1], pixels[to + 2], pixels[to + 3]) =
                        ((byte)(blue * alpha), (byte)(green * alpha), (byte)(red * alpha), (byte)(Alpha * alpha));
                }
            }
            return (columns, rows, pixels);
        }

        private static float Fade(double way) => (float)Math.Pow(Math.Clamp(way, 0, 1), 1.6);

        // How much each of the four nearest cells counts (a cubic B-spline: the colour and its slope change without a step).
        private static void Blend(double at, Span<float> parts)
        {
            double t = at - 0.5 - Math.Floor(at - 0.5), u = 1 - t;
            parts[0] = (float)(u * u * u / 6);
            parts[1] = (float)((3 * t * t * t - 6 * t * t + 4) / 6);
            parts[2] = (float)((3 * u * u * u - 6 * u * u + 4) / 6);
            parts[3] = (float)(t * t * t / 6);
        }
    }
}
