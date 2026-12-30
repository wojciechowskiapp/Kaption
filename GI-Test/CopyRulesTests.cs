using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class CopyRulesTests
    {
        private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

        private static IEnumerable<(string File, string Key, string Value)> Strings(string pattern)
        {
            string dir = Path.Combine(RenderTestKit.RepoRoot(), "GI-Subtitles", "Resources");
            foreach (string file in Directory.GetFiles(dir, pattern).OrderBy(f => f))
                foreach (var el in XDocument.Load(file).Root.Elements())
                    yield return (Path.GetFileName(file), (string)el.Attribute(X + "Key"), el.Value);
        }

        [TestMethod]
        public void NoEmDashesInAnyLanguage()
        {
            var hits = Strings("Strings.*.xaml").Where(s => s.Value.Contains('—')).Select(s => $"{s.File}: {s.Key}").ToList();
            Assert.AreEqual(0, hits.Count, "Use a comma or a full stop instead of an em dash:\n" + string.Join("\n", hits));
        }

        [TestMethod]
        [DataRow("Strings.en-US.xaml")]
        [DataRow("Strings.pl-PL.xaml")]
        public void NoOcrJargonInTheOfferedLanguages(string file)
        {
            var hits = Strings(file).Where(s => Regex.IsMatch(s.Value, @"\bOCR\b")).Select(s => s.Key).ToList();
            Assert.AreEqual(0, hits.Count, "Say what it does (reads the dialogue), not OCR: " + string.Join(", ", hits));
        }

        private static readonly string[] W26Prefixes = { "look_", "start_", "Char_PlaysIn_", "bar_", "onb_How_", "state_" };

        // Sample subtitles follow the game's subtitle language, independently of the UI language.
        private static bool IsSampleSubtitle(string key) => key.StartsWith("look_Sample_") || key == "look_Qt_Preview_Line";

        [TestMethod]
        [DataRow("Strings.en-US.xaml")]
        [DataRow("Strings.pl-PL.xaml")]
        public void ShellAndSetupCopyDoesNotShout(string file)
        {
            var hits = Strings(file)
                .Where(s => s.Key.StartsWith("shell_") || s.Key.StartsWith("onb_") || (W26Prefixes.Any(s.Key.StartsWith) && !IsSampleSubtitle(s.Key)))
                .Where(s => s.Value.Contains('!'))
                .Select(s => s.Key).ToList();
            Assert.AreEqual(0, hits.Count, "No exclamation marks in the shell and setup copy: " + string.Join(", ", hits));
        }

        [TestMethod]
        public void CharacterScreens_NeverMentionAI()
        {
            // Exclude license and privacy text from the in-game copy rules.
            var hits = Strings("Strings.*.xaml")
                .Where(s => (s.Key.StartsWith("Char_") || W26Prefixes.Any(s.Key.StartsWith)) && !s.Key.Contains("Eula") && !s.Key.Contains("Legal"))
                .Where(s => Regex.IsMatch(s.Value, @"\bAI\b") || s.Value.IndexOf("sztuczn", System.StringComparison.OrdinalIgnoreCase) >= 0)
                .Select(s => $"{s.File}: {s.Key}").ToList();
            string views = Path.Combine(RenderTestKit.RepoRoot(), "GI-Subtitles", "Views");
            foreach (string view in new[] { "CharacterOverviewView.xaml", "CharactersPage.xaml", "QuickTranslatePopup.xaml", "SettingsWindow.xaml" })
            {
                string path = Path.Combine(views, view);
                if (!File.Exists(path)) continue;
                string xaml = Regex.Replace(File.ReadAllText(path), "<!--.*?-->", "", RegexOptions.Singleline);
                foreach (Match m in Regex.Matches(xaml, "(?:Text|Content|ToolTip|Header)=\"([^\"{][^\"]*)\"|>([^<>{}]+)<"))
                {
                    string shown = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                    if (Regex.IsMatch(shown, @"\bAI\b")) hits.Add($"{view}: {shown.Trim()}");
                }
            }
            Assert.AreEqual(0, hits.Count, "The character screens say nothing about AI:\n" + string.Join("\n", hits));
        }

        private static readonly string[] GateDialogKeys =
        {
            "Dialog_StillStarting_Title", "Dialog_StillStarting_Body", "Dialog_SignInOpenFailed_Title", "Dialog_SignInOpenFailed_Body",
            "Dialog_StillDownloading_Title", "Dialog_StillDownloading_Body",
            "Dash_EngineFailed_Runtime_Title", "Dash_EngineFailed_Runtime_Body", "Dialog_EngineFailed_Title", "Dialog_EngineFailed_Body",
            "Dialog_EngineLoading_Title", "Dialog_EngineLoading_Body",
            "Dialog_PackComing_Title", "Dialog_PackComing_Body_Format", "Dash_Status_TranslationDataMissing", "Dialog_MatcherMissing_Body",
            "Dialog_MatcherLoading_Body", "Dialog_PackUnreadable_Body", "Dialog_PackUnreadable_Body_Other",
            "Dialog_RegionMissing_Title", "Dialog_RegionMissing_Body", "Dialog_RegionMissing_Details",
            "Dialog_GameNotFound_Title", "Dialog_GameNotFound_Body", "Dialog_GameNotFound_Details",
            "Dialog_GameNotFound_Primary", "Dialog_GameNotFound_Secondary",
            "Dialog_OverlayInRegion_Title", "Dialog_OverlayInRegion_Body", "Dialog_OverlayInRegion_Details",
            "Dialog_OverlayInRegion_Primary", "Dialog_OverlayInRegion_Secondary",
        };

        [TestMethod]
        [DataRow("Strings.en-US.xaml", @"\b(?:OCR|index|capture|region|badge|translator|wizard|recognition|dialogue reader)\b", @"\breader\b", @"\btext reader\b")]
        [DataRow("Strings.pl-PL.xaml", @"\b(?:OCR|indeks\w*|przechwytyw\w*|rozpoznawani\w*|plakietk\w*|tłumacz|kreator\w*|czytnik\w* dialogów)\b|""", @"\bczytnik\w*", @"\bczytnik\w* tekstu\b")]
        public void GateDialogs_UseOneVocabulary(string file, string banned, string readerWord, string readerName)
        {
            var copy = Strings(file).ToDictionary(s => s.Key, s => s.Value);
            var hits = new List<string>();
            foreach (string key in GateDialogKeys)
            {
                Assert.IsTrue(copy.ContainsKey(key), $"{file}: {key} is there");
                // Guide links name their page ("how-to/region"); that is an address, not a word.
                string text = Regex.Replace(copy[key], @"\S+\.\S+/\S*", "");
                foreach (Match m in Regex.Matches(text, banned, RegexOptions.IgnoreCase)) hits.Add($"{key}: \"{m.Value}\"");
                if (Regex.Matches(text, readerWord, RegexOptions.IgnoreCase).Count != Regex.Matches(text, readerName, RegexOptions.IgnoreCase).Count)
                    hits.Add($"{key}: the reader is called something other than the text reader");
            }
            Assert.AreEqual(0, hits.Count, $"{file}:\n" + string.Join("\n", hits));
        }

        // Gate advice must match the button labels players see.
        [TestMethod]
        [DataRow("Strings.en-US.xaml")]
        [DataRow("Strings.pl-PL.xaml")]
        public void GateDialogs_NameControlsThatExist(string file)
        {
            var copy = Strings(file).ToDictionary(s => s.Key, s => s.Value);
            string Label(string key) => copy[key].Replace("_", "");
            var expect = new (string Dialog, string[] Controls)[]
            {
                ("Dialog_EngineFailed_Body", new[] { "shell_Nav_Home", "shell_Action_Retry", "shell_Action_RunOnCpu" }),
                ("Dialog_MatcherMissing_Body", new[] { "shell_Nav_Home", "shell_Action_DownloadPack" }),
                ("Dialog_RegionMissing_Details", new[] { "shell_Nav_Subtitles", "shell_Region_Detect", "shell_Region_Fix" }),
                ("Dialog_GameNotFound_Body", new[] { "shell_Action_Start" }),
                ("Dialog_GameNotFound_Details", new[] { "Dialog_GameNotFound_Primary" }),
                ("Dialog_OverlayInRegion_Details", new[] { "shell_Nav_Subtitles", "shell_Strip_Look", "look_Vertical", "look_MaxHeight", "shell_Advanced" }),
            };
            var hits = (from e in expect from c in e.Controls
                        where copy[e.Dialog].IndexOf(Label(c), System.StringComparison.OrdinalIgnoreCase) < 0
                        select $"{e.Dialog} does not name {c} (\"{Label(c)}\")").ToList();
            Assert.AreEqual(0, hits.Count, $"{file}:\n" + string.Join("\n", hits));
        }

    }
}
