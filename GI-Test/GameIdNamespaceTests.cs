// WPF silently falls back on a case mismatch. Runtime keys such as Game_ZZZ bypass static XAML checks.

using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Detection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class GameIdNamespaceTests
    {
        // The app loads one locale at a time, so check both dictionaries.
        private static readonly string[] Cultures = { "en-US", "pl-PL" };

        // Load compiled BAML to catch dictionaries left out of the assembly.
        private static ResourceDictionary LoadStrings(string culture)
        {
            // Application's static constructor registers pack URIs.
            // Creating an instance would require STA and leak Application.Current.
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(
                typeof(Application).TypeHandle);

            // The GI-Subtitles project builds the Kaption assembly.
            string assembly = typeof(GameRegionProfile).Assembly.GetName().Name;

            var uri = new Uri(
                "pack://application:,,,/" + assembly + ";component/Resources/Strings." + culture + ".xaml",
                UriKind.Absolute);
            return new ResourceDictionary { Source = uri };
        }

        [TestMethod]
        public void EveryRegisteredGame_HasADisplayNameKeyInEveryStringsDictionary()
        {
            foreach (string culture in Cultures)
            {
                ResourceDictionary dict = LoadStrings(culture);

                foreach (var profile in GameRegionProfile.RegisteredProfiles)
                {
                    string key = "Game_" + profile.GameId;

                    Assert.IsTrue(dict.Contains(key),
                        $"Strings.{culture}.xaml has no \"{key}\". The key is built at runtime by " +
                        $"L(\"Game_\" + tag) from GameRegionProfile.GameId \"{profile.GameId}\", " +
                        "WPF resource keys are case-sensitive, and validate-xaml-resources.ps1 only " +
                        "checks literal {StaticResource} uses — so nothing else in the build catches this.");

                    Assert.IsInstanceOfType(dict[key], typeof(string),
                        $"Strings.{culture}.xaml: \"{key}\" must be a sys:String — L() casts with " +
                        "`as string` and silently falls back on anything else.");

                    Assert.IsFalse(string.IsNullOrWhiteSpace((string)dict[key]),
                        $"Strings.{culture}.xaml: \"{key}\" is blank, so the label renders empty " +
                        "instead of falling back to the raw tag.");
                }
            }
        }

        [TestMethod]
        public void EveryRegisteredGame_DisplayNameKeyMatchesTheRegistryDisplayName()
        {
            // Dashboard and restart prompts must agree on the English name.
            ResourceDictionary dict = LoadStrings("en-US");

            foreach (var profile in GameRegionProfile.RegisteredProfiles)
            {
                string key = "Game_" + profile.GameId;
                Assert.IsTrue(dict.Contains(key), $"Strings.en-US.xaml has no \"{key}\".");

                Assert.AreEqual(profile.DisplayName, (string)dict[key],
                    $"\"{key}\" disagrees with GameRegionProfile.DisplayNameOf(\"{profile.GameId}\").");
            }
        }

        [TestMethod]
        public void EveryRegisteredGame_GameIdSurvivesTheAppDataPathSanitiser()
        {
            // Sanitizing a game ID differently can split bundle writes and engine reads across folders.
            foreach (var profile in GameRegionProfile.RegisteredProfiles)
            {
                string dir = GameDataPaths.GameDir(profile.GameId);
                Assert.AreEqual(profile.GameId, Path.GetFileName(dir),
                    $"GameId \"{profile.GameId}\" does not round-trip through GameDataPaths.Sanitise; " +
                    "the on-disk folder name would not match the registry tag.");
            }
        }

        [TestMethod]
        public void EveryRegisteredGame_WireIdIsTheLowercasedGameId()
        {
            // Lowercase wire IDs must stay unique across R2, D1 and bundle lookup.
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var profile in GameRegionProfile.RegisteredProfiles)
            {
                string wire = profile.GameId.ToLowerInvariant();

                Assert.AreEqual(profile.GameId.Trim(), profile.GameId,
                    $"GameId \"{profile.GameId}\" carries padding — it is used verbatim as a folder name.");
                Assert.IsFalse(wire.Contains(" "),
                    $"Wire id \"{wire}\" contains a space; it goes into R2 keys and a `--game` argument.");
                Assert.IsTrue(seen.Add(wire),
                    $"Two profiles collapse to the same wire id \"{wire}\".");
            }
        }
    }
}
