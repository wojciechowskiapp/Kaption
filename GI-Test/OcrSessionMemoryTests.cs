using GI_Subtitles.Services.Diagnostics;
using GI_Subtitles.Services.OCR;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class OcrSessionMemoryTests
    {
        /// <summary>Fast long rows must not cost the game its memory: a full or small PC keeps the slower rows.</summary>
        [TestMethod]
        [DataRow(8, true, 70u, 3, true, DisplayName = "8 GB, shared chip, room left: the fourth")]
        [DataRow(8, true, 70u, 4, false, DisplayName = "8 GB, shared chip: never a fifth")]
        [DataRow(8, true, 85u, 1, false, DisplayName = "8 GB, shared chip, nearly full: none")]
        [DataRow(16, true, 60u, 4, false, DisplayName = "16 GB, shared chip: never a fifth")]
        [DataRow(8, false, 60u, 4, false, DisplayName = "8 GB with a card of its own: never a fifth")]
        [DataRow(16, false, 70u, 5, true, DisplayName = "16 GB with a card of its own: the sixth")]
        [DataRow(16, false, 85u, 3, true, DisplayName = "16 GB with a card of its own, 85 % full: the fourth, as before")]
        [DataRow(16, false, 85u, 4, false, DisplayName = "16 GB with a card of its own, 85 % full: never a fifth")]
        [DataRow(16, false, 95u, 1, false, DisplayName = "16 GB with a card of its own, nearly full: none")]
        public void ARowWidthGetsItsOwnSession_OnlyWhileTheGameKeepsItsMemory(
            int gigabytes, bool sharesRam, uint loadPercent, int sessions, bool expected)
        {
            // Windows reports a little less than what is installed.
            ulong total = (ulong)(gigabytes * 0.97 * (1L << 30));
            var now = new MemoryStatus(total, total / 100 * (100 - loadPercent), total, loadPercent);
            Assert.AreEqual(expected, OcrSessionMemory.HasRoom(sessions, now, sharesRam));
        }
    }
}
