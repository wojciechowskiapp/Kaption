using System;
using System.Collections.Generic;
using System.Drawing;
using GI_Subtitles.Models;
using OpenCvSharp;
using PaddleOCRSharp;

namespace GI_Subtitles.Services.OCR.Classification;

/// <summary>
/// A gold speaker, optional role and colon share a row with white dialogue. A time,
/// a URL, or punctuation in a continuation must not remove part of the spoken text.
/// </summary>
public sealed class InlineSpeakerClassifier : ITextBlockClassifier
{
    public static readonly InlineSpeakerClassifier Instance = new(false);
    public static readonly InlineSpeakerClassifier WithJunkFilter = new(true);
    private readonly bool _filterJunk;

    private InlineSpeakerClassifier(bool filterJunk) => _filterJunk = filterJunk;

    public DetectedTextResult Classify(Mat colorFrame, List<TextBlock> textBlocks)
    {
        var result = new DetectedTextResult();
        if (textBlocks is not { Count: > 0 }) return result;

        var usable = new List<TextBlockInfo>(textBlocks.Count);
        foreach (var block in textBlocks)
        {
            if (block?.BoxPoints is not { Length: >= 4 } || string.IsNullOrWhiteSpace(block.Text)) continue;
            if (_filterJunk && OcrTextJunkFilter.IsJunk(block.Text) && !Separator(block.Text)) continue;
            var info = OcrBlockGeometry.ToTextBlockInfo(block, false);
            if (info.BoundingRect.Width > 0 && info.BoundingRect.Height > 0) usable.Add(info);
        }
        if (usable.Count == 0) return result;

        var rows = GeometryTextBlockClassifier.GroupIntoRowBands(usable);
        if (_filterJunk) rows.RemoveAll(row => row.TrueForAll(b => Separator(b.Text)));
        if (rows.Count == 0) return result;
        SplitHead(colorFrame, rows[0], rows.Count > 1 ? rows[1][0].BoundingRect.Left : null, result);
        for (int i = 1; i < rows.Count; i++) result.DialogueBlocks.AddRange(rows[i]);
        if (_filterJunk) result.DialogueBlocks.RemoveAll(b => Separator(b.Text));
        return result;
    }

    private static bool Separator(string text) => text.Trim() is "|" or ":" or "：";

    private static void SplitHead(Mat frame, List<TextBlockInfo> row, float? column, DetectedTextResult result)
    {
        // OCR can return the label, role, colon and body as separate islands.
        // Look only as far as the first colon in the first physical row.
        string label = "";
        for (int i = 0; i < row.Count && label.Length <= 64; i++)
        {
            var block = row[i];
            string text = block.Text.Trim();
            int colon = text.IndexOfAny([':', '：']);
            if (colon < 0)
            {
                label += text + " ";
                continue;
            }

            label = (label + text[..colon]).Trim();
            string body = text[(colon + 1)..].TrimStart();
            if (!IsLabel(label) || body.StartsWith("//", StringComparison.Ordinal) ||
                body.Length > 0 && char.IsDigit(body[0]) && char.IsDigit(label[^1])) break;

            float fraction = (float)(text.Length - body.Length) / text.Length;
            if (body.Length > 0)
            {
                var box = block.BoundingRect;
                float guess = box.Left + box.Width * fraction;
                if (column is { } start && Math.Abs(start - guess) < box.Height) guess = start;
                fraction = Math.Clamp((SpeechStart(frame, box, guess) - box.Left) / box.Width, 0, 1);
            }
            var name = Piece(block, 0, fraction, text[..colon].Trim(), true);
            var speech = body.Length > 0 ? Piece(block, fraction, 1, body, false) : i + 1 < row.Count ? row[i + 1] : null;
            if (!label.Contains('|') && !IsGold(frame, i == 0 ? name : row[0], speech)) break;
            for (int j = 0; j < i; j++)
            {
                row[j].IsNpcText = true;
                result.NpcBlocks.Add(row[j]);
            }
            if (name.Text.Length > 0) result.NpcBlocks.Add(name);
            if (body.Length > 0) result.DialogueBlocks.Add(speech);
            for (int j = i + 1; j < row.Count; j++) result.DialogueBlocks.Add(row[j]);
            return;
        }
        // Even when OCR lost the colon the matcher can recognise the line behind a header.
        // Keep all the words for it, but keep the gold part outside the box used for placement.
        var head = row[0];
        var bounds = head.BoundingRect;
        float edge = SpeechStart(frame, bounds, bounds.Left);
        if (edge > bounds.Left) row[0] = Piece(head, (edge - bounds.Left) / bounds.Width, 1, head.Text, false);
        result.DialogueBlocks.AddRange(row);
    }

    private static bool IsLabel(string label)
    {
        if (label == "???") return true;
        if (label.Length is < 2 or > 64 || !char.IsLetter(label[0])) return false;
        int pipe = label.IndexOf('|');
        if (pipe >= 0 && (pipe == label.Length - 1 || label.LastIndexOf('|') != pipe)) return false;
        foreach (char c in label)
            if (!char.IsLetterOrDigit(c) && c is not (' ' or '|' or '.' or '\'' or '’' or '-' or '_') && !(pipe >= 0 && c == '?')) return false;
        return true;
    }

    // The colon is a narrow island of ink followed by a word space. Compression can wash out its gold,
    // so prefer a gap between gold and white but don't require a particular colour on either side.
    private static unsafe float SpeechStart(Mat frame, RectangleF row, float guess)
    {
        if (frame == null || frame.Empty() || frame.Channels() is not (3 or 4)) return guess;
        float h = row.Height;
        int top = Math.Max(0, (int)(row.Top + h * .06)), bottom = Math.Min(frame.Rows, (int)(row.Bottom - h * .06));
        bool missing = guess == row.Left;
        int end = Math.Min(frame.Cols, (int)Math.Min(row.Right, guess + h * (missing ? 20 : 1.5)));
        int stride = frame.Channels(), last = -1, run = 0;
        byte* data = (byte*)frame.Data;
        long step = frame.Step();
        bool gold = false;
        double best = double.MaxValue;
        float start = guess;
        for (int x = Math.Max(0, (int)Math.Max(row.Left, guess - h * 1.5)); x < end; x++)
        {
            int bright = 0, warm = 0;
            for (int y = top; y < bottom; y++)
            {
                byte* p = data + y * step + x * stride;
                if (p[2] <= 180) continue;
                bright++;
                if (p[2] - p[0] > 28) warm++;
            }
            if (bright == 0) continue;
            int gap = x - last - 1;
            if (last >= 0 && gap > h * .18)
            {
                int middle = x - gap / 2;
                if (missing)
                {
                    if (gap > h * .26 && last - row.Left > h && Warmth(last, -1) is > 15 and var before &&
                        before - Warmth(x, 1) > 20) return middle;
                    last = x;
                    continue;
                }
                double cost = Math.Abs(middle - guess) + Math.Abs(gap - h * .4) * 2;
                if (run <= h * .15) cost -= h * .5;
                if (gold && warm * 2 < bright) cost -= h * .3;
                if (cost < best) (best, start) = (cost, middle);
            }
            run = gap > 0 ? 1 : run + 1;
            gold = warm * 2 >= bright;
            last = x;
        }
        return start;

        double Warmth(int x, int direction)
        {
            int count = 0, sum = 0;
            for (int i = 0; i < h && x >= 0 && x < end; i++, x += direction)
            for (int y = top; y < bottom; y++)
            {
                byte* p = data + y * step + x * stride;
                if (p[2] <= 180) continue;
                sum += p[2] - p[0];
                count++;
            }
            return count > 4 ? (double)sum / count : 0;
        }
    }

    // A video stream washes the gold out of thin letters, and warm scenery tints white ones. On 19 public frames a label
    // without a role was at least 0.56 warmer than the speech beside it. With a role the bar already tells.
    private static bool IsGold(Mat frame, TextBlockInfo label, TextBlockInfo speech)
    {
        if (frame == null || frame.Empty() || frame.Channels() is not (3 or 4)) return false;
        using var hsv = new Mat();
        Cv2.CvtColor(frame, hsv, ColorConversionCodes.BGR2HSV);
        float gold = WarmShare(hsv, label.BoundingRect);
        return gold >= .6f && (speech == null || gold - WarmShare(hsv, speech.BoundingRect) >= .3f);
    }

    /// <summary>How much of the bright ink in a box is yellow or orange, even a pale one.</summary>
    private static float WarmShare(Mat hsv, RectangleF box)
    {
        var area = Rectangle.Intersect(Rectangle.Truncate(box), new Rectangle(0, 0, hsv.Width, hsv.Height));
        if (area.Width <= 0 || area.Height <= 0) return 0;
        using var part = new Mat(hsv, new Rect(area.X, area.Y, area.Width, area.Height));
        using var ink = new Mat();
        using var warm = new Mat();
        Cv2.InRange(part, new Scalar(0, 0, 181), new Scalar(180, 255, 255), ink);
        Cv2.InRange(part, new Scalar(8, 25, 181), new Scalar(45, 255, 255), warm);
        int bright = Cv2.CountNonZero(ink);
        return bright < 5 ? 0 : (float)Cv2.CountNonZero(warm) / bright;
    }

    private static TextBlockInfo Piece(TextBlockInfo parent, float from, float to, string text, bool npc)
    {
        var r = parent.BoundingRect;
        float left = r.Left + from * r.Width;
        float right = r.Left + to * r.Width;
        return new TextBlockInfo
        {
            Text = text, Confidence = parent.Confidence, IsNpcText = npc,
            BoundingRect = RectangleF.FromLTRB(left, r.Top, right, r.Bottom),
            BoxPoints = [new PointF(left, r.Top), new PointF(right, r.Top), new PointF(right, r.Bottom), new PointF(left, r.Bottom)]
        };
    }
}
