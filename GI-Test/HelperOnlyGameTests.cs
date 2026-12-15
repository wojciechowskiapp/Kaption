using System;
using System.IO;
using GI_Subtitles.Services.Assist;
using GI_Subtitles.Services.Assist.Table;
using GI_Subtitles.Services.Games;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    /// <summary>
    /// A game the app would only help in: no translation, no dialogue area, only a reader of the in-game helper
    /// (Fixtures/games/helper-only.json, an invented game). What takes it as data today is tested; what refuses it is
    /// an ignored test whose reason is the next step. The validator's side is a todo test of its own.
    /// </summary>
    [TestClass]
    public class HelperOnlyGameTests
    {
        private static GameManifest Fixture(string name) =>
            GameManifestLoader.Parse(File.ReadAllText(Path.Combine(RenderTestKit.RepoRoot(), "GI-Test", "Fixtures", "games", name)));

        [TestMethod]
        public void TheLoader_AndTheHelpersReaders_TakeAGameWithNoDialogue()
        {
            GameManifest game = Fixture("helper-only.json");
            Assert.IsNull(game.Desktop.Dialogue, "the fixture has no dialogue area");
            Assert.IsNull(game.Translation, "the fixture has no translation");
            GameAssistReader spec = game.Desktop.Assist.Readers["pulls"];
            using IAssistReader reader = AssistReaders.Create(game, "pulls", spec);
            Assert.IsInstanceOfType(reader, typeof(PullHistoryReader), "the reader is built from the block alone");
        }

        [TestMethod]
        public void TheBlockMeasuredOnFootage_IsATableThisBuildCanRun()
        {
            GameAssistReader spec = Fixture("table-reader-footage.json").Desktop.Assist.Readers["pulls"];
            Assert.IsTrue(TablePageReader.Usable(spec.Box, spec.Table));
            Assert.IsTrue(spec.Experimental == true);
        }

        [TestMethod]
        [Ignore("Next step, not built: GameProfileBuilder.Build reads desktop.dialogue and desktop.answer of every game (a null reference here), the dialogue factory logs an Error for a game with no dialogue strategy, and the generated lists for the site, the Worker and the updater take every manifest as a translated game. A helper-only game needs a manifest flag those consumers read.")]
        public void TheGamesSpine_TakesAGameWithNoDialogue()
        {
            GameManifest game = Fixture("helper-only.json");
            var registry = GameRegistry.FromManifests(new[] { game });
            Assert.IsNotNull(registry.Find("HelperOnly"));
            Assert.IsNotNull(GameProfileBuilder.Build(game));
        }
    }
}
