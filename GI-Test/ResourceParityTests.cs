using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    // English sits beneath the active language, so missing Polish keys silently display English.
    [TestClass]
    public class ResourceParityTests
    {
        private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

        private static string Root => RenderTestKit.RepoRoot();

        private static HashSet<string> Keys(string file) =>
            XDocument.Load(Path.Combine(Root, "GI-Subtitles", "Resources", file)).Root.Elements()
                .Select(el => (string)el.Attribute(X + "Key")).Where(k => k != null).ToHashSet();

        private static IEnumerable<string> Sources(string pattern) =>
            Directory.EnumerateFiles(Path.Combine(Root, "GI-Subtitles"), pattern, SearchOption.AllDirectories)
                .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                         && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                         && !Regex.IsMatch(Path.GetFileName(p), @"^Strings\.[a-z]{2}-[A-Z]{2}\.xaml$"));

        /// <summary>The lookup helpers that only ever read strings (L and its per-file twins).</summary>
        private static readonly Regex StringHelperCall =
            new(@"\b(?:L|LF|FarmL|Word|LocalizedString|GetLocalizedString)\(\s*""([A-Za-z][A-Za-z0-9_.]*)""\s*[,)]");

        /// <summary>Resource lookups that also read brushes and styles, so they count only for keys a dictionary holds.</summary>
        private static readonly Regex ResourceLookup = new(@"\b(?:Try)?FindResource\(\s*""([A-Za-z][A-Za-z0-9_.]*)""\s*\)");

        private static readonly Regex XamlReference =
            new(@"\{(?:DynamicResource|StaticResource)\s+(?:ResourceKey=)?([A-Za-z][A-Za-z0-9_.]*)\s*\}");

        private static readonly Regex Literal = new(@"""([A-Za-z][A-Za-z0-9]*_[A-Za-z0-9_]*)""");

        internal static IReadOnlyList<Regex> RuntimeFamilies()
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "GI-Test", "Fixtures", "runtime-string-keys.json")));
            return doc.RootElement.GetProperty("families").EnumerateArray()
                .Select(f => new Regex(f.GetProperty("pattern").GetString())).ToList();
        }

        private static Dictionary<string, SortedSet<string>> References(HashSet<string> stringKeys, out HashSet<string> strict)
        {
            var refs = new Dictionary<string, SortedSet<string>>();
            strict = new HashSet<string>();
            void Add(string key, string file)
            {
                if (!refs.TryGetValue(key, out var files)) refs[key] = files = new SortedSet<string>();
                files.Add(Path.GetRelativePath(Root, file));
            }
            foreach (string file in Sources("*.cs"))
            {
                string code = File.ReadAllText(file);
                foreach (Match m in StringHelperCall.Matches(code)) { Add(m.Groups[1].Value, file); strict.Add(m.Groups[1].Value); }
                foreach (Match m in ResourceLookup.Matches(code))
                    if (stringKeys.Contains(m.Groups[1].Value)) Add(m.Groups[1].Value, file);
                // Keys held in arrays, fields and switch arms before they reach L().
                foreach (Match m in Literal.Matches(code))
                    if (stringKeys.Contains(m.Groups[1].Value)) Add(m.Groups[1].Value, file);
            }
            foreach (string file in Sources("*.xaml"))
                foreach (Match m in XamlReference.Matches(File.ReadAllText(file)))
                    if (stringKeys.Contains(m.Groups[1].Value)) Add(m.Groups[1].Value, file);
            return refs;
        }

        [TestMethod]
        public void EveryReferencedKey_ExistsInEnglishAndPolish()
        {
            var en = Keys("Strings.en-US.xaml");
            var pl = Keys("Strings.pl-PL.xaml");
            var refs = References(en.Union(pl).ToHashSet(), out var strict);
            Assert.IsTrue(refs.Count > 400, $"the scan finds the keys the app reads ({refs.Count})");

            var missing = refs.Where(r => !en.Contains(r.Key) || !pl.Contains(r.Key))
                .Select(r => $"{r.Key} (missing in {(en.Contains(r.Key) ? "" : "en-US ")}{(pl.Contains(r.Key) ? "" : "pl-PL")}): {string.Join(", ", r.Value)}")
                .OrderBy(s => s).ToList();
            Assert.AreEqual(0, missing.Count, "Add these keys to both dictionaries:\n" + string.Join("\n", missing));
            Assert.IsTrue(strict.Count > 300, "L() calls are found");
        }

        // Constructed keys need fixture coverage because no literal names them.
        private static readonly Regex RuntimeBuiltKey = new(@"""([A-Za-z][A-Za-z0-9_]*_)(?:\{|""\s*\+)");

        [TestMethod]
        public void EveryRuntimeBuiltPrefix_IsListedInTheFixture()
        {
            // The unused-key tool can flag a whole family for deletion if this fixture omits it.
            var en = Keys("Strings.en-US.xaml");
            var families = RuntimeFamilies();
            var unlisted = new SortedSet<string>();
            int seen = 0;
            foreach (string file in Sources("*.cs"))
                foreach (Match m in RuntimeBuiltKey.Matches(File.ReadAllText(file)))
                {
                    seen++;
                    string prefix = m.Groups[1].Value;
                    var keys = en.Where(k => k.StartsWith(prefix, System.StringComparison.Ordinal)).ToList();
                    if (keys.Count > 0 && !keys.Any(k => families.Any(f => f.IsMatch(k))))
                        unlisted.Add($"{prefix} ({Path.GetRelativePath(Root, file)})");
                }
            Assert.IsTrue(seen >= 5, $"the scan finds the known runtime-built calls ({seen})");
            foreach (var family in families) Assert.IsTrue(en.Any(k => family.IsMatch(k)), $"{family} matches no key: its texts are gone, or the code stopped building them");
            Assert.AreEqual(0, unlisted.Count,
                "Add a pattern for these prefixes to GI-Test/Fixtures/runtime-string-keys.json:\n" + string.Join("\n", unlisted));
        }

        [TestMethod]
        public void EnglishAndPolish_HaveTheSameKeys_WithTheSamePlaceholders()
        {
            // A missing placeholder drops a value. An extra one can throw during formatting.
            static Dictionary<string, string> Texts(string file) =>
                XDocument.Load(Path.Combine(Root, "GI-Subtitles", "Resources", file)).Root.Elements()
                    .Where(el => el.Attribute(X + "Key") != null).ToDictionary(el => (string)el.Attribute(X + "Key"), el => el.Value);
            static string Slots(string text) =>
                string.Join(",", Regex.Matches(text, @"\{(\d+)[^}]*\}").Select(m => m.Groups[1].Value).Distinct().Order());
            var en = Texts("Strings.en-US.xaml");
            var pl = Texts("Strings.pl-PL.xaml");
            CollectionAssert.AreEqual(System.Array.Empty<string>(), en.Keys.Except(pl.Keys).ToArray(), "missing in pl-PL");
            CollectionAssert.AreEqual(System.Array.Empty<string>(), pl.Keys.Except(en.Keys).ToArray(), "missing in en-US");
            var wrong = en.Where(t => Slots(t.Value) != Slots(pl[t.Key])).Select(t => $"{t.Key}: \"{t.Value}\" / \"{pl[t.Key]}\"").ToList();
            Assert.AreEqual(0, wrong.Count, string.Join("\n", wrong));
        }

        [TestMethod]
        public void TheScan_SeesTheLookupShapesItClaims()
        {
            // Guards the regexes: one known key per lookup shape.
            var en = Keys("Strings.en-US.xaml");
            var refs = References(en, out var strict);
            Assert.IsTrue(strict.Contains("Dialog_LangRestart_Title"), "L(\"...\", fallback)");
            Assert.IsTrue(strict.Contains("Dialog_GameNotFound_Title"), "LocalizedString(\"...\", fallback)");
            Assert.IsTrue(refs.ContainsKey("shell_Nav_Home"), "{DynamicResource ...} in XAML");
            Assert.IsTrue(refs.ContainsKey("onb_Rail_Welcome"), "a key held in an array before it reaches L()");
        }
    }
}
