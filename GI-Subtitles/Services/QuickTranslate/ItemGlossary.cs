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

// Shared executables can host several games.
// These item glossaries support manual lookup only, without dialogue capture.
internal sealed partial class ItemGlossary
{
    internal sealed record Data(Dictionary<string, string> Games, string[] ProcessNames, Dictionary<string, string> Terms);

    private const string Resources = "Kaption.QuickTranslate.";
    private const string DescriptionFiles = Resources + "TextMap.";
    private static readonly Lazy<List<ItemGlossary>> All = new(Load);
    private readonly GameRegionProfile _profile;
    private readonly Dictionary<string, string> _terms;
    private readonly Lazy<ItemDescriptions> _descriptions;
    public string GameId => _profile.GameId;
    public string Name => _profile.DisplayName;

    private ItemGlossary(string id, string name, string[] processes, Dictionary<string, string> terms)
    {
        _profile = new GameRegionProfile
        {
            GameId = id, DisplayName = name, ProcessNames = processes, WindowTitles = [name], RequiresWindowTitle = true,
        };
        _terms = terms;
        _descriptions = new(() => LoadDescriptions(id));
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
        foreach (var name in assembly.GetManifestResourceNames().Where(n =>
            n.StartsWith(Resources, StringComparison.Ordinal) && !n.StartsWith(DescriptionFiles, StringComparison.Ordinal)))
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

    // A game may add whole descriptions, such as skill gems, in TextMap.<game id>.json.
    // The public source copy leaves these files out, so a build can lack them.
    private static ItemDescriptions LoadDescriptions(string gameId)
    {
        try
        {
            using var stream = typeof(ItemGlossary).Assembly.GetManifestResourceStream($"{DescriptionFiles}{gameId}.json");
            return ItemDescriptions.Load(stream);
        }
        catch (JsonException ex)
        {
            Logger.Log.Error($"Item descriptions for {gameId} skipped: {ex.Message}");
            return new();
        }
    }

    // Keep wrapped conditions with their modifiers so a missed match
    // cannot turn a conditional bonus into a guarantee.
    internal IReadOnlyList<QuickTranslateSegment> Translate(IReadOnlyList<string> lines) => Translate(lines, _descriptions.Value);

    internal IReadOnlyList<QuickTranslateSegment> Translate(IReadOnlyList<string> lines, ItemDescriptions descriptions)
    {
        var rows = new List<string>();
        int size = 0;
        foreach (string line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (rows.Count >= QuickTranslateSegmenter.MaxLines || (size += line.Length) > QuickTranslateSegmenter.MaxChars)
                return [];
            // The dialogue segmenter discards punctuation-only rows. Keep a detached sign with its value.
            // A modifier never starts with a small letter, so such a row belongs to the one above it.
            // A description can open with the same words ("While active, ...") and then it is a row of its own.
            if (rows.Count > 0 && (rows[^1].Trim() is "-" or "−" or "–" or "—" or "+" ||
                char.IsLower(line.TrimStart()[0]) ||
                Continuation().IsMatch(line.TrimStart()) && !descriptions.Opens(line)))
                rows[^1] += "\n" + line;
            else
                rows.Add(line);
        }
        return QuickTranslateSegmenter.Segment(rows, source => Probe(source, descriptions));
    }

    private MatchProbe Probe(string source, ItemDescriptions descriptions)
    {
        // Replace numbers before removing spaces so "1 5" cannot become "15".
        // Only exact templates can use screen values. Never infer a sign, unit or condition.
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
            var (description, opens) = descriptions.Find(source);
            return new MatchProbe(description, description == null ? null : source, incomplete || opens);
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

    [GeneratedRegex(@"^(?:taken|received|reflected|recharge|recovery|regeneration|reservation|rating|over|as|if|while|when|per|for|to|with|against|during|on|after|unless|from|in|and|or|by|without|until|at|every)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Continuation();
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ItemGlossary.Data))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class ItemGlossaryJsonContext : JsonSerializerContext { }
