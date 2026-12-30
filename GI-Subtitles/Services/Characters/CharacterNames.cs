using System;

namespace GI_Subtitles.Services.Characters;

// Keep English names because packs can translate proper names literally, such as Razor to Brzytwa.
// Only the protagonist's title gets a Polish gloss.
public static class CharacterNames
{
    private static readonly string[] GlossedTitles = ["Traveler", "Trailblazer"];

    public static string Gloss(string englishName, Func<string, string> exact)
    {
        if (string.IsNullOrWhiteSpace(englishName) || exact is null) return "";
        int paren = englishName.IndexOf(" (", StringComparison.Ordinal);
        string title = (paren > 0 ? englishName[..paren] : englishName).Trim();
        if (Array.FindIndex(GlossedTitles, t => string.Equals(t, title, StringComparison.OrdinalIgnoreCase)) < 0) return "";

        string local = exact(title);
        return string.IsNullOrWhiteSpace(local) || string.Equals(local.Trim(), title, StringComparison.OrdinalIgnoreCase)
            ? ""
            : local.Trim();
    }
}
