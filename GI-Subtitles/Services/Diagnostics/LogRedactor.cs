// ─────────────────────────────────────────────────────────────────────────────
//  LogRedactor.cs
//  ---------------------------------------------------------------------------
//  Single chokepoint for stripping personal data and secrets out of anything
//  a user sends us: the diagnostic bundle and, for those who agreed, crash
//  reports.
//
//  Redaction spread across several call sites drifts, and the drift is only
//  ever discovered after something has already leaked, so every artifact — log
//  files, config dumps, environment reports, the free-text note — goes through
//  Scrub(), and every text of a crash report through ScrubForReport(), which
//  adds what only a report nobody reads before it leaves needs.
//
//  What gets removed, and why:
//    - Windows usernames. `C:\Users\<name>\` appears in most log lines and is
//      very often the person's real name.
//    - Bearer/session tokens. A device session JWT is a live credential; one
//      pasted into a Discord thread is an account takeover.
//    - Secret-shaped config values (tokens, keys, DSNs, passwords), and the
//      game UIDs the build card remembers (BuildCard.Uid.*), which name a player.
//    - Email local parts. The domain is kept because it identifies the OAuth
//      provider and is genuinely useful for triage; the local part is not.
//
//  What is deliberately NOT removed here: game dialogue (the bundle leaves it
//  out itself, DialogueRecords, unless the player adds it), file paths below the user
//  directory (a crash report keeps only the file's name), versions, hardware
//  details. Those are the diagnostic payload.
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace GI_Subtitles.Services.Diagnostics
{
    /// <summary>
    /// Removes personal data and credentials from text destined for a
    /// diagnostic bundle or a crash report. Pure functions, safe to call from
    /// any thread. What the services' shared table hides
    /// (tools/fixtures/observability/redaction-cases.json) is hidden here too;
    /// IP addresses are the exception, they read like version numbers.
    /// </summary>
    public static partial class LogRedactor
    {
        public const string RedactedToken = "[REDACTED_TOKEN]";
        public const string RedactedValue = "[REDACTED]";
        private const string UserMarker = "<user>";

        private const RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        /// <summary>
        /// Backstop (ms) against a pathological line. Redaction runs over whatever
        /// a user's log happens to contain, which is not a controlled input.
        /// </summary>
        private const int MatchTimeout = 250;

        // Three base64url segments — the shape of a JWT. Matched before the
        // generic key/value rule so tokens are caught even in prose log lines
        // ("refreshing session eyJhbGci...").
        //
        // The trailing segments are deliberately allowed to be short. Real
        // signatures are long, but an unsigned or truncated token is still a
        // credential-shaped string, and the cost of the two error directions is
        // wildly asymmetric: a false positive redacts a harmless string, a false
        // negative publishes a live session token. The `eyJ` anchor (base64 for
        // `{"`) is a strong enough signal to carry the looser tail.
        [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]{2,}\.[A-Za-z0-9_-]{2,}", Opts, MatchTimeout)]
        private static partial Regex JwtPattern();

        [GeneratedRegex(@"(https?://(?:[a-z0-9-]+\.)?discord(?:app)?\.com/api/webhooks/)[^\s""'<>\\]+", Opts, MatchTimeout)]
        private static partial Regex WebhookPattern();

        // The header's whole value: "Bearer <token>" is two words, and other schemes have more.
        [GeneratedRegex(@"(?<key>authorization\\*[""']?\s*[:=]\s*)(?:(?<q>\\*[""'])(?:(?!\k<q>).)*(?:\k<q>)?|[^\r\n]+)", Opts, MatchTimeout)]
        private static partial Regex AuthorizationPattern();

        // A scheme with a credential and no header name. Case matters: "basic information" is prose.
        [GeneratedRegex(@"\b([Bb]earer|BEARER|Bot|Basic)\s+[A-Za-z0-9._~+/=-]{16,}", RegexOptions.CultureInvariant, MatchTimeout)]
        private static partial Regex SchemePattern();

        // JSON or key=value pairs whose NAME suggests a secret. Captures the
        // key and the punctuation so we can rebuild the line with the value
        // replaced, keeping the file parseable. "buildcard.uid" is the build
        // card's remembered game UIDs (BuildCard.Uid.Genshin and so on), and
        // "showcaseuid" the farm card's (ShowcaseUid_Genshin): not secrets, but
        // they identify a player, so the value goes as well. The second group of
        // names must end there: "sig" and "session" are also inside design,
        // signal and sessions. Quotes may be escaped (JSON inside a string).
        [GeneratedRegex(@"(?<![\w.-])(?<key>(?:[\w.-]*(?:token|secret|password|passwd|api[_-]?key|dsn|cookie|auth|credential|fingerprint|buildcard\.uid|showcaseuid)[\w.-]*"
            + @"|[\w.-]*(?:signature|sig|session|code_verifier)(?:[_-][\w-]*)?)\\*[""']?\s*[:=]\s*)"
            + @"(?:\[REDACTED(?:_TOKEN)?\]|(?<q>\\*[""'])(?:(?!\k<q>)(?:\\.|.))*(?:\k<q>)?|[^\s,;&}\]]+)", Opts, MatchTimeout)]
        private static partial Regex SecretAssignment();

        // OAuth's code and state, only as query names: elsewhere they are ordinary words. "\u0026" is JSON's "&".
        [GeneratedRegex(@"(?<=(?:[?&#]|\\u0026)(?:code|state)=)[^&\s""'<>\\]+", Opts, MatchTimeout)]
        private static partial Regex QueryPattern();

        // No word boundaries: a Polish letter right beside an address is no boundary.
        [GeneratedRegex(@"(?<![A-Za-z0-9._%+-])([A-Za-z0-9._%+-]+)@([A-Za-z0-9.-]+\.[A-Za-z]{2,})", Opts, MatchTimeout)]
        private static partial Regex EmailPattern();

        // An apostrophe that closes the quote a path was opened with, not one inside a name ("Jan O'Neil", "James' games"):
        // the quote was opened before it, a space, punctuation or nothing follows, and no other closing quote comes later.
        // In doubt it counts as part of the name: better to lose a word of the message than to leave half a name.
        private const string ClosingQuote = @"(?<=(?:^|[\s(\[=:>""])'(?:[^']|'(?=\w))*)'(?=[\s.,;:)\]]|$)(?![^']*[^\s(\[']'(?:[\s.,;:)\]]|$))";

        // Looks for the apostrophe first: the check above reads the line back to its start, too slow to run at every character.
        private const string ApostropheInName = "(?=')(?!" + ClosingQuote + ")'";

        // The folder under Users on any drive or share, with either slash, single
        // or doubled (JSON). A name may hold spaces, dots and apostrophes, so with
        // a slash after it everything up to that slash is the name.
        [GeneratedRegex(@"([\\/]+(?:Users|home|Documents and Settings)[\\/]+)"
            + @"(?:(?:[^\\/\r\n"":*?<>|']|" + ApostropheInName + @")+(?=[\\/])|(?:[^\\/\r\n""':;,)]|" + ApostropheInName + @")+)", Opts, MatchTimeout)]
        private static partial Regex UserPathPattern();

        // The folders of an absolute path, file name excluded. A folder name may
        // hold spaces; an extension with a space or quote after it ends the path.
        // The PC's or player's name may already be a marker anywhere in it, the
        // network host and the drive letter included.
        [GeneratedRegex(@"(?<![a-z0-9])(?:file:/*)?(?:\\\\[?.]\\)?(?:(?:[a-z]|<user>):|\\\\(?:<user>|[^\\/:*?""<>|\s])+)"
            + @"(?:[\\/]+(?:<user>|[^\\/:*?""<>|\r\n.']|" + ApostropheInName + @"|\.(?!\w{1,8}[\s',;)]))+)*[\\/]+(?=[^\\/""'\s])", Opts, MatchTimeout)]
        private static partial Regex FolderPattern();

        // The account name, its profile folder (they can differ) and the PC's name, as whole words.
        private static readonly Regex OwnNames = new(
            @"(?<![\p{L}\p{N}<])(?:" + string.Join("|", new[]
                {
                    Environment.UserName,
                    Path.GetFileName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
                    Environment.MachineName,
                }.Where(n => !string.IsNullOrWhiteSpace(n)).OrderByDescending(n => n.Length).Select(Regex.Escape)) + @")(?![\p{L}\p{N}])",
            Opts, TimeSpan.FromMilliseconds(MatchTimeout));

        /// <summary>
        /// Applies every redaction rule. Null-safe; returns null for null input
        /// so callers can pass optional fields straight through.
        /// </summary>
        public static string Scrub(string text) => EachLine(text, line => ScrubUserPaths(ScrubSecrets(line)));

        /// <summary>
        /// For a crash report, which leaves the PC without anyone reading it first: also takes the player's own names
        /// out wherever they stand, and leaves only the file name of a path. The known names go before the path rules,
        /// which have to guess where a name ends.
        /// </summary>
        public static string ScrubForReport(string text) =>
            EachLine(text, line => FolderPattern().Replace(ScrubUserPaths(OwnNames.Replace(ScrubSecrets(line), UserMarker)), ""));

        /// <summary>
        /// Works a line at a time. Running the patterns over a whole file as one
        /// string overflows the regex engine's stack on multi-megabyte input —
        /// and screenshot_log.txt has no size cap, so that input is reachable.
        /// </summary>
        private static string EachLine(string text, Func<string, string> scrub)
        {
            if (string.IsNullOrEmpty(text)) return text;

            var sb = new StringBuilder(text.Length);
            int start = 0;
            while (start <= text.Length)
            {
                int end = text.IndexOf('\n', start);
                bool last = end < 0;
                int lineEnd = last ? text.Length : end;

                if (lineEnd > start)
                {
                    try { sb.Append(scrub(text.Substring(start, lineEnd - start))); }
                    catch (RegexMatchTimeoutException) { sb.Append("[REDACTION_TIMED_OUT]"); } // never a line we could not fully check
                }
                if (last) break;

                sb.Append('\n');
                start = end + 1;
            }
            return sb.ToString();
        }

        private static string ScrubSecrets(string line)
        {
            line = JwtPattern().Replace(line, RedactedToken);
            line = WebhookPattern().Replace(line, "$1" + RedactedValue);
            line = AuthorizationPattern().Replace(line, "${key}${q}" + RedactedValue + "${q}");
            line = SchemePattern().Replace(line, "$1 " + RedactedValue);
            line = SecretAssignment().Replace(line, "${key}${q}" + RedactedValue + "${q}");
            line = QueryPattern().Replace(line, RedactedValue);
            return EmailPattern().Replace(line, m => MaskEmail(m.Groups[1].Value, m.Groups[2].Value));
        }

        private static string ScrubUserPaths(string line) => UserPathPattern().Replace(line, "$1" + UserMarker);

        /// <summary>
        /// Keeps the first character and the domain: <c>player@example.com</c>
        /// becomes <c>p***@example.com</c>. Enough to tell two accounts apart in
        /// a support thread without publishing the address.
        /// </summary>
        private static string MaskEmail(string localPart, string domain)
        {
            if (string.IsNullOrEmpty(localPart)) return "***@" + domain;
            string head = localPart.Substring(0, 1);
            return head + "***@" + domain;
        }

        /// <summary>
        /// Shortens an identifier to a correlatable prefix. Used for machine
        /// fingerprints, which are a key-derivation input for the encrypted
        /// dictionary files and must never be sent in full — a prefix is still
        /// enough to tell whether two bundles came from the same machine.
        /// </summary>
        public static string ShortId(string id, int length = 8)
        {
            if (string.IsNullOrWhiteSpace(id)) return "(none)";
            id = id.Trim();
            return id.Length <= length ? id : id.Substring(0, length) + "…";
        }
    }
}
