using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace GI_Subtitles.Services.Characters;

/// <summary>
/// The character whose name is on screen, when the game's character data is already loaded and has them. Never loads
/// anything itself; looking a name up is a dictionary hit.
/// </summary>
public static class SpeakerCharacter
{
    private static readonly ConditionalWeakTable<CharacterCatalog, Dictionary<string, CharacterRecord>> Names = new();

    /// <returns>The character and the catalog's wire id of the game; both null when the speaker is nobody it knows.</returns>
    public static (CharacterRecord Character, string Game) Find(string gameTag, string speaker)
    {
        if (string.IsNullOrWhiteSpace(gameTag) || string.IsNullOrWhiteSpace(speaker)) return default;
        if (CharacterCatalogService.StateOf(gameTag) != CatalogLoadState.Loaded) return default;
        var task = CharacterCatalogService.GetAsync(gameTag);
        if (!task.IsCompletedSuccessfully || task.Result is not { IsEmpty: false } catalog) return default;
        return Names.GetValue(catalog, Index).TryGetValue(Normalize(speaker), out var known) ? (known, catalog.Game) : default;
    }

    /// <summary>"Traveler (Hydro)" and "  Chiori " both reduce to the bare name.</summary>
    private static string Normalize(string name)
    {
        string n = name.Trim();
        int paren = n.IndexOf(" (", StringComparison.Ordinal);
        if (paren > 0) n = n[..paren];
        return n.Trim().ToLowerInvariant();
    }

    private static Dictionary<string, CharacterRecord> Index(CharacterCatalog catalog)
    {
        var map = new Dictionary<string, CharacterRecord>(StringComparer.Ordinal);
        foreach (var c in catalog.Characters)
            if (!string.IsNullOrWhiteSpace(c?.Name)) map.TryAdd(Normalize(c.Name), c);
        return map;
    }
}
