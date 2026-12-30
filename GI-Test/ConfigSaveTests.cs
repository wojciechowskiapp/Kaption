using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Community;
using GI_Subtitles.Services.Update;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Velopack;
using AppConfig = GI_Subtitles.Core.Config.Config;

namespace GI_Test
{
    // A crash, power loss or forced updater stop must leave one complete settings file.
    [TestClass]
    [DoNotParallelize] // the settings file is one per test process
    public class ConfigSaveTests
    {
        private const string BlobKey = "ConfigSaveTests.Blob";

        [TestMethod]
        public void ClosingBeforeTheSliderSettlesSavesItsLatestValue()
        {
            const string key = "ConfigSaveTests.Slider";
            try
            {
                AppConfig.SetDeferred(key, 1);
                AppConfig.SetDeferred(key, 2);
                Assert.AreEqual(2, AppConfig.Get<int>(key));
                AppConfig.FlushPending();
                using var saved = JsonDocument.Parse(File.ReadAllText(AppConfig.SettingsFilePath));
                Assert.AreEqual(2, saved.RootElement.GetProperty(key).GetInt32());
            }
            finally { AppConfig.Remove(key); }
        }

        [TestMethod]
        public void SliderChangesReachDiskWithoutClosingSettings()
        {
            const string key = "ConfigSaveTests.Position";
            try
            {
                AppConfig.SetDeferred(key, 1);
                AppConfig.SetDeferred(key, 2);
                Assert.IsTrue(SpinWait.SpinUntil(() =>
                {
                    try
                    {
                        using var file = File.Open(AppConfig.SettingsFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var saved = JsonDocument.Parse(file);
                        return saved.RootElement.TryGetProperty(key, out var value) && value.GetInt32() == 2;
                    }
                    catch (IOException) { return false; } // not there yet, or being replaced right now
                }, TimeSpan.FromSeconds(5)));
            }
            finally { AppConfig.Remove(key); }
        }

        // A concurrent reader can see a truncated document during an in-place write.
        [TestMethod]
        public void Save_NeverExposesAPartialFile()
        {
            string file = AppConfig.SettingsFilePath;
            string blob = new string('x', 256 * 1024);
            int reads = 0, broken = 0;
            string firstBroken = null;
            bool stop = false;
            var reader = new Thread(() =>
            {
                while (!Volatile.Read(ref stop))
                {
                    string text;
                    try
                    {
                        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var sr = new StreamReader(stream);
                        text = sr.ReadToEnd();
                    }
                    catch (IOException) { continue; }
                    catch (UnauthorizedAccessException) { continue; }
                    reads++;
                    bool whole;
                    try { whole = JsonNode.Parse(text) is JsonObject; }
                    catch (JsonException) { whole = false; }
                    if (!whole)
                    {
                        broken++;
                        firstBroken ??= $"{text.Length} chars";
                    }
                }
            }) { IsBackground = true };
            reader.Start();
            try
            {
                for (int i = 0; i < 40; i++) AppConfig.Set(BlobKey, blob + i);
            }
            finally
            {
                Volatile.Write(ref stop, true);
                reader.Join();
                AppConfig.Remove(BlobKey);
            }
            Assert.IsTrue(reads > 0, "The reader never got the file open.");
            Assert.AreEqual(0, broken, $"{broken} of {reads} reads saw a partial Config.json (first: {firstBroken}).");
        }

        [TestMethod]
        public void Save_LeavesNoTempFiles_AndTheNewestValue()
        {
            const string key = "ConfigSaveTests.Value";
            try
            {
                for (int i = 0; i <= 5; i++) AppConfig.Set(key, i);
                string file = AppConfig.SettingsFilePath;
                var saved = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
                Assert.AreEqual(5, saved[key]!.GetValue<int>());
                string[] leftovers = Directory.GetFiles(Path.GetDirectoryName(file)!, Path.GetFileName(file) + ".*.tmp");
                Assert.AreEqual(0, leftovers.Length, string.Join(", ", leftovers));
            }
            finally { AppConfig.Remove(key); }
        }

        // Forced stops inside File.Replace left ~RF files in 11 of 40 update lab runs.
        // An unswapped Config.json.<id>.tmp can be the only copy. Preserve it outside the cleanup pattern.
        [TestMethod]
        public void Save_DeletesReplaceTemps_AndKeepsUnfinishedSavesAside()
        {
            using var dir = new ScratchFolder();
            string target = dir.Path("Config.json");
            File.WriteAllText(target, "{}");
            File.WriteAllText(target + "~RFa827003.TMP", "");
            File.WriteAllText(target + ".1a2b3c4d.tmp", "{\"Unfinished\":1}");
            File.WriteAllText(dir.Path("Other.json~RFa827004.TMP"), "");
            AtomicFile.WriteAllText(target, "{\"a\":1}");
            string[] names = Directory.GetFiles(dir.Root).Select(System.IO.Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            Assert.AreEqual(3, names.Length, string.Join(", ", names));
            Assert.AreEqual("Config.json", names[0]);
            StringAssert.StartsWith(names[1], "Config.json.unrestored-");
            Assert.AreEqual("{\"Unfinished\":1}", File.ReadAllText(dir.Path(names[1])));
            Assert.AreEqual("Other.json~RFa827004.TMP", names[2]);
        }

        // A lock can outlast recovery. Preserve the unfinished save even after the lock clears.
        [TestMethod]
        public void UnfinishedSave_ThatCannotBeRestored_IsNeverDeleted()
        {
            using var dir = new ScratchFolder();
            string target = dir.Path("Config.json");
            string onlyCopy = target + ".1a2b3c4d.tmp";
            File.WriteAllText(onlyCopy, "{\"Kept\":1}");
            using (new FileStream(onlyCopy, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.IsFalse(AtomicFile.RecoverInterruptedSave(target), "a held file cannot be restored");
                AtomicFile.WriteAllText(target, "{}");
            }
            AtomicFile.WriteAllText(target, "{\"After\":1}");
            string[] kept = Directory.GetFiles(dir.Root).Where(f => File.ReadAllText(f) == "{\"Kept\":1}").ToArray();
            Assert.AreEqual(1, kept.Length, "the unfinished save survives: " + string.Join(", ", Directory.GetFiles(dir.Root).Select(System.IO.Path.GetFileName)));
            StringAssert.StartsWith(System.IO.Path.GetFileName(kept[0]), "Config.json.unrestored-");
            Assert.AreEqual(0, Directory.GetFiles(dir.Root, "Config.json.*.tmp").Length, "no temp file is left");
        }

        // Defaults saved by a previous run can hide the only recoverable settings on restart.
        [TestMethod]
        public void UnfinishedSave_ThatCannotBeRestored_SurvivesARestart()
        {
            using var dir = new ScratchFolder();
            string target = dir.Path("Config.json");
            string onlyCopy = target + ".1a2b3c4d.tmp";
            File.WriteAllText(onlyCopy, "{\"Kept\":2}");
            using (new FileStream(onlyCopy, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.AreEqual(AtomicFile.RestoreResult.Unreadable, AtomicFile.RestoreInterruptedSave(target));
                AtomicFile.WriteAllText(target, "{}");
            }
            AtomicFile.WriteAllText(target, "{\"After\":1}");
            string[] kept = Directory.GetFiles(dir.Root).Where(f => File.ReadAllText(f) == "{\"Kept\":2}").ToArray();
            Assert.AreEqual(1, kept.Length, "the unfinished save survives the restart: " + string.Join(", ", Directory.GetFiles(dir.Root).Select(System.IO.Path.GetFileName)));
            StringAssert.StartsWith(System.IO.Path.GetFileName(kept[0]), "Config.json.unrestored-");
        }

        // A lock can prevent renaming a damaged Config.json. Save the readable bytes as .bad.
        [TestMethod]
        public void ReadSettings_KeepsACopy_WhenTheBrokenFileCannotBeMoved()
        {
            using var dir = new ScratchFolder();
            string target = dir.Path("Config.json");
            File.WriteAllText(target, "{\"Game\": \"WuWa\", \"Volu");
            var into = new Dictionary<string, JsonNode>();
            using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.AreEqual(AppConfig.LoadOutcome.Broken, AppConfig.ReadSettings(target, true, into, new object()));
            Assert.AreEqual("{\"Game\": \"WuWa\", \"Volu", File.ReadAllText(target + ".bad"));
            AtomicFile.WriteAllText(target, "{}");
            Assert.AreEqual("{\"Game\": \"WuWa\", \"Volu", File.ReadAllText(target + ".bad"), "a later save leaves the copy");
        }

        [TestMethod]
        public void ReadSettings_RetriesABriefHold_ThenStartsFromDefaultsAndKeepsTheFile()
        {
            using var dir = new ScratchFolder();
            string target = dir.Path("Config.json");
            string onlyCopy = target + ".1a2b3c4d.tmp";
            File.WriteAllText(onlyCopy, "{\"Game\":\"ZZZ\"}");
            var into = new Dictionary<string, JsonNode>();
            var brief = new FileStream(onlyCopy, FileMode.Open, FileAccess.Read, FileShare.None);
            using (var release = new Timer(_ => brief.Dispose(), null, 50, Timeout.Infinite))
                Assert.AreEqual(AppConfig.LoadOutcome.Loaded, AppConfig.ReadSettings(target, true, into, new object()), "a brief hold is waited out");
            Assert.AreEqual("ZZZ", into["Game"]!.GetValue<string>());

            File.Delete(target);
            File.WriteAllText(onlyCopy, "{\"Game\":\"WuWa\"}");
            into.Clear();
            using (new FileStream(onlyCopy, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.AreEqual(AppConfig.LoadOutcome.Unrestored, AppConfig.ReadSettings(target, true, into, new object()));
            Assert.AreEqual(0, into.Count, "settings start from defaults");
            Assert.IsTrue(File.Exists(onlyCopy), "the unfinished save is kept");
        }

        // A scanner can block renaming while still allowing recovery by copying.
        [TestMethod]
        public void ReadSettings_RestoresByCopy_WhenOnlyTheRenameIsBlocked()
        {
            using var dir = new ScratchFolder();
            string target = dir.Path("Config.json");
            File.WriteAllText(target + ".1a2b3c4d.tmp", "{\"Game\":\"WuWa\"}");
            var into = new Dictionary<string, JsonNode>();
            using (new FileStream(target + ".1a2b3c4d.tmp", FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.AreEqual(AppConfig.LoadOutcome.Loaded, AppConfig.ReadSettings(target, true, into, new object()));
            Assert.AreEqual("WuWa", into["Game"]!.GetValue<string>());
            Assert.AreEqual("{\"Game\":\"WuWa\"}", File.ReadAllText(target));
        }

        [TestMethod]
        public void ReadSettings_KeepsAFileThatDoesNotParse()
        {
            using var dir = new ScratchFolder();
            string target = dir.Path("Config.json");
            File.WriteAllText(target, "{\"Game\": \"ZZZ\", \"Volu");
            var into = new Dictionary<string, JsonNode>();
            Assert.AreEqual(AppConfig.LoadOutcome.SetAside, AppConfig.ReadSettings(target, true, into, new object()));
            Assert.IsFalse(File.Exists(target));
            Assert.AreEqual("{\"Game\": \"ZZZ\", \"Volu", File.ReadAllText(target + ".bad"));

            File.WriteAllText(target, "");
            Assert.AreEqual(AppConfig.LoadOutcome.Broken, AppConfig.ReadSettings(target, true, into, new object()), "an empty file holds nothing to keep");
            Assert.IsTrue(File.Exists(target));
        }

        // If a lock outlasts retries, this run must never overwrite unread settings with defaults.
        [TestMethod]
        public void HeldSettingsFile_IsNeverReplaced_InThatRun()
        {
            using var dir = new ScratchFolder();
            string target = dir.Path("Config.json");
            const string players = "{\"Game\":\"ZZZ\",\"UILang\":\"pl-PL\"}";
            File.WriteAllText(target, players);
            string legacy = dir.Path("legacy-Config.json");
            File.WriteAllText(legacy, "{\"SetupCompleted\":true}");
            var store = new SettingsStore(target);
            using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.AreEqual(AppConfig.LoadOutcome.Unreadable, store.Load(legacyFile: legacy));
            Assert.AreEqual(0, store.Values.Count, "the run starts from defaults, an older build's file included");
            Assert.IsTrue(store.WritesHeld);

            store.Values["Game"] = JsonValue.Create("Genshin");
            Assert.IsFalse(store.Save(), "a save in this run writes nothing");
            Assert.AreEqual(players, File.ReadAllText(target), "the player's file is untouched");

            var next = new SettingsStore(target);
            Assert.AreEqual(AppConfig.LoadOutcome.Loaded, next.Load(), "the next start reads it");
            Assert.AreEqual("ZZZ", next.Values["Game"]!.GetValue<string>());
        }

        // File.Exists can report false on access denied. Only a read distinguishes denial from a missing file.
        [TestMethod]
        public void DeniedSettingsFile_IsNeverWrittenOver()
        {
            using var dir = new ScratchFolder();
            string target = dir.Path("Config.json");
            const string players = "{\"Game\":\"StarRail\"}";
            File.WriteAllText(target, players);
            var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
            var fileRule = new System.Security.AccessControl.FileSystemAccessRule(me,
                System.Security.AccessControl.FileSystemRights.ReadData | System.Security.AccessControl.FileSystemRights.ReadAttributes,
                System.Security.AccessControl.AccessControlType.Deny);
            var dirRule = new System.Security.AccessControl.FileSystemAccessRule(me,
                System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny);
            var file = new FileInfo(target);
            var folder = new DirectoryInfo(dir.Root);
            var store = new SettingsStore(target);
            var fileAcl = file.GetAccessControl();
            fileAcl.AddAccessRule(fileRule);
            file.SetAccessControl(fileAcl);
            var dirAcl = folder.GetAccessControl();
            dirAcl.AddAccessRule(dirRule);
            folder.SetAccessControl(dirAcl);
            try
            {
                Assert.AreNotEqual(AppConfig.LoadOutcome.Missing, store.Load());
                Assert.IsTrue(store.WritesHeld);
            }
            finally
            {
                dirAcl = folder.GetAccessControl();
                dirAcl.RemoveAccessRule(dirRule);
                folder.SetAccessControl(dirAcl);
                fileAcl = file.GetAccessControl();
                fileAcl.RemoveAccessRule(fileRule);
                file.SetAccessControl(fileAcl);
            }
            Assert.IsFalse(store.Save());
            Assert.AreEqual(players, File.ReadAllText(target));
        }

        // If even a backup fails, preserve the damaged original.
        [TestMethod]
        public void DamagedFile_ThatCannotBeKeptAside_IsNotWrittenOver()
        {
            using var dir = new ScratchFolder();
            string target = dir.Path("Config.json");
            const string damaged = "{\"Game\": \"ZZZ\", \"Volu";
            File.WriteAllText(target, damaged);
            Directory.CreateDirectory(target + ".bad"); // the copy's name is taken by a folder: neither the move nor the copy lands
            var store = new SettingsStore(target);
            Assert.AreEqual(AppConfig.LoadOutcome.NotKept, store.Load());
            store.Values["Game"] = JsonValue.Create("Genshin");
            Assert.IsFalse(store.Save());
            Assert.AreEqual(damaged, File.ReadAllText(target));
        }

        [TestMethod]
        public void UnwritableFolder_DoesNotStopTheStart_AndALaterSaveLands()
        {
            using var dir = new ScratchFolder();
            var folder = Directory.CreateDirectory(dir.Path("Kaption"));
            string target = System.IO.Path.Combine(folder.FullName, "Config.json");
            var store = new SettingsStore(target);
            using (new NoNewFiles(folder))
            {
                Assert.AreEqual(AppConfig.LoadOutcome.Missing, store.Load());
                Assert.IsFalse(store.WritesHeld, "nothing was there to protect");
                store.Values["Game"] = JsonValue.Create("WuWa");
                Assert.IsFalse(store.Save());
            }
            Assert.IsTrue(store.Save(), "the next save tries again");
            Assert.AreEqual("WuWa", JsonNode.Parse(File.ReadAllText(target))!["Game"]!.GetValue<string>());
        }

        [TestMethod]
        public void ASliderMovedJustBeforeAFailedSave_IsStillWrittenAtTheExit()
        {
            using var dir = new ScratchFolder();
            var folder = Directory.CreateDirectory(dir.Path("Kaption"));
            string target = System.IO.Path.Combine(folder.FullName, "Config.json");
            var store = new SettingsStore(target);
            using (new NoNewFiles(folder))
            {
                store.Load();
                store.SetDeferred("Size", JsonValue.Create(28));
                Assert.IsFalse(store.Save(), "another setting, saved at once");
            }
            store.FlushPending();
            Assert.AreEqual(28, JsonNode.Parse(File.ReadAllText(target))!["Size"]!.GetValue<int>());
        }

        // A sync tool can create a file after startup. Never overwrite settings this run hasn't read.
        [TestMethod]
        public void AFileThatAppearsWhileTheFolderIsUnwritable_IsKept()
        {
            using var dir = new ScratchFolder();
            var folder = Directory.CreateDirectory(dir.Path("Kaption"));
            string target = System.IO.Path.Combine(folder.FullName, "Config.json");
            var store = new SettingsStore(target);
            using (new NoNewFiles(folder))
                Assert.AreEqual(AppConfig.LoadOutcome.Missing, store.Load());
            const string theirs = "{\"Game\":\"ZZZ\"}";
            File.WriteAllText(target, theirs);
            store.Values["Game"] = JsonValue.Create("Genshin");
            Assert.IsFalse(store.Save());
            Assert.IsTrue(store.WritesHeld);
            Assert.AreEqual(theirs, File.ReadAllText(target));
        }

        private sealed class NoNewFiles : IDisposable
        {
            private readonly DirectoryInfo _folder;
            private readonly System.Security.AccessControl.FileSystemAccessRule _rule = new(
                System.Security.Principal.WindowsIdentity.GetCurrent().User!,
                System.Security.AccessControl.FileSystemRights.CreateFiles, System.Security.AccessControl.AccessControlType.Deny);

            public NoNewFiles(DirectoryInfo folder)
            {
                _folder = folder;
                var acl = folder.GetAccessControl();
                acl.AddAccessRule(_rule);
                folder.SetAccessControl(acl);
            }

            public void Dispose()
            {
                var acl = _folder.GetAccessControl();
                acl.RemoveAccessRule(_rule);
                _folder.SetAccessControl(acl);
            }
        }

        [TestMethod]
        public void Restore_SkipsAnUnfinishedSaveThatDoesNotParse()
        {
            using var dir = new ScratchFolder();
            string target = dir.Path("Config.json");
            string older = target + ".0badf00d.tmp", newer = target + ".1a2b3c4d.tmp";
            File.WriteAllText(older, "{\"Game\":\"ZZZ\"}");
            File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddMinutes(-5));
            File.WriteAllText(newer, "{\"Game\":\"Wu");
            var into = new Dictionary<string, JsonNode>();
            Assert.AreEqual(AppConfig.LoadOutcome.Loaded, AppConfig.ReadSettings(target, true, into, new object()));
            Assert.AreEqual("ZZZ", into["Game"]!.GetValue<string>());
            Assert.AreEqual("{\"Game\":\"ZZZ\"}", File.ReadAllText(target));

            File.Delete(target);
            foreach (string f in Directory.GetFiles(dir.Root)) File.Delete(f);
            File.WriteAllText(newer, "{\"Game\":\"Wu");
            into.Clear();
            Assert.AreEqual(AppConfig.LoadOutcome.Missing, AppConfig.ReadSettings(target, true, into, new object()), "nothing whole to restore");
            Assert.IsFalse(File.Exists(target));
            Assert.AreEqual("{\"Game\":\"Wu", File.ReadAllText(newer), "the half-written save is left as it is");
        }

        // Another instance can restore the file between the existence check and the first write.
        [TestMethod]
        public void AFileThatAppearsDuringTheLoad_IsReadNotReplaced()
        {
            using var dir = new ScratchFolder();
            string target = dir.Path("Config.json");
            const string restored = "{\"Game\":\"WuWa\"}";
            File.WriteAllText(target, restored);
            Assert.AreEqual(AtomicFile.RestoreResult.AlreadyThere, AtomicFile.RestoreInterruptedSave(target, AppConfig.IsSettingsDocument));
            Assert.IsFalse(AtomicFile.TryCreate(target, "{}"), "the load's first write is create-only");
            Assert.AreEqual(restored, File.ReadAllText(target));
            Assert.AreEqual(0, Directory.GetFiles(dir.Root).Length - 1, "no staged file is left");
            Assert.IsFalse(AtomicFile.SetAside(dir.Path("gone.json")), "set aside only once it is really moved");
        }

        [TestMethod]
        public void KeptAsideCopies_AreBounded_ToTheNewest()
        {
            using var dir = new ScratchFolder();
            string target = dir.Path("Config.json");
            DateTime start = DateTime.UtcNow.AddHours(-1);
            string players = dir.Path("Config.json.before-repair.bad"); // a name Kaption never makes: never pruned
            File.WriteAllText(players, "mine");
            File.SetLastWriteTimeUtc(players, start.AddDays(-1));
            const int made = 6;
            for (int i = 0; i < made; i++)
            {
                File.WriteAllText(target, "{\"broken\": " + i);
                File.SetLastWriteTimeUtc(target, start.AddMinutes(i));
                Assert.IsTrue(AtomicFile.SetAside(target), "set aside " + i);
            }
            Assert.AreEqual("mine", File.ReadAllText(players));
            File.Delete(players);
            string[] kept = Directory.GetFiles(dir.Root, "Config.json*.bad").Select(File.ReadAllText).OrderBy(t => t, StringComparer.Ordinal).ToArray();
            string[] newest = Enumerable.Range(made - AtomicFile.KeptAsideCopies, AtomicFile.KeptAsideCopies)
                .Select(i => "{\"broken\": " + i).ToArray();
            CollectionAssert.AreEqual(newest, kept, string.Join(" | ", kept));
        }

        private sealed class ScratchFolder : IDisposable
        {
            public string Root { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "kaption-tests", "config-" + Guid.NewGuid().ToString("N"));
            public ScratchFolder() => Directory.CreateDirectory(Root);
            public string Path(string name) => System.IO.Path.Combine(Root, name);
            public void Dispose() { try { Directory.Delete(Root, recursive: true); } catch (IOException) { } }
        }

        // Both UI and background readers save settings.
        [TestMethod]
        public void ConcurrentSaves_AllSucceed_AndTheFileHoldsEveryKey()
        {
            string[] keys = Enumerable.Range(0, 8).Select(i => "ConfigSaveTests.Thread" + i).ToArray();
            try
            {
                var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
                var threads = keys.Select(k => new Thread(() =>
                {
                    try { for (int i = 0; i < 25; i++) AppConfig.Set(k, i); }
                    catch (Exception ex) { errors.Enqueue(ex); }
                })).ToList();
                threads.ForEach(t => t.Start());
                threads.ForEach(t => t.Join());
                Assert.IsTrue(errors.IsEmpty, string.Join(Environment.NewLine, errors.Select(e => e.Message)));
                var saved = JsonNode.Parse(File.ReadAllText(AppConfig.SettingsFilePath))!.AsObject();
                foreach (string k in keys) Assert.AreEqual(24, saved[k]!.GetValue<int>(), k);
            }
            finally { foreach (string k in keys) AppConfig.Remove(k); }
        }
    }

    // The E2E locator must work without an installation or an open log.
    [TestClass]
    public class VelopackStartupTests
    {
        [TestMethod]
        public void E2EMode_GetsTheUninstalledLocator_EverythingElseVelopacksOwn()
        {
            Assert.IsInstanceOfType(VelopackStartup.LocatorFor(e2eMode: true), typeof(UninstalledVelopackLocator));
            Assert.IsNull(VelopackStartup.LocatorFor(e2eMode: false), "A shipped build must keep Velopack's own locator.");
        }

        [TestMethod]
        public void UninstalledLocator_IsNotInstalled_ForTheUpdateManager()
        {
            var locator = new UninstalledVelopackLocator();
            Assert.IsNull(locator.CurrentlyInstalledVersion);
            Assert.IsNull(locator.PackagesDir);
            Assert.AreEqual(0, locator.GetLocalPackages().Count);
            var manager = new UpdateManager("http://127.0.0.1:9/feed/", null, locator);
            Assert.IsFalse(manager.IsInstalled);
            Assert.IsNotNull(locator.Process);
        }
    }
}
