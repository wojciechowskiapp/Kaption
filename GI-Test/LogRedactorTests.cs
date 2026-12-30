// Support bundles and crash reports need useful diagnostics without credentials or personal details.

using System;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using GI_Subtitles.Services.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class LogRedactorTests
    {
        [TestMethod]
        public void Scrub_JwtInProse_IsReplaced()
        {
            const string jwt = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dBjftJeZ4CVPmB92K27uhbUJU1p1r_wW1gFWFOEjXk";
            string result = LogRedactor.Scrub($"refreshing session with {jwt} now");

            StringAssert.Contains(result, LogRedactor.RedactedToken);
            Assert.IsFalse(result.Contains("eyJhbGci"), "The token body survived redaction.");
        }

        [TestMethod]
        public void Scrub_JwtWithShortSignature_IsStillReplaced()
        {
            // Unsigned and truncated tokens can have short segments and still expose credentials.
            string result = LogRedactor.Scrub("token eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJhIn0.c2ln here");

            Assert.IsFalse(result.Contains("eyJhbGci"), $"Short-signature token survived: {result}");
        }

        [TestMethod]
        public void Scrub_JwtInJsonValue_IsReplaced()
        {
            string result = LogRedactor.Scrub(
                "\"device_session_jwt\": \"eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJhYmMifQ.c2lnbmF0dXJlLWhlcmU\"");

            Assert.IsFalse(result.Contains("eyJhbGci"));
        }

        [TestMethod]
        [DataRow("\"SentryDsn\": \"https://abc123@app.glitchtip.com/22273\"", "abc123")]
        [DataRow("\"SentryDsn\": \"https://def456@o1.ingest.de.sentry.io/42\"", "def456")]
        [DataRow("\"ApiToken\": \"tok_live_9f8e7d6c\"", "tok_live_9f8e7d6c")]
        [DataRow("\"password\": \"hunter2\"", "hunter2")]
        [DataRow("api_key=sk-abcdef123456", "sk-abcdef123456")]
        [DataRow("\"machine_fingerprint\": \"a1b2c3d4e5f6\"", "a1b2c3d4e5f6")]
        [DataRow("  \"BuildCard.Uid.Genshin\": \"735366201\",", "735366201")]
        [DataRow("\"BuildCard.Uid.ZZZ\":\"1300025292\"", "1300025292")]
        [DataRow("  \"ShowcaseUid_Genshin\": \"735366201\",", "735366201")]
        [DataRow("sent {\\\"access_token\\\":\\\"tok 9f8e7d6c\\\"}", "9f8e7d6c")] // JSON inside a string
        [DataRow("GET https://example.com/back?state=x1&code=4_0AfJoh", "4_0AfJoh")]
        public void Scrub_SecretShapedAssignments_LoseTheirValue(string input, string secret)
        {
            string result = LogRedactor.Scrub(input);

            Assert.IsFalse(result.Contains(secret), $"Secret survived redaction: {result}");
            StringAssert.Contains(result, LogRedactor.RedactedValue);
        }

        // Use the same secret fixtures as the services.
        [TestMethod]
        public void Scrub_HidesWhatTheServicesSharedTableHides()
        {
            using var table = JsonDocument.Parse(SharedFixture.Read("tools/fixtures/observability/redaction-cases.json", "redaction-cases.json"));
            int secrets = 0;
            foreach (var c in table.RootElement.EnumerateArray())
            {
                // Markers identify sensitive fields. The desktop redactor excludes [ip].
                string input = c.GetProperty("in").GetString();
                string shape = string.Join("(.+)", Regex.Split(c.GetProperty("out").GetString(), @"(?:Bearer )?\[(?:redacted|jwt|webhook|email)\]").Select(Regex.Escape));
                string result = LogRedactor.Scrub(input);
                foreach (Group g in Regex.Match(input, "^" + shape + "$").Groups.Cast<Group>().Skip(1))
                {
                    string secret = g.Value.Split(' ')[^1]; // after "Bearer"
                    if (secret.Length < 4) continue; // "v" is in every line
                    secrets++;
                    Assert.IsFalse(result.Contains(secret), $"{c.GetProperty("name").GetString()}: {result}");
                }
            }
            Assert.IsTrue(secrets >= 20, $"only {secrets} secrets of the table were checked");
        }

        [TestMethod]
        public void Scrub_BuildCardLines_AndBuildWords_AreUntouched()
        {
            // Redact only the saved UID value so unrelated build settings remain useful.
            foreach (string line in new[]
            {
                "Build card opened for Genshin with the UID read from the screen.",
                "Build card UID read for StarRail: NotFound in 41 ms.",
                "BuildVersion=2.5.1",
                "\"BuildCard.Seen\": true",
            })
                Assert.AreEqual(line, LogRedactor.Scrub(line));
        }

        [TestMethod]
        public void Scrub_SecretRedaction_KeepsTheKeyVisible()
        {
            // The DSN key tells support whether reporting was configured. Only its value is sensitive.
            string result = LogRedactor.Scrub("\"SentryDsn\": \"https://abc@example.com/1\"");

            StringAssert.Contains(result, "SentryDsn");
        }

        [TestMethod]
        public void Scrub_Email_KeepsDomainMasksLocalPart()
        {
            string result = LogRedactor.Scrub("signed in as player.one@example.com");

            Assert.IsFalse(result.Contains("player.one"));
            // The domain identifies the OAuth provider, which is worth keeping.
            StringAssert.Contains(result, "@example.com");
            StringAssert.Contains(result, "p***@example.com");
        }

        [TestMethod]
        [DataRow(@"C:\Users\player\AppData\Roaming\Kaption\app.log", "player")]
        [DataRow(@"D:\Users\Jan Kowalski\Desktop\thing.txt", "Kowalski")]
        [DataRow(@"\\fileserver\Users\akowalska\share", "akowalska")]
        [DataRow(@"{""path"":""C:\\Users\\Jan Kowalski\\AppData\\x.json""}", "Kowalski")]
        [DataRow("file:///C:/Users/player/AppData/x.json", "player")]
        [DataRow(@"'C:\Users\Jan O'Neil\x.json' is denied", "Neil")]
        [DataRow(@"Could not find a part of the path 'C:\Users\Jan O'Neil'.", "Neil")]
        [DataRow(@"C:\Users\Anna' Nowak\x.json failed, retry 1/3", "Nowak")]
        [DataRow(@"Access to the path 'C:\Users\Anna' Nowak\x.json' is denied. Retry 1/3", "Nowak")]
        public void Scrub_UserPaths_LoseTheUsername(string input, string username)
        {
            string result = LogRedactor.Scrub(input);

            Assert.IsFalse(result.Contains(username), $"Username survived: {result}");
            StringAssert.Contains(result, "<user>");
        }

        [TestMethod]
        public void Scrub_UserPath_KeepsTheRestOfThePath()
        {
            // Keep the file name for diagnosis while hiding the user directory.
            string result = LogRedactor.Scrub(@"C:\Users\player\AppData\Roaming\Kaption\app.log");

            StringAssert.Contains(result, @"AppData\Roaming\Kaption\app.log");
        }

        // Apostrophes in folder names must not defeat crash report redaction.
        [TestMethod]
        [DataRow(@"Access to the path 'C:\Users\Jan\AppData\Local\Kaption' is denied. Retry 1/3", "Access to the path 'Kaption' is denied. Retry 1/3")]
        [DataRow(@"Access to the path 'C:\Users\Jan O'Neil\Kaption' is denied. Retry 1/3", "Access to the path 'Kaption' is denied. Retry 1/3")]
        [DataRow(@"Access to the path 'D:\James' games\Kaption\x.json' is denied. Retry 1/3", "Access to the path 'x.json' is denied. Retry 1/3")]
        [DataRow(@"Copying 'D:\Anna\Kaption' to 'E:\Anna' s copy\Kaption' failed", "Copying 'Kaption' to 'Kaption' failed")]
        [DataRow(@"Saving D:\James' games\Kaption\x.json failed", "Saving x.json failed")]
        public void ScrubForReport_KeepsTheReasonAndDropsTheFolders(string input, string expected) =>
            Assert.AreEqual(expected, LogRedactor.ScrubForReport(input));

        /// <summary>The PC's own name is taken out first, and the folders behind it must still go.</summary>
        [TestMethod]
        [DataRow("")]
        [DataRow("-nas")]
        public void ScrubForReport_DropsTheFoldersOfAShareNamedAfterThisPc(string suffix) =>
            Assert.AreEqual("Saving x.json failed", LogRedactor.ScrubForReport($@"Saving \\{Environment.MachineName}{suffix}\Games\Anna Nowak\x.json failed"));

        [TestMethod]
        public void Scrub_OrdinaryLogLine_IsUntouched()
        {
            foreach (string line in new[]
            {
                "[INFO ] OCR engine loaded and ready (DirectML, 2.4s)",
                "Sync failed: statusCode=503, state=Retrying, code=5, design=2, sessions=3",
            })
                Assert.AreEqual(line, LogRedactor.Scrub(line));
        }

        [TestMethod]
        public void Scrub_GameDialogue_IsUntouched()
        {
            const string line = "HOT CACHE HIT for \"Traveler, over here!\": \"Podróżniku, tutaj!\"";

            Assert.AreEqual(line, LogRedactor.Scrub(line));
        }

        [TestMethod]
        public void Scrub_VersionsAndPathsWithoutUsernames_AreUntouched()
        {
            const string line = @"Matcher corpus: 488102 entries from C:\Program Files\Kaption\data.gisub (v2.0.26040116)";

            Assert.AreEqual(line, LogRedactor.Scrub(line));
        }

        [TestMethod]
        public void Scrub_NullOrEmpty_PassesThrough()
        {
            Assert.IsNull(LogRedactor.Scrub(null));
            Assert.AreEqual("", LogRedactor.Scrub(""));
        }

        [TestMethod]
        public void ShortId_LongValue_IsTruncated()
        {
            string result = LogRedactor.ShortId("a1b2c3d4e5f6a7b8c9d0", 8);

            StringAssert.StartsWith(result, "a1b2c3d4");
            Assert.IsFalse(result.Contains("e5f6a7b8"), "ShortId leaked the tail of the identifier.");
        }

        [TestMethod]
        public void ShortId_MissingValue_IsLabelled()
        {
            Assert.AreEqual("(none)", LogRedactor.ShortId(null));
            Assert.AreEqual("(none)", LogRedactor.ShortId("   "));
        }
    }
}
