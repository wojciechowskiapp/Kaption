// Pack building joins translations by ID. ZZZ upstream uses string keys while the graph and translations use numeric hashes.
// Run the real script to ensure a failed join cannot leave an empty pack ready for publication.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Text.Json;

namespace GI_Test
{
    [TestClass]
    public class TextMapKeySpaceTests
    {
        private const int EntryCount = 2000;   // comfortably over merge-textmap's 1000 floor

        private string _dir;
        private string _repoRoot;

        [TestInitialize]
        public void Setup()
        {
            _dir = Path.Combine(Path.GetTempPath(), "TextMapKeySpace_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            _repoRoot = FindRepoRoot();
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
        }

        private static string EnglishAt(int i) => $"Line number {i} spoken by somebody in a scene.";
        private static string PolishAt(int i) => $"Kwestia numer {i} wypowiedziana przez kogos w scenie.";

        // Numeric content hashes come from the ZZZ gamedata builder.
        private string WriteNumericKeyedEn()
        {
            var map = new Dictionary<string, string>();
            for (int i = 0; i < EntryCount; i++) map[(1_000_000 + i).ToString()] = EnglishAt(i);
            return Write("TextMapEN-numeric.json", map);
        }

        private string WriteNumericKeyedPl()
        {
            var map = new Dictionary<string, string>();
            for (int i = 0; i < EntryCount; i++) map[(1_000_000 + i).ToString()] = PolishAt(i);
            return Write("TextMapPL-numeric.json", map);
        }

        /// <summary>What ZenlessData ships. Same English text, different key space.</summary>
        private string WriteStringKeyedEn()
        {
            var map = new Dictionary<string, string>();
            for (int i = 0; i < EntryCount; i++)
                map[$"Main_Chat_Chapter01_{3_000_000 + i}_01"] = EnglishAt(i);
            return Write("TextMapEN-upstream.json", map);
        }

        private string Write(string name, Dictionary<string, string> map)
        {
            string p = Path.Combine(_dir, name);
            File.WriteAllText(p, JsonSerializer.Serialize(map), new UTF8Encoding(false));
            return p;
        }

        // Confirm a valid merge succeeds so unrelated script failures cannot satisfy the refusal test.
        [TestMethod]
        public void MergeTextMap_MatchingKeySpaces_WritesThePack()
        {
            string outPath = Path.Combine(_dir, "DictPL.json");
            var run = RunMerge(WriteNumericKeyedEn(), WriteNumericKeyedPl(), outPath);

            Assert.AreEqual(0, run.ExitCode,
                $"merge should succeed when both sides share a key space.\n{run.Output}");
            Assert.IsTrue(File.Exists(outPath), "merged pack must be written on success");

            var merged = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(outPath));
            Assert.AreEqual(EntryCount, merged.Count);
            // IDs are only join keys. The published pack uses English text as keys.
            Assert.AreEqual(PolishAt(7), merged[EnglishAt(7)]);
        }

        [TestMethod]
        public void MergeTextMap_MismatchedKeySpaces_RefusesAndWritesNothing()
        {
            string outPath = Path.Combine(_dir, "DictPL.json");
            var run = RunMerge(WriteStringKeyedEn(), WriteNumericKeyedPl(), outPath);

            Assert.AreNotEqual(0, run.ExitCode,
                "a zero-overlap join must fail the publish, not produce an empty pack");
            Assert.IsFalse(File.Exists(outPath),
                "REFUSING TO WRITE must actually refuse to write — the check used to run " +
                "after fs.writeFileSync, leaving the empty pack on disk for the next step");

            StringAssert.Contains(run.Output, "REFUSING TO WRITE");
            StringAssert.Contains(run.Output, "key space");
            StringAssert.Contains(run.Output, "Main_Chat_Chapter01_3000000_01",
                "the failure must show sample keys from both sides so the mismatch is visible");
        }

        // Mixing Genshin or Star Rail patches can also leave the two files with unrelated hashes.
        [TestMethod]
        public void MergeTextMap_IdsFromDifferentPatches_RefusesAndWritesNothing()
        {
            var shifted = new Dictionary<string, string>();
            for (int i = 0; i < EntryCount; i++) shifted[(9_000_000 + i).ToString()] = PolishAt(i);

            string outPath = Path.Combine(_dir, "DictPL.json");
            var run = RunMerge(WriteNumericKeyedEn(), Write("TextMapPL-shifted.json", shifted), outPath);

            Assert.AreNotEqual(0, run.ExitCode);
            Assert.IsFalse(File.Exists(outPath));
        }

        private sealed class RunOutcome
        {
            public int ExitCode;
            public string Output = "";
        }

        private RunOutcome RunMerge(string enPath, string inPath, string outPath)
        {
            string script = Path.Combine(_repoRoot, "tools", "merge-textmap.cjs");
            Assert.IsTrue(File.Exists(script), $"merge-textmap.cjs not found at {script}");

            var psi = new ProcessStartInfo("node")
            {
                WorkingDirectory = _repoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var a in new[] { script, "--en", enPath, "--in", inPath, "--out", outPath })
                psi.ArgumentList.Add(a);

            Process proc;
            try
            {
                proc = Process.Start(psi);
            }
            catch (Exception ex)
            {
                Assert.Inconclusive($"node is not on PATH, so the publish tools can't be exercised: {ex.Message}");
                throw;
            }

            using (proc)
            {
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit();
                return new RunOutcome { ExitCode = proc.ExitCode, Output = stdout + stderr };
            }
        }

        private static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "tools", "merge-textmap.cjs")))
                    return dir.FullName;
                dir = dir.Parent;
            }
            Assert.Inconclusive("Could not locate the repo root from the test output directory.");
            return null;
        }
    }
}
