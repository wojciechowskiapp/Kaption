using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using GI_Subtitles.Views.Shell;

namespace GI_Subtitles.Services.Study;

/// <summary>
/// A lesson as a link to Kaption Learn. The lines sit after the '#', which a browser never sends to a server. The page
/// refuses a link that breaks any limit below, so the oldest lines are left out until the rest fits.
/// </summary>
internal static class StudyLink
{
    private const int DataLimit = 40_000, LineLimit = 500, TextLimit = 600, NameLimit = 100, UnpackedLimit = 256 * 1024;
    /// <summary>What Windows opens for certain as a whole address.</summary>
    private const int BriefLimit = 2_000;

    // Plain Polish letters instead of \u escapes; the result is never put into a page as text.
    private static readonly JsonWriterOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <param name="brief">Only the end of the talk, in an address Windows can open directly.</param>
    internal static string Url(StudyLesson lesson, string language, bool brief = false)
    {
        string page = UiLanguage.Normalize(language) == UiLanguage.Polish ? "pl/" : "";
        string start = $"https://learn.kaption.one/{page}#study={lesson.Game}&minutes=20&topic=dialogue&pick=0&lines=";
        int limit = brief ? BriefLimit - start.Length : DataLimit;

        var lines = new List<StudyLine>(lesson.Lines.Count);
        bool missing = false;
        foreach (var line in lesson.Lines)
        {
            bool fits = line.En.Length <= TextLimit && line.Pl.Length <= TextLimit;
            // The lines on both sides of one that is left out are not neighbours.
            if (fits) lines.Add(missing ? line with { Marks = line.Marks | StudyMark.NewTalk } : line);
            missing = !fits;
        }

        string best = "";
        int low = 1, high = Math.Min(lines.Count, LineLimit);
        while (low <= high)
        {
            int count = (low + high) / 2;
            string data = Pack(lesson.Game, lines.GetRange(lines.Count - count, count));
            if (data != null && data.Length <= limit) (best, low) = (data, count + 1);
            else high = count - 1;
        }
        return start + best;
    }

    private static string Pack(string game, List<StudyLine> lines)
    {
        var names = lines.Select(l => l.Speaker).Where(n => n != null).Distinct().Take(NameLimit).ToList();
        var json = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(json, Json))
        {
            long start = lines[0].At, seconds = 0;
            writer.WriteStartObject();
            writer.WriteString("g", game);
            writer.WriteNumber("s", start);
            writer.WriteStartArray("w");
            foreach (string name in names) writer.WriteStringValue(name);
            writer.WriteEndArray();
            writer.WriteStartArray("l");
            foreach (var line in lines)
            {
                // The PC's clock can be set back in the middle of a game; time in the link only moves on.
                seconds = Math.Max(seconds, line.At - start);
                writer.WriteStartArray();
                writer.WriteNumberValue(names.IndexOf(line.Speaker));
                writer.WriteStringValue(line.En);
                writer.WriteStringValue(line.Pl);
                writer.WriteNumberValue((int)line.Marks);
                writer.WriteNumberValue(seconds);
                writer.WriteEndArray();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        if (json.WrittenCount > UnpackedLimit) return null;
        using var packed = new MemoryStream();
        using (var deflate = new DeflateStream(packed, CompressionLevel.SmallestSize, leaveOpen: true)) deflate.Write(json.WrittenSpan);
        return "1." + Base64Url.EncodeToString(packed.GetBuffer().AsSpan(0, (int)packed.Length));
    }
}
