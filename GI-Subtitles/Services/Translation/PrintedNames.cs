using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using GI_Subtitles.Services.Games;

namespace GI_Subtitles.Services.Translation;

/// <summary>
/// Silver Palace lets the player name both heroes and prints the names inside lines, where the pack holds placeholders.
/// Read them off the screen: from the hero's speaker label, else from the line itself. They live in memory only.
/// </summary>
public sealed class PrintedNames(IReadOnlyList<GamePrintedName> places)
{
    private const int MaxLength = 32;
    private readonly Hero[] _heroes = new Hero[places.Count]; // written by the reader's thread, whole records only

    // Sure once the labels of two lines agreed on the name. First: only the line that taught the name was seen so far.
    private sealed record Hero(string Known, bool Sure, string Last, string Line, bool First);

    public static PrintedNames For(string game) => new(GameRegistry.PrintedNames(game));

    /// <summary>The label as the pack spells it. A known name changes only when the labels of two lines agree.</summary>
    public string Speaker(string label, string line)
    {
        int bar = label?.LastIndexOf('|') ?? -1;
        if (bar <= 0) return label;
        for (int i = 0; i < places.Count; i++)
        {
            if (!label.AsSpan(bar + 1).Trim().Equals(places[i].Role, StringComparison.OrdinalIgnoreCase)) continue;
            string name = label[..bar].Trim();
            if (!IsName(name)) return label;
            _heroes[i] = Learn(_heroes[i], name, line ?? "");
            return places[i].Token + " | " + places[i].Role;
        }
        return label;
    }

    private static Hero Learn(Hero hero, string name, string line)
    {
        if (hero == null) return new Hero(name, false, name, line, true);
        // While a line is typed its label is read again and again. Those reads can correct the first one, but they prove nothing new.
        if (SameLine(line, hero.Line))
        {
            if (line.Length > hero.Line.Length) hero = hero with { Line = line };
            return hero.First ? hero with { Known = name == hero.Last ? name : hero.Known, Last = name } : hero;
        }
        bool agree = name == hero.Known || !hero.First && name == hero.Last;
        return agree ? new Hero(name, true, name, line, false) : hero with { Last = name, Line = line, First = false };
    }

    // The beginnings are the same but for one misread letter.
    private static bool SameLine(string a, string b)
    {
        int begin = Math.Min(8, Math.Min(a.Length, b.Length));
        return begin == 0 || OcrWeightedDistance.Calculate(a[..begin].ToLowerInvariant(), b[..begin].ToLowerInvariant(), 2f) <= 1f;
    }

    /// <summary>The names to look for in a read, with what the pack holds in their place.</summary>
    public IReadOnlyList<(string Name, string Token)> Pairs(string ownName, string ownToken)
    {
        var pairs = new List<(string, string)>(places.Count + 1);
        for (int i = 0; i < places.Count; i++)
            if (_heroes[i] is { } hero) pairs.Add((hero.Known, places[i].Token));
        if (!pairs.Exists(p => p.Item2 == ownToken)) pairs.Add((ownName, ownToken));
        return pairs;
    }

    public string Fill(string text, string key, string read)
    {
        if (string.IsNullOrEmpty(text)) return text;
        for (int i = 0; i < places.Count; i++)
            if (text.Contains(places[i].Token, StringComparison.Ordinal) && Name(i, key, read) is { } name)
                text = text.Replace(places[i].Token, name, StringComparison.Ordinal);
        return text;
    }

    /// <summary>The name is not typed yet or could not be read. Better no subtitle than one with a placeholder.</summary>
    public bool Lacks(string text, string key, string read)
    {
        for (int i = 0; i < places.Count; i++)
            if (text?.Contains(places[i].Token, StringComparison.Ordinal) == true && Name(i, key, read) == null) return true;
        return false;
    }

    /// <summary>The text for the screen: with the names in it, or nothing while one of them is missing.</summary>
    public string Shown(string text, string key, string read) => Lacks(text, key, read) ? "" : Fill(text, key, read);

    // The line in front of the player beats a name remembered from another save. A letter or two apart is a misread.
    private string Name(int i, string key, string read)
    {
        var hero = _heroes[i];
        string known = hero?.Known, seen = FromLine(key, places[i].Token, read, out bool complete);
        if (seen == null) return known;
        if (!complete) return known?.StartsWith(seen, StringComparison.OrdinalIgnoreCase) == true ? known : null;
        if (hero is not { Sure: true }) return seen;
        return OcrWeightedDistance.Calculate(seen, known, 3f) <= Math.Min(2f, known.Length / 3f) ? known : seen;
    }

    // At the end of a line the name may still be growing: it is complete once the mark behind it is there.
    private static string FromLine(string key, string token, string read, out bool complete)
    {
        complete = true;
        int at = key?.IndexOf(token, StringComparison.Ordinal) ?? -1;
        if (at < 0 || string.IsNullOrEmpty(read)) return null;
        var before = Words(key[..at]);
        var after = Words(key[(at + token.Length)..]);
        string pattern = (before.Length == 0 ? @"^\W*" : @"\b" + string.Join(@"\W+", before.TakeLast(2)) + @"\W+")
            + @"(?<name>[\p{L}\p{N}][\p{L}\p{N}_.'’ -]*?(?:\n\s*[\p{L}\p{N}][\p{L}\p{N}_.'’ -]*?)?)"
            + (after.Length == 0 ? @"(?<end>\W*)$" : @"\W+" + string.Join(@"\W+", after.Take(2)) + @"\b");
        var found = Regex.Match(read, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        string name = found.Success ? Regex.Replace(found.Groups["name"].Value.Trim(), @"\s+", " ") : null;
        if (after.Length == 0 && !string.IsNullOrWhiteSpace(key[(at + token.Length)..]))
            complete = !string.IsNullOrWhiteSpace(found.Groups["end"].Value);
        return IsName(name) ? name : null;
    }

    private static string[] Words(string text) =>
        Regex.Matches(text, @"[\p{L}\p{N}]+").Select(m => Regex.Escape(m.Value)).ToArray();

    private static bool IsName(string name) =>
        name is { Length: > 0 and <= MaxLength } && name.Any(char.IsLetterOrDigit) &&
        name.All(c => char.IsLetterOrDigit(c) || c is ' ' or '_' or '.' or '\'' or '’' or '-');
}
