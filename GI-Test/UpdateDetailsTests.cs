using System.Linq;
using GI_Subtitles.Views.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    /// <summary>What the start's sync replaced is read back from its one-line-per-file summary.</summary>
    [TestClass]
    public class UpdateDetailsTests
    {
        [TestMethod]
        public void TheStartSummary_IsReadBackOneFilePerLine()
        {
            var updated = UpdateDetails.ParseSummary("starrail/PL\r\nstarrail/EN\nstarrail/PL").ToList();
            CollectionAssert.AreEqual(new[] { ("starrail", "PL"), ("starrail", "EN"), ("starrail", "PL") }, updated);
        }
    }
}
