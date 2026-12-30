using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    // Public checkouts use copies of site data in GI-Test/Fixtures. Compare both copies when the originals are available.
    internal static class SharedFixture
    {
        public static string Read(string repoRelativePath, string fixtureFileName)
        {
            string root = RenderTestKit.RepoRoot() ?? throw new AssertInconclusiveException("Repository root not found.");
            string original = Path.Combine(root, repoRelativePath.Replace('/', Path.DirectorySeparatorChar));
            string copy = Path.Combine(root, "GI-Test", "Fixtures", fixtureFileName);
            bool hasOriginal = File.Exists(original), hasCopy = File.Exists(copy);
            if (!hasOriginal && !hasCopy)
                throw new AssertInconclusiveException($"Neither {repoRelativePath} nor GI-Test/Fixtures/{fixtureFileName} is present.");
            string text = File.ReadAllText(hasOriginal ? original : copy);
            if (hasOriginal && hasCopy)
            {
                Assert.AreEqual(text, File.ReadAllText(copy),
                    $"GI-Test/Fixtures/{fixtureFileName} drifted from {repoRelativePath}: copy the file over it.");
            }
            return text;
        }
    }
}
