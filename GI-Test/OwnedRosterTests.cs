using System;
using System.IO;
using System.Threading.Tasks;
using GI_Subtitles.Services.Characters;
using GI_Subtitles.Services.Data;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class OwnedRosterTests
    {
        private readonly string _game = "roster" + Guid.NewGuid().ToString("N");
        private string FileName => Path.Combine(GameDataPaths.GameDir(_game), "owned-roster.json");

        [TestMethod]
        public void ManualChoices_AreLocalToGame_AndCanBeRemovedOrReset()
        {
            Assert.IsTrue(OwnedRoster.TryRead(_game, out var first));
            Assert.AreEqual(0, first.Count);
            Assert.IsFalse(File.Exists(FileName));
            int changes = 0;
            void OnChanged(string game) { if (game == _game) changes++; }
            OwnedRoster.Changed += OnChanged;
            try
            {
                Assert.IsTrue(OwnedRoster.Replace(_game, new[] { "42", "1", "42" }));
                Assert.AreEqual("[\"1\",\"42\"]", File.ReadAllText(FileName));
                Assert.IsTrue(OwnedRoster.AddRange(_game.ToUpperInvariant(), new[] { "1" }));
                Assert.AreEqual(1, changes);
                Assert.AreEqual(0, OwnedRoster.ForGame(_game + "b").Count);
                Assert.IsTrue(OwnedRoster.Remove(_game, "1"));
                Assert.AreEqual("[\"42\"]", File.ReadAllText(FileName));
                Assert.IsTrue(OwnedRoster.Replace(_game, Array.Empty<string>()));
                Assert.AreEqual(0, OwnedRoster.ForGame(_game).Count);
                Assert.AreEqual(3, changes);
            }
            finally { OwnedRoster.Changed -= OnChanged; }
        }

        [TestMethod]
        public void ConcurrentConfirmations_KeepAllPartners()
        {
            Parallel.For(0, 8, i => Assert.IsTrue(OwnedRoster.AddRange(_game, new[] { "id-" + i })));
            Assert.AreEqual(8, OwnedRoster.ForGame(_game).Count);
        }

        [TestMethod]
        public void UnreadableOrInvalidData_IsNeverOverwrittenByAnEdit()
        {
            Assert.IsFalse(OwnedRoster.Replace("../unsafe", new[] { "42" }));
            Assert.IsFalse(OwnedRoster.AddRange(_game, new[] { "" }));
            Directory.CreateDirectory(GameDataPaths.GameDir(_game));
            File.WriteAllText(FileName, "[null]");
            Assert.IsFalse(OwnedRoster.TryRead(_game, out _));
            Assert.IsFalse(OwnedRoster.AddRange(_game, new[] { "42" }));
            Assert.IsFalse(OwnedRoster.Remove(_game, "42"));
            Assert.AreEqual("[null]", File.ReadAllText(FileName));
        }
    }
}
