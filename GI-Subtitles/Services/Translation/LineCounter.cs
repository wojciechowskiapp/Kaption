using System;
using GI_Subtitles.Services.Rendering;

namespace GI_Subtitles.Services.Translation;

/// <summary>
/// Counts the lines the game said, for "Tłumaczę · 37 linii" and the "fix this line" tip: each matched line once,
/// whatever the panel shows of it.
/// </summary>
internal sealed class LineCounter
{
    private string _key;
    private bool _guess;
    /// <summary>How much of a half-typed line was on screen, in the matcher's letters.</summary>
    private int _typed;
    private DateTime _seen;

    /// <summary>Asked on every tick; true on the first one that has this line.</summary>
    /// <param name="partial">Still being typed: the full line can turn out to be another key with the same start, and is the same line.</param>
    /// <param name="read">The text read from the game. A half-typed line is its end; a name can stand before it.</param>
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

    /// <summary>The key begins with what was typed. The last letter may differ: half drawn, it is what misled the guess.</summary>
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
