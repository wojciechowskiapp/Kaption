using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Detection;

namespace GI_Subtitles.Services.QuickTranslate;

/// <summary>
/// A manual lookup only. These games share item terminology but have no dialogue pack, capture
/// schedule or predefined screen region. The same executable can host more than one game.
/// </summary>
internal sealed partial class ItemGlossary
{
    internal sealed record Data(Dictionary<string, string> Games, string[] ProcessNames, Dictionary<string, string> Terms);

    private static readonly Lazy<List<ItemGlossary>> All = new(Load);
    private readonly GameRegionProfile _profile;
    private readonly Dictionary<string, string> _terms;
    public string GameId => _profile.GameId;
    public string Name => _profile.DisplayName;

    private ItemGlossary(string id, string name, string[] processes, Dictionary<string, string> terms)
    {
        _profile = new GameRegionProfile
        {
            GameId = id, DisplayName = name, ProcessNames = processes, WindowTitles = [name], RequiresWindowTitle = true,
        };
        _terms = terms;
    }

    internal static bool KnowsProcess(string processName) =>
        All.Value.Exists(item => GameProcessMatch.NameMatches(item._profile, processName));

    internal static ItemGlossary ForWindow(string processName, string title) =>
        All.Value.Find(item => GameProcessMatch.NameMatches(item._profile, processName) &&
            string.Equals(item.Name, title?.Trim(), StringComparison.OrdinalIgnoreCase));

    private static List<ItemGlossary> Load()
    {
        var result = new List<ItemGlossary>();
        var assembly = typeof(ItemGlossary).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("Kaption.QuickTranslate.", StringComparison.Ordinal)))
        {
            try
            {
                using var stream = assembly.GetManifestResourceStream(name);
                var data = JsonSerializer.Deserialize(stream, ItemGlossaryJsonContext.Default.Data);
                if (data is not { Games.Count: > 0, ProcessNames.Length: > 0, Terms.Count: > 0 })
                    throw new JsonException("Missing games, processes or terms.");
                var terms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, value) in data.Terms)
                {
                    if (string.IsNullOrWhiteSpace(value) || key.Count(c => c == '#') != value.Count(c => c == '#'))
                        throw new JsonException("Item translation has missing or extra numbers.");
                    terms.Add(Compact(key), value);
                }
                foreach (var (id, title) in data.Games)
                    result.Add(new(id, title, data.ProcessNames, terms));
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                Logger.Log.Error($"Item glossary {name} skipped: {ex.Message}");
            }
        }
        return result;
    }

    // Keep a wrapped condition with its modifier. A failed match must never turn a conditional
    // bonus into an unconditional one. The normal segmenter still groups unknown lines for display.
    internal IReadOnlyList<QuickTranslateSegment> Translate(IReadOnlyList<string> lines)
    {
        var rows = new List<string>();
        int size = 0;
        foreach (string line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (rows.Count >= QuickTranslateSegmenter.MaxLines || (size += line.Length) > QuickTranslateSegmenter.MaxChars)
                return [];
            // The dialogue segmenter discards punctuation-only rows. Keep a detached sign with its value.
            if (rows.Count > 0 && (rows[^1].Trim() is "-" or "−" or "–" or "—" or "+" || Continuation().IsMatch(line.TrimStart())))
                rows[^1] += "\n" + line;
            else
                rows.Add(line);
        }
        return QuickTranslateSegmenter.Segment(rows, Probe);
    }

    private MatchProbe Probe(string source)
    {
        // Replace numbers before removing OCR spacing, so "1 5" cannot become "15". Never guess a
        // missing sign, unit or condition. Only exact templates can use a number read from the screen.
        if (source.Contains('#')) return default;
        var values = new Queue<string>();
        string key = Number().Replace(source, match =>
        {
            values.Enqueue(match.Value);
            return "#";
        });
        key = Compact(key);
        if (!_terms.TryGetValue(key, out string template))
        {
            // A long modifier can wrap before its damage type. Ask the same segmenter for the next row.
            bool incomplete = _terms.Keys.Any(term => term.StartsWith(key, StringComparison.OrdinalIgnoreCase));
            return new MatchProbe(null, null, incomplete);
        }
        var translated = new StringBuilder(template.Length);
        foreach (char c in template)
            if (c == '#') translated.Append(values.Dequeue());
            else translated.Append(c);
        return new MatchProbe(translated.ToString(), source, false);
    }

    private static string Compact(string key) => string.Concat(key.Where(c => !char.IsWhiteSpace(c)));

    [GeneratedRegex(@"[0-9]+(?:[.,][0-9]+)?")]
    private static partial Regex Number();

    [GeneratedRegex(@"^(?:taken|received|reflected|recharge|recovery|regeneration|as|if|while|when|per|for|to|with|against|during|on|after|unless|from|in|and|or|by|without|until|at|every)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Continuation();
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ItemGlossary.Data))]
internal sealed partial class ItemGlossaryJsonContext : JsonSerializerContext { }
