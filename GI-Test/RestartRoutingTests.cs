using System;
using System.Collections.Generic;
using GI_Subtitles.Views;
using GI_Subtitles.Views.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    /// <summary>A restart prompt opens as a dialog only while one of Kaption's windows is in front; else the Start card holds it.</summary>
    [TestClass]
    public class RestartRoutingTests
    {
        private bool _kaptionInFront;
        private bool _playerAccepts;
        private int _dialogs;
        private int _restarts;
        private int _changes;
        private RestartRouter _router;

        [TestInitialize]
        public void Setup()
        {
            _kaptionInFront = true;
            _playerAccepts = false;
            _dialogs = _restarts = _changes = 0;
            _router = new RestartRouter(() => _kaptionInFront, _ => { _dialogs++; return _playerAccepts; }, () => _restarts++);
            _router.Changed += () => _changes++;
        }

        private static RestartRequest Request(Action onDeferred = null, Func<bool> stillApplies = null, string tag = null) => new()
        {
            Title = "Restart to apply", Body = "The new subtitles need a restart.", OnDeferred = onDeferred, StillApplies = stillApplies, Tag = tag,
        };

        [TestMethod]
        public void WithTheGameInFront_NoDialogOpens_AndTheStartCardTakesOver()
        {
            _kaptionInFront = false;
            bool deferredRan = false;

            bool restarted = _router.Request(Request(onDeferred: () => deferredRan = true));

            Assert.IsFalse(restarted);
            Assert.AreEqual(0, _dialogs, "nothing modal over the game");
            Assert.IsFalse(deferredRan, "routed away is not the player's answer: 'Later' side effects (stopping translation) must not run");
            Assert.IsTrue(_router.DialogOwed);
            Assert.IsNotNull(_router.Pending);
            Assert.AreEqual(1, _changes);

            var card = StartCardModel.Compute(new StartCardInputs { Reader = ReaderState.Ready, PackOnDisk = true, RestartPending = true });
            Assert.AreEqual(StartCardKind.RestartPending, card.Kind);
            Assert.AreEqual(StartCardAction.RestartApp, card.Action);
        }

        [TestMethod]
        public void WhenKaptionIsInFrontAgain_TheHeldDialogOpensOnce()
        {
            _kaptionInFront = false;
            _router.Request(Request());

            _kaptionInFront = true;
            Assert.IsFalse(_router.OnKaptionActivated(owner: null));
            Assert.AreEqual(1, _dialogs);
            Assert.IsFalse(_router.DialogOwed);

            // "Later" keeps the card; the dialog does not come back on the next activation.
            Assert.IsNotNull(_router.Pending);
            _router.OnKaptionActivated(owner: null);
            Assert.AreEqual(1, _dialogs);
        }

        [TestMethod]
        public void AHeldDialog_IsDropped_WhenTheReasonIsGone()
        {
            _kaptionInFront = false;
            bool stillNeeded = true;
            _router.Request(Request(stillApplies: () => stillNeeded));

            stillNeeded = false;
            _kaptionInFront = true;
            _router.OnKaptionActivated(owner: null);

            Assert.AreEqual(0, _dialogs, "the change was applied meanwhile: nothing to ask");
            Assert.IsNull(_router.Pending);
        }

        [TestMethod]
        public void AReloadThatApplied_SettlesTheRequestAndTheCard()
        {
            _kaptionInFront = false;
            _router.Request(Request(tag: "translation"));

            _router.Settle("another reason");
            Assert.IsNotNull(_router.Pending, "only the matching reason settles it");
            _router.Settle("translation");

            Assert.IsNull(_router.Pending);
            Assert.IsFalse(_router.DialogOwed);
        }

        [TestMethod]
        public void AClickInKaption_StillOpensTheDialog_AndRestartsWhenAccepted()
        {
            _playerAccepts = true;

            bool restarted = _router.Request(Request());

            Assert.IsTrue(restarted);
            Assert.AreEqual(1, _dialogs);
            Assert.AreEqual(1, _restarts);
        }

        [TestMethod]
        public void LaterInKaption_RunsTheCallersAnswer_AndKeepsTheCard()
        {
            bool deferredRan = false;

            _router.Request(Request(onDeferred: () => deferredRan = true));

            Assert.IsTrue(deferredRan);
            Assert.IsNotNull(_router.Pending);
            Assert.IsFalse(_router.DialogOwed);
        }

        [TestMethod]
        public void TheRestartState_SitsBelowTranslatingAndTheGameSwitch()
        {
            var translating = StartCardModel.Compute(new StartCardInputs { Translating = true, RestartPending = true, Reader = ReaderState.Ready, PackOnDisk = true });
            Assert.AreEqual(StartCardKind.Translating, translating.Kind, "a running session is not interrupted by the card");

            var both = StartCardModel.Compute(new StartCardInputs { GameSwitchPending = true, RestartPending = true, Reader = ReaderState.Ready, PackOnDisk = true });
            Assert.AreEqual(StartCardKind.GameSwitchPending, both.Kind);
        }

        [TestMethod]
        public void SettlingOneReason_LeavesTheOthersOnTheCard()
        {
            _kaptionInFront = false;
            _router.Request(Request(tag: null));                      // the language change that needs a restart
            _router.Request(Request(tag: "translation"));             // a pack reload that failed

            _router.Settle("translation");

            Assert.IsNotNull(_router.Pending, "the language change still needs its restart");
            Assert.IsNull(_router.Pending.Tag);
        }

        [TestMethod]
        public void ADialogSettledWhileItIsOpen_NoLongerRunsTheLaterAnswer()
        {
            bool deferredRan = false;
            RestartRouter router = null;
            router = new RestartRouter(() => true, r => { router.Settle("translation"); return false; }, () => _restarts++);

            router.Request(Request(onDeferred: () => deferredRan = true, tag: "translation"));

            Assert.IsFalse(deferredRan, "the change was applied while the dialog was open: 'Later' must not stop translation");
            Assert.IsNull(router.Pending);
        }

        [TestMethod]
        public void AnObsoleteNewestReason_DoesNotHideAnOlderOneThatStillApplies()
        {
            _kaptionInFront = false;
            _router.Request(new RestartRequest { Title = "older", Body = "b", Tag = "older" });
            bool newestApplies = true;
            _router.Request(new RestartRequest { Title = "newest", Body = "b", Tag = "newest", StillApplies = () => newestApplies });

            newestApplies = false;
            _kaptionInFront = true;
            _router.OnKaptionActivated(owner: null);

            Assert.AreEqual(1, _dialogs, "the older reason is still valid and gets the dialog");
        }

        [TestMethod]
        public void AnAnswerToADialogSettledMeanwhile_DoesNotRestart()
        {
            RestartRouter router = null;
            int restarts = 0;
            router = new RestartRouter(() => true, r => { router.Settle("translation"); return true; }, () => restarts++);

            bool restarted = router.Request(Request(tag: "translation"));

            Assert.IsFalse(restarted);
            Assert.AreEqual(0, restarts, "the pack is already loaded: a restart would only interrupt translation");
        }

        [TestMethod]
        public void ADialogThatCouldNotOpen_IsNotAnAnswer()
        {
            bool deferredRan = false;
            var router = new RestartRouter(() => true, _ => throw new InvalidOperationException("no window"), () => { });

            router.Request(Request(onDeferred: () => deferredRan = true));

            Assert.IsFalse(deferredRan, "nobody was asked, so nothing is deferred (translation is not stopped)");
            Assert.IsNotNull(router.Pending, "the Start card still carries it");
        }
    }
}
