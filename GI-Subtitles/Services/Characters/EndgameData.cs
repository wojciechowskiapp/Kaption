using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.Today;

namespace GI_Subtitles.Services.Characters
{
    internal sealed record EndgameText(string En, string Pl)
    {
        public string Pick(bool polish) => polish ? Pl : En;
        internal bool Valid => EndgameData.Text(En) && EndgameData.Text(Pl);
    }

    internal sealed record EndgameBoss(string Name, string[] Elements, string[] Healers, EndgameText[] Tips);

    internal sealed record EndgameMode(string Slug, string Name, string Season, long StartMs, long EndMs,
        bool EndDerived, int? Primogems, int? Teams, EndgameText Href, EndgameText[] Tips, EndgameBoss[] Bosses,
        string[] Elements, string[] Opening, string[] Guests, string[] Reactions)
    {
        // Source times refer to UTC+8. Shift both instants, then display the server's wall clock.
        public EndgamePeriod Period(int offsetHours)
        {
            DateTimeOffset Local(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms)
                .AddHours(8 - offsetHours).ToOffset(TimeSpan.FromHours(offsetHours));
            return new(Local(StartMs), Local(EndMs));
        }

        public bool HasRule(EndgameBoss boss) => Slug switch
        {
            "stygian-onslaught" => boss?.Elements.Length > 0 && Bosses.Contains(boss),
            "imaginarium-theater" => Elements.Length + Guests.Length + Opening.Length > 0,
            "spiral-abyss" => Reactions.Contains("Superconduct"),
            _ => false,
        };
    }

    internal enum SeasonPhase { Upcoming, Active, Ended }

    internal readonly record struct EndgamePeriod(DateTimeOffset Start, DateTimeOffset End)
    {
        public SeasonPhase At(DateTimeOffset now) =>
            now < Start ? SeasonPhase.Upcoming : now > End ? SeasonPhase.Ended : SeasonPhase.Active;
    }

    // One fixed public document. No account data, local IDs or roster go into the request.
    internal static class EndgameData
    {
        private const int MaxBytes = 256 * 1024;
        private sealed record Document(int Schema, EndgameMode[] Modes);
        private static readonly JsonSerializerOptions Options = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = 10, RespectRequiredConstructorParameters = true,
        };

        /// <summary>The game's feed (its manifest id) with guide links under its site hub; see GameRegistry.EndgameTeamsGame.</summary>
        internal static async Task<EndgameMode[]> FetchAsync(GameManifest game, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await FarmTodayData.Http.GetAsync(CharacterPageLink.Site + "/data/endgame/" + game.Id + ".json",
                HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxBytes) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            return await ReadAsync(stream, game.Site.Hub, timeout.Token).ConfigureAwait(false);
        }

        internal static async Task<EndgameMode[]> ReadAsync(Stream stream, string hub, CancellationToken token)
        {
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(chunk.AsMemory(), token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxBytes) return null;
                buffer.Write(chunk, 0, read);
            }
            return Parse(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), hub);
        }

        internal static EndgameMode[] Parse(ReadOnlySpan<byte> bytes, string hub)
        {
            if (bytes.Length > MaxBytes || !CharacterPageLink.IsValidSlug(hub)) return null;
            try
            {
                var doc = JsonSerializer.Deserialize<Document>(bytes, Options);
                if (doc is not { Schema: 1, Modes.Length: <= 3 } || !doc.Modes.All(m => Valid(m, hub)) ||
                    doc.Modes.Select(m => m.Slug).Distinct().Count() != doc.Modes.Length) return null;
                return doc.Modes;
            }
            catch (JsonException) { return null; }
        }

        internal static bool Text(string s) => !string.IsNullOrWhiteSpace(s) && s.Length <= 2000 &&
            !s.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'));

        private static bool Valid(EndgameMode m, string hub)
        {
            static bool Tips(EndgameText[] tips) => tips is { Length: <= 40 } && tips.All(t => t?.Valid == true);
            static bool Characters(string[] ids) => ids is { Length: <= 128 } &&
                ids.All(s => s is { Length: <= 120 } && CharacterPageLink.IsValidSlug(s) && !s.Any(char.IsControl));
            static bool Elements(string[] elements) => elements is { Length: <= 7 } &&
                elements.All(e => e is "cryo" or "electro" or "geo" or "anemo" or "pyro" or "dendro" or "hydro");

            if (m?.Slug is not ("stygian-onslaught" or "imaginarium-theater" or "spiral-abyss")) return false;
            string path = "/endgame/" + hub + "/" + m.Slug + "/";
            return Text(m.Name) && Text(m.Season) && m.Href?.En == path && m.Href.Pl == "/pl" + path &&
                m.StartMs > 0 && m.EndMs > m.StartMs && m.EndMs < 253402214400000L &&
                m.Primogems is not < 0 && m.Teams is not <= 0 && Tips(m.Tips) &&
                Elements(m.Elements) && Characters(m.Opening) && Characters(m.Guests) &&
                m.Reactions is { Length: <= 1 } && m.Reactions.All(r => r == "Superconduct") &&
                m.Bosses is { Length: <= 12 } && m.Bosses.All(b => b != null && Text(b.Name) &&
                    Elements(b.Elements) && Characters(b.Healers) && Tips(b.Tips));
        }
    }
}
