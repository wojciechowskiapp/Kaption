using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using GI_Subtitles.Services.OCR.Classification;
using GI_Subtitles.Services.Translation;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PaddleOCRSharp;

namespace GI_Test
{
    /// <summary>
    /// Arknights: Endfield painted „Job Rusher” for 0.45 s while a new line typed in (endfield-169-npc-job-rusher,
    /// 30.10 s and 39.90 s). The boxes are the recorded OCR reads of those frames. The geometry classifier keeps the
    /// name row in the body until the body outgrows it, and the pack holds the quoted name as a key of its own, which
    /// the matcher accepts as the read's first line.
    /// </summary>
    [TestClass]
    public class SpeakerRowGhostTests
    {
        private const string Name = "\"Job Rusher\"";
        private const string NamePl = "„Job Rusher”";
        private const string OurLady = "Our Lady keeps saying, \"That silly dolt probably never took a break after awakening. That means no mountain hiking for now!\"";
        private const string OurLadyPl = "Nasza pani ciągle powtarza: „To niemądre…”";
        private const string Sample = "It's alright. I only just arrived as well.";
        private const string SamplePl = "Nic się nie stało. Też dopiero co dotarłam.";

        private readonly List<string> _tempDirs = new List<string>();

        [TestCleanup]
        public void Cleanup()
        {
            foreach (string dir in _tempDirs)
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
                catch { /* best-effort */ }
            }
        }

        [TestMethod]
        [DataRow(591.22f, 119.42f, 158.76001f, 36.95999f, "Our Lady keeps s", 75.720566f, 174.59196f, 218.13301f, 39.56964f, DisplayName = "frame 602, 30.10 s")]
        [DataRow(593.6f, 120.399994f, 155.40002f, 33.600006f, "She just wants you to ca", 217.67001f, 178.06522f, 296.86087f, 32.92862f, DisplayName = "frame 798, 39.90 s")]
        public void SpeakerName_AboveABodyStillTyping_IsNotPainted(
            float nx, float ny, float nw, float nh, string body, float bx, float by, float bw, float bh)
        {
            var read = GeometryTextBlockClassifier.Instance.Classify(null, new List<TextBlock>
            {
                Block(Name, nx, ny, nw, nh),
                Block(body, bx, by, bw, bh),
            });
            Assert.AreEqual(0, read.NpcBlocks.Count, "precondition: the body is still narrower than the name row");

            var engine = LoadEngine();
            var corpus = new Dictionary<string, string> { [Name] = NamePl, [OurLady] = OurLadyPl };
            using var matcher = new OptimizedMatcher(corpus, "EN");

            var shown = new SubtitleResolver().Resolve(read.DialogueText, read.NpcName, engine, matcher, corpus);

            Assert.AreNotEqual(NamePl, shown.Content, "painted the speaker's name as the line");
            Assert.AreNotEqual(Name, shown.Key);
        }

        [TestMethod]
        [DataRow("Yes.", "Yes.", "Tak.", DisplayName = "a whole reply")]
        [DataRow("Got it. Le", "Got it. Leave it to me.", "Jasne. Zostaw to mnie.", DisplayName = "the only line that starts so")]
        public void ShortReplyUnderASpeakerName_IsPainted(string read, string line, string linePl)
        {
            // About as wide as the name above it, so the classifier cannot tell the two rows apart.
            var split = GeometryTextBlockClassifier.Instance.Classify(null, new List<TextBlock>
            {
                Block("Perlica", 612f, 119f, 116f, 37f),
                Block(read, 641f, 175f, 60f, 37f),
            });
            Assert.AreEqual(0, split.NpcBlocks.Count, "precondition: the name is still in the body");

            var engine = LoadEngine();
            var corpus = new Dictionary<string, string> { [line] = linePl, [Name] = NamePl, [OurLady] = OurLadyPl };
            using var matcher = new OptimizedMatcher(corpus, "EN");

            Assert.AreEqual(linePl, new SubtitleResolver().Resolve(split.DialogueText, split.NpcName, engine, matcher, corpus).Content);
        }

        [TestMethod]
        public void LineAboveMoreRows_IsStillPainted()
        {
            // The dialogue above a choice list: its first row is a whole line, not a name.
            var engine = LoadEngine();
            var corpus = new Dictionary<string, string> { [Sample] = SamplePl, [Name] = NamePl };
            using var matcher = new OptimizedMatcher(corpus, "EN");

            var shown = new SubtitleResolver().Resolve(Sample + "\nWhat brings you here?\nLet's go.", "", engine, matcher, corpus);

            Assert.AreEqual(SamplePl, shown.Content);
        }

        [TestMethod]
        public void NameSaidAsAWholeLine_IsStillPainted()
        {
            const string shout = "Perlica!";
            var engine = LoadEngine();
            var corpus = new Dictionary<string, string> { [shout] = "Perlico!" };
            using var matcher = new OptimizedMatcher(corpus, "EN");

            Assert.AreEqual("Perlico!", new SubtitleResolver().Resolve(shout, "", engine, matcher, corpus).Content);
        }

        [TestMethod]
        public void NameSaidAboveAChoiceList_WithTheSpeakerSplitOff_IsStillPainted()
        {
            // The classifier already took the speaker's row out, so the body's first row is speech. A longer row under so
            // short a one reads as the line, with an answer above it (OptimizedMatcher.FirstRows).
            const string shout = "Perlica!";
            var engine = LoadEngine();
            var corpus = new Dictionary<string, string> { [shout] = "Perlico!" };
            using var matcher = new OptimizedMatcher(corpus, "EN");

            var shown = new SubtitleResolver().Resolve(shout + "\nYes?", "Job Rusher", engine, matcher, corpus);

            Assert.AreEqual("Perlico!", shown.Content);
        }

        [TestMethod]
        public void ReadBeforeTheDialogueDataLoads_IsCheckedAgainOnceItHas()
        {
            const string read = Name + "\nOur Lady keeps s";
            var engine = new NormalizedDialogueContext();
            var corpus = new Dictionary<string, string> { [Name] = NamePl, [OurLady] = OurLadyPl };
            using var matcher = new OptimizedMatcher(corpus, "EN");
            var resolver = new SubtitleResolver();
            resolver.Resolve(read, "", engine, matcher, corpus);

            string dir = WriteBundle();
            engine.Load(dir, Path.Combine(dir, "TextMapEN.json"));
            var shown = resolver.Resolve(read, "", engine, matcher, corpus);

            Assert.AreNotEqual(NamePl, shown.Content, "a hit remembered before the speakers were known");
        }

        [TestMethod]
        public void IsSpeakerName_ComparesTheWholeName()
        {
            var engine = LoadEngine();

            Assert.IsTrue(engine.IsSpeakerName(Name));
            Assert.IsTrue(engine.IsSpeakerName("Job Rusher"), "quotes and case are not part of the name");
            Assert.IsTrue(engine.IsSpeakerName("Perlica"));
            Assert.IsFalse(engine.IsSpeakerName("Job"), "the first word alone is not the name");
            Assert.IsFalse(engine.IsSpeakerName("Perlica, wait!"));
            Assert.IsFalse(engine.IsSpeakerName(OurLady));
            Assert.IsFalse(new NormalizedDialogueContext().IsSpeakerName(Name), "nothing loaded, nothing known");
        }

        private static TextBlock Block(string text, float x, float y, float w, float h) => new TextBlock
        {
            Text = text,
            BoxPoints = new[] { new PointF(x, y), new PointF(x + w, y), new PointF(x + w, y + h), new PointF(x, y + h) },
        };

        /// <summary>A graph of two lines and the bundle's speaker table, names resolved through TextMapEN as the
        /// Endfield builder writes them (the quoted name is the game's own text).</summary>
        private NormalizedDialogueContext LoadEngine()
        {
            string dir = WriteBundle();
            var engine = new NormalizedDialogueContext();
            engine.Load(dir, Path.Combine(dir, "TextMapEN.json"));
            return engine;
        }

        private string WriteBundle()
        {
            string dir = Path.Combine(Path.GetTempPath(), "SpeakerRowGhostTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _tempDirs.Add(dir);

            var graph = new Dictionary<string, object>
            {
                ["1"] = new { h = 1, nh = 0, n = Array.Empty<long>(), rt = "TALK_ROLE_NPC", ri = "job-rusher" },
                ["2"] = new { h = 2, nh = 0, n = Array.Empty<long>(), rt = "TALK_ROLE_NPC", ri = "perlica" },
            };
            var textMap = new Dictionary<string, string> { ["1"] = OurLady, ["2"] = Sample, ["901"] = Name, ["902"] = "Perlica" };
            var npcNames = new Dictionary<string, ulong> { ["job-rusher"] = 901, ["perlica"] = 902 };
            File.WriteAllText(Path.Combine(dir, "DialogGraph.json"), System.Text.Json.JsonSerializer.Serialize(graph));
            File.WriteAllText(Path.Combine(dir, "TextMapEN.json"), System.Text.Json.JsonSerializer.Serialize(textMap));
            File.WriteAllText(Path.Combine(dir, "NpcNames.json"), System.Text.Json.JsonSerializer.Serialize(npcNames));
            return dir;
        }
    }
}
