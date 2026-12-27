using System.Collections.Generic;
using System.IO;
using System.Linq;
using GI_Subtitles.Core.Input;
using GI_Subtitles.Services.Detection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    /// <summary>
    /// The shortcuts stay out of other programs: the game-only ones are held while the game or Kaption is in front,
    /// quick translate always, and letting a key go is never taken for another program holding it.
    /// </summary>
    [TestClass]
    public class HotkeyScopeTests
    {
        private static readonly int[] Ids = HotkeySettingsManager.GetDefaultSettings().Hotkeys.Select(h => h.Id).ToArray();

        [TestMethod]
        public void OnlyTheGameAndKaptionAreInScope()
        {
            Assert.IsTrue(HotkeyScope.InScope(ForegroundTarget.Game));
            Assert.IsTrue(HotkeyScope.InScope(ForegroundTarget.Kaption), "the shortcut editor and the setup still get their keys");
            Assert.IsFalse(HotkeyScope.InScope(ForegroundTarget.Other));
        }

        [TestMethod]
        public void OutOfScope_OnlyQuickTranslateStaysRegistered()
        {
            var held = new HashSet<int>(Ids);
            var (register, unregister) = HotkeyScope.Plan(Ids, held, inScope: false, chatOn: true);
            Assert.AreEqual(0, register.Count);
            CollectionAssert.AreEquivalent(Ids.Where(id => id is not (9005 or 9006)).ToArray(), unregister,
                "Ctrl+1, Ctrl+Shift+S/R/H/D/E go back to the program in front");
        }

        [TestMethod]
        public void BackInScope_EveryKeyIsRegisteredAgain()
        {
            var held = new HashSet<int> { 9005, 9006 };
            // 9099 stands for an action a newer build saved: this build cannot run it, so it holds no key for it.
            var (register, unregister) = HotkeyScope.Plan(Ids.Append(9099), held, inScope: true, chatOn: true);
            Assert.AreEqual(0, unregister.Count);
            CollectionAssert.AreEquivalent(Ids.Where(id => id is not (9005 or 9006)).ToArray(), register);
        }

        [TestMethod]
        public void ChatOff_CtrlKGoesBackToTheGameAndOtherPrograms()
        {
            // A player who switched chat off keeps Ctrl+K everywhere, the game included, and gets it back at once.
            const int chat = HotkeySettingsManager.PlayerChatHotkeyId;
            var (register, _) = HotkeyScope.Plan(Ids, new HashSet<int> { 9005, 9006 }, inScope: true, chatOn: false);
            CollectionAssert.DoesNotContain(register, chat);
            var (_, unregister) = HotkeyScope.Plan(Ids, new HashSet<int>(Ids), inScope: true, chatOn: false);
            CollectionAssert.AreEqual(new[] { chat }, unregister);
        }

        [TestMethod]
        public void RecordingAShortcut_NoOtherShortcutCanFire()
        {
            // Ctrl+Shift+S pressed into the recording chip used to start translating, Ctrl+Q to read the screen.
            var (register, unregister) = HotkeyScope.Plan(Ids, new HashSet<int>(Ids), inScope: true, chatOn: true, recording: true);
            Assert.AreEqual(0, register.Count);
            CollectionAssert.AreEquivalent(Ids, unregister);
        }

        [TestMethod]
        public void AtStart_OutOfScope_QuickTranslateIsRegistered()
        {
            var (register, unregister) = HotkeyScope.Plan(Ids, new HashSet<int>(), inScope: false, chatOn: true);
            CollectionAssert.AreEquivalent(new[] { 9005, 9006 }, register, "quick translate works on any window from the start");
            Assert.AreEqual(0, unregister.Count);
        }

        [TestMethod]
        public void LettingKeysGo_IsNotARefusal_AndATakenKeyIsTriedAgain()
        {
            var refused = new HashSet<int> { 9001 };
            // Out of scope: nothing is tried, so what another program held stays as it was.
            Assert.IsTrue(HotkeyScope.Refused(refused, new Dictionary<int, bool>()).SetEquals(refused));
            // Back in front: Ctrl+Shift+R is free now, Ctrl+Shift+S is taken.
            var after = HotkeyScope.Refused(refused, new Dictionary<int, bool> { [9001] = true, [9000] = false });
            CollectionAssert.AreEquivalent(new[] { 9000 }, after.ToArray());
            // A refused key is not held, so the next plan tries it again.
            var (register, _) = HotkeyScope.Plan(Ids, new HashSet<int> { 9005, 9006 }, inScope: true, chatOn: true);
            CollectionAssert.Contains(register, 9000);
        }

        /// <summary>Owner, 2026-11-20: no Windows sound for a start, stop, hide or show, by key or on its own.</summary>
        [TestMethod]
        public void TheOverlayPlaysNoWindowsSound()
        {
            string views = Path.Combine(RenderTestKit.RepoRoot(), "GI-Subtitles", "Views");
            foreach (string file in Directory.GetFiles(views, "MainWindow*.cs"))
                Assert.IsFalse(File.ReadAllText(file).Contains("SystemSounds."), $"{Path.GetFileName(file)} plays a Windows sound");
        }
    }
}
