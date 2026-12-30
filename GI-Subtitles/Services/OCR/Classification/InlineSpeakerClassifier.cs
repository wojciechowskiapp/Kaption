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
            if (_filterJunk && OcrTextJunkFilter.IsJunk(block.Text)) continue;
            var info = OcrBlockGeometry.ToTextBlockInfo(block, false);
            if (info.BoundingRect.Width > 0 && info.BoundingRect.Height > 0) usable.Add(info);
        }
        if (usable.Count == 0) return result;

        var rows = GeometryTextBlockClassifier.GroupIntoRowBands(usable);
        if (rows.Count == 0) return result;
        SplitHead(colorFrame, rows[0], result);
        for (int i = 1; i < rows.Count; i++) result.DialogueBlocks.AddRange(rows[i]);
        return result;
    }

    private static void SplitHead(Mat frame, List<TextBlockInfo> row, DetectedTextResult result)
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

            // Estimate only the boundary inside a joined OCR box. Keep all other
            // bounding boxes intact, in particular the start of the second row.
            float fraction = (float)(text.Length - body.Length) / text.Length;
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
        result.DialogueBlocks.AddRange(row);
    }

    private static bool IsLabel(string label)
    {
        if (label.Length is < 2 or > 64 || !char.IsLetter(label[0])) return false;
        int pipe = label.IndexOf('|');
        if (pipe >= 0 && (pipe == label.Length - 1 || label.LastIndexOf('|') != pipe)) return false;
        foreach (char c in label)
            if (!char.IsLetterOrDigit(c) && c is not (' ' or '|' or '.' or '\'' or '’' or '-' or '_')) return false;
        return true;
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
