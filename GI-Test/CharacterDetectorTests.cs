using System.IO;
using System.Text;
using GI_Subtitles.Services.Characters;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class CharacterDetectorTests
    {
        private const string Json = @"{ ""schema"": 1, ""game"": ""zzz"", ""characters"": [
  { ""id"": ""1011"", ""name"": ""Anby"", ""skills"": [
      { ""kind"": ""basic"", ""name"": ""Basic Attack: Turbo Volt"" },
      { ""kind"": ""skill"", ""name"": ""Special Attack: Fan Kick"" },
      { ""kind"": ""core"", ""name"": ""Shared Passive Title"" } ] },
  { ""id"": ""1021"", ""name"": ""Nekomata"", ""skills"": [
      { ""kind"": ""basic"", ""name"": ""Basic Attack: Kitty Slash"" },
      { ""kind"": ""skill"", ""name"": ""Frigid Cold Arrow"" },
      { ""kind"": ""core"", ""name"": ""Shared Passive Title"" } ] }
] }";

        private static CharacterDetector Detector() =>
            new CharacterDetector(CharacterCatalog.Load(new MemoryStream(Encoding.UTF8.GetBytes(Json)), "zzz"));

        [TestMethod]
        public void PopupOnlyOpensExactUnambiguousCharacterOrSkillLabelsAutomatically()
        {
            var detector = Detector();
            Assert.AreEqual("1011", detector.ForPopup([" Anby "]).Record?.Id);
            Assert.IsTrue(detector.ForPopup([" Anby "]).Automatic);
            Assert.IsTrue(detector.ForPopup(["Anby", "Lv. 60/60"]).Automatic);
            Assert.IsTrue(detector.ForPopup(["Anby Lv.60 / 60"]).Automatic);
            Assert.IsTrue(detector.ForPopup(["Poz. 50", "Anby"]).Automatic);
            Assert.IsFalse(detector.ForPopup(["Anby", "Lv. 60", "20,000 Mora"]).Automatic);
            Assert.IsFalse(detector.ForPopup(["Anby", "60/90"]).Automatic);
            Assert.IsFalse(detector.ForPopup(["Anby", "Lv. 3 required"]).Automatic);
            Assert.IsFalse(detector.ForPopup(["Anby", "Nekomata Lv. 60"]).Automatic);
            Assert.IsTrue(detector.ForPopup(["Special Attack: Fan Kick", "Lv. 10"]).Automatic);
            Assert.IsTrue(detector.ForPopup(["Kitty Slash"]).Automatic);
            Assert.AreEqual("Basic Attack: Kitty Slash", detector.ForPopup(["Kitty Slash"]).Skill.Name);
            Assert.IsFalse(detector.ForPopup(["Shared Passive Title"]).Automatic);
            Assert.IsFalse(detector.ForPopup(["Anby", "Nekomata"]).Automatic);
            Assert.IsFalse(detector.ForPopup(["Anby", "Kitty Slash"]).Automatic);
            Assert.IsFalse(detector.ForPopup(["Speak to Anby"]).Automatic);
            Assert.IsFalse(detector.ForPopup(["Speaker: Anby"]).Automatic);
            Assert.IsFalse(detector.ForPopup(["Anby", "Can I help?"]).Automatic);
            Assert.IsFalse(detector.ForPopup(["Turbo Volt", "Fan Kick"]).Automatic);
            Assert.IsFalse(detector.ForPopup(["Fan Kick", "Frigid Cold Arr0w"]).Automatic);
            Assert.IsFalse(detector.ForPopup(["Kitty Slash", "Frigid Cold Arr0w"]).Automatic);
            Assert.IsFalse(detector.ForPopup(["Kitty Slash Level 6", "Frigid Cold Arr0w"]).Automatic);
            Assert.IsFalse(detector.ForPopup(["Kitty Slash", "Frigid Cold Arr0w Lv. 6"]).Automatic);
            Assert.IsTrue(detector.ForPopup(["Kitty Slash Level 6"]).Automatic);
            Assert.IsTrue(detector.ForPopup(["Basic Attack: Kitty Slash", "Kitty Slash"]).Automatic);
            Assert.IsTrue(detector.ForPopup(["Frigid Cold Arrow", "Frigid Cold Arr0w"]).Automatic);
            Assert.IsTrue(detector.ForPopup(["Anby", "Fan Kick"]).Automatic);
            Assert.IsFalse(detector.ForPopup(["Frigid Cold Arr0w"]).Automatic);
            Assert.AreEqual("1021", detector.ForPopup(["Frigid Cold Arr0w"]).Record?.Id);
        }

        [TestMethod]
        public void SameNameOrTitleOnAnotherCharacterNeverTriggersAutomaticOpening()
        {
            foreach (string collision in new[] { "Anby", "Fan Kick", "Special Attack: Fan Kick" })
            {
                var data = Json.Replace("Nekomata", collision);
                var detector = new CharacterDetector(CharacterCatalog.Load(new MemoryStream(Encoding.UTF8.GetBytes(data)), "zzz"));
                Assert.IsFalse(detector.ForPopup([collision, "Lv. 60"]).Automatic);
            }
        }

        [TestMethod]
        public void SkillTitle_Detects()
        {
            Assert.AreEqual("1011", Detector().Detect(new[] { "Lv. 12", "Basic Attack: Turbo Volt", "Press to attack" })?.Id);
        }

        [TestMethod]
        public void SharedTitle_Ignored()
        {
            Assert.IsNull(Detector().Detect(new[] { "Shared Passive Title", "Some description" }));
        }

        [TestMethod]
        public void TwoCharactersTie_Null()
        {
            Assert.IsNull(Detector().Detect(new[] { "Basic Attack: Turbo Volt", "Basic Attack: Kitty Slash" }));
        }

        [TestMethod]
        public void NameOnly_NotEnough()
        {
            Assert.IsNull(Detector().Detect(new[] { "Anby" }));
        }

        [TestMethod]
        public void NamePlusTitle_Detects()
        {
            Assert.AreEqual("1021", Detector().Detect(new[] { "Nekomata", "Kitty Slash" })?.Id);
        }

        [TestMethod]
        public void PrefixStripped_EitherSide()
        {
            Assert.AreEqual("1011", Detector().Detect(new[] { "Turbo Volt" })?.Id);
            Assert.AreEqual("1021", Detector().Detect(new[] { "Skill: Frigid Cold Arrow" })?.Id);
        }

        [TestMethod]
        public void OcrNoise_StillDetects()
        {
            Assert.AreEqual("1021", Detector().Detect(new[] { "Frigid Cold Arr0w" })?.Id);
        }

        [TestMethod]
        public void UnrelatedText_Null()
        {
            Assert.IsNull(Detector().Detect(new[] { "Paimon is hungry", "Lv. 90" }));
        }

        [TestMethod]
        public void SearchFold_IgnoresCaseAndPolishDiacritics()
        {
            Assert.AreEqual("lowca z lodowego lasu", GI_Subtitles.Views.SettingsWindow.FoldForSearch("  Łowca z Lodowego Lasu "));
            Assert.AreEqual("zolw zrebie", GI_Subtitles.Views.SettingsWindow.FoldForSearch("Żółw Źrebię"));
            Assert.AreEqual("", GI_Subtitles.Views.SettingsWindow.FoldForSearch(null));
        }

        [TestMethod]
        public void CharactersPage_RetranslatesOnlyWhenANewPackIsReady()
        {
            object english = null, pack = new object(), newer = new object();
            Assert.IsTrue(GI_Subtitles.Views.SettingsWindow.NeedsRetranslation(english, pack, currentReady: true));
            Assert.IsFalse(GI_Subtitles.Views.SettingsWindow.NeedsRetranslation(english, pack, currentReady: false));
            Assert.IsFalse(GI_Subtitles.Views.SettingsWindow.NeedsRetranslation(pack, pack, currentReady: true));
            Assert.IsTrue(GI_Subtitles.Views.SettingsWindow.NeedsRetranslation(pack, newer, currentReady: true));
            Assert.IsFalse(GI_Subtitles.Views.SettingsWindow.NeedsRetranslation(pack, null, currentReady: false));
        }

        [TestMethod]
        public void EmptyInputs_Null()
        {
            Assert.IsNull(Detector().Detect(null));
            Assert.IsNull(new CharacterDetector(CharacterCatalog.Empty).Detect(new[] { "Turbo Volt" }));
            Assert.IsNull(new CharacterDetector(null).Detect(new[] { "Turbo Volt" }));
        }
    }
}
