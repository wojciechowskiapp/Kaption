using GI_Subtitles.Services.Automation;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class LoadOnDemandTests
    {
        [TestMethod]
        public void InTheTray_TheGameLoadsEverythingOnce_AndItStaysTenMinutesAfterTheGame()
        {
            long keep = (long)LoadOnDemand.KeepAfterUse.TotalMilliseconds;
            var loading = new LoadOnDemand(waits: true);
            Assert.IsFalse(loading.Unused(keep * 5), "nothing is loaded, so nothing is given back");

            Assert.IsTrue(loading.Need(keep * 6));
            Assert.IsFalse(loading.Need(keep * 7), "loaded already");

            Assert.IsFalse(loading.Unused(keep * 8 - 1));
            Assert.IsTrue(loading.Unused(keep * 8));
        }
    }
}
