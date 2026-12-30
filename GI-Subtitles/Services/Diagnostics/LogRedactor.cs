// Scrub every diagnostic artifact, including free text. DialogueRecords handles separate consent for dialogue.
// Windows paths can expose real names and session tokens can grant account access.

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace GI_Subtitles.Services.Diagnostics
{
    // Match tools/fixtures/observability/redaction-cases.json except
    // for IP addresses, which resemble versions.
    public static partial class LogRedactor
    {
        public const string RedactedToken = "[REDACTED_TOKEN]";
        public const string RedactedValue = "[REDACTED]";
        private const string UserMarker = "<user>";

        private const RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        // Bound regex time in milliseconds because log content is uncontrolled.
        private const int MatchTimeout = 250;

        // Catch JWTs in prose before key/value matching.
        // Even short or truncated tokens may expose credentials.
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

        // Preserve JSON punctuation while masking secrets and identifying game UIDs, including escaped fields.
        // Match short keys like sig and session exactly to avoid unrelated words.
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

        // Apostrophes can belong to a name. When unsure, redact the entire
        // name even if that removes an extra word.
        private const string ClosingQuote = @"(?<=(?:^|[\s(\[=:>""])'(?:[^']|'(?=\w))*)'(?=[\s.,;:)\]]|$)(?![^']*[^\s(\[']'(?:[\s.,;:)\]]|$))";

        // Check for an apostrophe before scanning back to the start of the line.
        private const string ApostropheInName = "(?=')(?!" + ClosingQuote + ")'";

        // Profile paths may use shares or escaped separators.
        // Names can include spaces, dots and apostrophes.
        [GeneratedRegex(@"([\\/]+(?:Users|home|Documents and Settings)[\\/]+)"
            + @"(?:(?:[^\\/\r\n"":*?<>|']|" + ApostropheInName + @")+(?=[\\/])|(?:[^\\/\r\n""':;,)]|" + ApostropheInName + @")+)", Opts, MatchTimeout)]
        private static partial Regex UserPathPattern();

        // Keep the filename only. Redaction markers can already replace
        // parts of a path, including its host or drive.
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

        public static string Scrub(string text) => EachLine(text, line => ScrubUserPaths(ScrubSecrets(line)));

        // Crash reports leave without manual review. Remove known names
        // before guessing path boundaries, then strip directories.
        public static string ScrubForReport(string text) =>
            EachLine(text, line => FolderPattern().Replace(ScrubUserPaths(OwnNames.Replace(ScrubSecrets(line), UserMarker)), ""));

        // Process one line at a time to avoid regex stack overflow on multi-megabyte logs.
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

        // The initial and OAuth domain help support distinguish accounts
        // without revealing full addresses.
        private static string MaskEmail(string localPart, string domain)
        {
            if (string.IsNullOrEmpty(localPart)) return "***@" + domain;
            string head = localPart.Substring(0, 1);
            return head + "***@" + domain;
        }

        // Send only a prefix for correlation. The full machine fingerprint
        // contributes to dictionary encryption keys.
        public static string ShortId(string id, int length = 8)
        {
            if (string.IsNullOrWhiteSpace(id)) return "(none)";
            id = id.Trim();
            return id.Length <= length ? id : id.Substring(0, length) + "…";
        }
    }
}
