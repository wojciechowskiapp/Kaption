using System;
using GI_Subtitles.Services.Rendering;

namespace GI_Subtitles.Services.Translation;

// Count each spoken line once regardless of what the panel displays.
internal sealed class LineCounter
{
    private string _key;
    private bool _guess;
    // Measure the typed prefix in normalized matcher characters.
    private int _typed;
    private DateTime _seen;

    // A completed line may match another key with the same prefix.
    // Count it once, allowing a preceding speaker name.
    internal bool IsNew(in ComposedSubtitle line, bool partial, string read, bool english, DateTime now)
    {
        if (!line.Records) return false;
        bool lately = (now - _seen).TotalSeconds < SubtitleOverlayDefaults.RecentRestoreSeconds;
        bool other = line.Key != _key;
        bool isNew = !lately || other && !(_guess && Completes(line.Key, english));
        _guess = partial && (isNew || _guess);
        if (_guess) _typed = TypedLength(line.Key, read, english);
        _key = line.Key;
        _seen = now;
        return isNew;
    }

    // A partially drawn final letter can mislead OCR.
    private bool Completes(string key, bool english) =>
        OptimizedMatcher.NormalizeInput(key, english).AsSpan()
            .CommonPrefixLength(OptimizedMatcher.NormalizeInput(_key, english)) >= _typed - 1;

    private static int TypedLength(string key, string read, bool english)
    {
        var typed = OptimizedMatcher.NormalizeInput(read, english).AsSpan();
        var start = OptimizedMatcher.NormalizeInput(key, english).AsSpan();
        int length = Math.Min(typed.Length, start.Length);
        while (length > 0 && !typed.EndsWith(start[..length])) length--;
        return length;
    }
}
