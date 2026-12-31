using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using GI_Subtitles.Services.OCR;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;
using PaddleOCRSharp;

namespace GI_Test
{
    // DirectML optimizes the first detector shape in a session. Selecting an area after warm-up
    // can leave detection on the slow path until the session is rebuilt.
    [TestClass]
    [DoNotParallelize]
    public class OcrDetectorShapeTests
    {
        [TestMethod]
        public void EveryMissedWidthGetsATurnAfterMemoryRecovers()
        {
            int asked = 0;
            using var engine = NewEngine(false, 0, _ => { asked++; return false; });
            typeof(PaddleOCREngine).GetProperty(nameof(engine.IsUsingGpu)).SetValue(engine, true);
            Assert.IsFalse(engine.PrepareWidth(640));
            Assert.IsFalse(engine.PrepareWidth(960));
            Assert.AreEqual(1, asked, "preparation should back off while memory is low");

            var waiting = new PaddleOCREngine.PendingWidths();
            waiting.Miss(640);
            waiting.Refused(100);
            foreach (int width in new[] { 1920, 960, 1280, 1600, 960 }) waiting.Miss(width);
            Assert.AreEqual(0, waiting.Next(101));
            long now = 100 + (long)PaddleOCREngine.SessionRoomRetry.TotalMilliseconds;
            int first = waiting.Next(now);
            Assert.AreNotEqual(0, first);
            waiting.Failed(first, now);
            var ready = new System.Collections.Generic.List<int>();
            while (ready.Count < 5 && waiting.Next(now) is > 0 and var next)
            {
                ready.Add(next);
                waiting.Ready(next);
            }
            CollectionAssert.AreEquivalent(new[] { 640, 960, 1280, 1600, 1920 }, ready.Append(first).ToArray());
            for (int i = 0; i < 10; i++)
            {
                now += 300_000;
                Assert.AreEqual(first, waiting.Next(now), "even repeated construction failures can recover");
                waiting.Failed(first, now);
                Assert.AreEqual(0, waiting.Next(now + 1), "no retry on the next frame");
            }
        }

        // Star Rail's area at 1080p becomes 960x160 at the detector; an engine loaded with no area warms 960x224.
        private static readonly Size StarRail1080 = new(1344, 216);

        [TestMethod]
        public void DetectorInputShape_IsWhatTheDetectorsResizeAndPadProduce()
        {
            // A bad shape prediction can force a rebuild on every change or prevent one entirely.
            Size[] frames =
            {
                StarRail1080, new(1536, 312), new(1420, 290), new(1777, 332), new(2005, 332), new(2019, 379),
                new(1582, 315), new(3840, 850), new(1920, 1080), new(400, 60), new(960, 224), new(300, 900),
                new(1001, 101), new(2560, 405), new(1280, 47),
            };
            foreach (Size frame in frames)
            {
                using var image = new Mat(frame.Height, frame.Width, MatType.CV_8UC3, Scalar.All(0));
                using Mat resized = PaddleOCREngine.ResizeImage(image, 960);
                using Mat padded = PaddleOCREngine.PadTo32(resized);
                Assert.AreEqual(padded.Size(), PaddleOCREngine.DetectorInputShape(frame, 960), frame.ToString());
            }
        }

        [TestMethod]
        public void RebuildDetector_FollowsANewAreaShape_AndTheEngineStillReads()
        {
            using PaddleOCREngine engine = NewEngine(useGpu: false, gpuId: 0);
            engine.WarmUp(TimeSpan.FromSeconds(45), null);
            Assert.AreEqual(new Size(960, 224), engine.DetectorShape);
            Assert.IsFalse(engine.NeedsDetectorFor(StarRail1080), "the processor has no per-shape slow path");

            Assert.IsTrue(engine.RebuildDetector(StarRail1080, TimeSpan.FromSeconds(30)));
            Assert.AreEqual(new Size(960, 160), engine.DetectorShape);
            Assert.AreEqual(true, OcrReadProbe.TryRead(engine, StarRail1080, TimeSpan.FromSeconds(30)));
        }

        // Run GPU checks alone with KAPTION_TEST_DIRECTML=1.
        [TestMethod]
        [TestCategory("DirectML")]
        public void DirectML_AnAreaOfAnotherShape_ReadsAsFastAsTheWarmedOneOnceTheDetectorIsRebuilt()
        {
            if (!DirectMLTestSupport.TryEnable(out string why)) Assert.Inconclusive(why);
            OcrAdapterChoice choice = OcrAdapterSelector.ChooseForThisProcess();

            using PaddleOCREngine engine = NewEngine(useGpu: true, choice.Index);
            Assert.IsTrue(engine.IsUsingGpu);
            engine.WarmUp(TimeSpan.FromSeconds(30), null);
            Assert.IsTrue(engine.NeedsDetectorFor(StarRail1080));
            Assert.IsFalse(engine.NeedsDetectorFor(new Size(1536, 312)), "Genshin's area is the warmed shape");
            double before = MedianReadMs(engine, StarRail1080);

            var rebuild = Stopwatch.StartNew();
            Assert.IsTrue(engine.PrepareDetectorFor(StarRail1080, TimeSpan.FromSeconds(10)));
            Console.WriteLine($"rebuild took {rebuild.ElapsedMilliseconds} ms (reads wait for it)");
            Assert.IsFalse(engine.NeedsDetectorFor(StarRail1080));
            double after = MedianReadMs(engine, StarRail1080);

            using PaddleOCREngine warmedOnArea = NewEngine(useGpu: true, choice.Index);
            warmedOnArea.WarmUp(TimeSpan.FromSeconds(30), StarRail1080);
            double reference = MedianReadMs(warmedOnArea, StarRail1080);

            Console.WriteLine($"median read of {StarRail1080.Width}x{StarRail1080.Height}: before the rebuild " +
                              $"{before:F1} ms, after {after:F1} ms, an engine warmed on it {reference:F1} ms");
            Assert.IsTrue(after < before / 2, $"after {after:F1} ms, before {before:F1} ms");
        }

        // DirectML optimizes one shape per session. A long row outside the first four widths took 60 ms
        // instead of 10 ms until restart.
        [TestMethod]
        [TestCategory("DirectML")]
        public void DirectML_RowsOfEveryWidth_ReadFast_WithTheTextOfTheirFirstSlowRead()
        {
            if (!DirectMLTestSupport.TryEnable(out string why)) Assert.Inconclusive(why);
            bool room = false;
            int asked = 0;
            using PaddleOCREngine engine = NewEngine(
                useGpu: true, OcrAdapterSelector.ChooseForThisProcess().Index, _ => { asked++; return room; });
            Assert.IsTrue(engine.IsUsingGpu);
            engine.WarmUp(TimeSpan.FromSeconds(30), null);

            // Avoid repeating the memory check on all 31 reads if the PC is full.
            ReadRows(engine, 640);
            Assert.IsTrue(asked is 1 or 2, $"asked {asked} times");
            Assert.IsFalse(engine.PrepareWidth(1600), "nothing is built without memory to spare");
            room = true;
            System.Threading.Thread.Sleep(PaddleOCREngine.SessionRoomRetry);
            Assert.IsTrue(engine.PrepareWidth(1600)); // as before the first line of a dialogue
            int ready = asked;
            ReadRows(engine, 1600);
            Assert.AreEqual(ready, asked, "the first row of a prepared width builds nothing");

            (double slow, _, _) = ReadRows(engine, 2880); // too long for a session of its own
            foreach (int width in new[] { 320, 640, 960, 1280, 1600, 1920 })
            {
                (double fast, string first, string last) = ReadRows(engine, width);
                Console.WriteLine($"{width}: {fast:F1} ms, a row without its own session {slow:F1} ms, \"{last}\"");
                Assert.AreEqual(first, last, $"width {width}");
                Assert.IsTrue(fast < slow / 2, $"width {width}: {fast:F1} ms against {slow:F1} ms");
            }
        }

        // Compare the first read with the median of 30 reads after the width gets its own session.
        private static (double MedianMs, string First, string Last) ReadRows(PaddleOCREngine engine, int width)
        {
            using var row = new Mat(48, width - 10, MatType.CV_8UC3, Scalar.All(40));
            string text = string.Concat(System.Linq.Enumerable.Repeat("The wind is blowing hard tonight ", 8))[..(width / 21)];
            Cv2.PutText(row, text, new Point(6, 33), HersheyFonts.HersheySimplex, 0.95, Scalar.White, 2, LineTypes.AntiAlias);
            Assert.IsTrue(engine.TryRecognizeLine(row, out string first, out _));
            System.Threading.Thread.Sleep(1000);

            string last = null;
            var times = new double[30];
            for (int i = 0; i < times.Length; i++)
            {
                var timer = Stopwatch.StartNew();
                Assert.IsTrue(engine.TryRecognizeLine(row, out last, out _));
                times[i] = timer.Elapsed.TotalMilliseconds;
            }
            Array.Sort(times);
            return (times[times.Length / 2], first, last);
        }

        private static double MedianReadMs(PaddleOCREngine engine, Size frame, int reads = 30)
        {
            using var image = new Mat(frame.Height, frame.Width, MatType.CV_8UC3, Scalar.All(0));
            engine.DetectTextFromMat(image);
            var times = new double[reads];
            for (int i = 0; i < reads; i++)
            {
                var timer = Stopwatch.StartNew();
                engine.DetectTextFromMat(image);
                times[i] = timer.Elapsed.TotalMilliseconds;
            }
            Array.Sort(times);
            return times[reads / 2];
        }

        private static PaddleOCREngine NewEngine(bool useGpu, int gpuId, Func<int, bool> mayAddSession = null)
        {
            string assemblyRoot = Path.GetDirectoryName(typeof(OCRModelConfig).Assembly.Location);
            OcrModelProfile profile = OcrModelProfiles.Resolve(OcrModelProfiles.RecommendedId, "EN");
            return new PaddleOCREngine(profile.CreateModelConfig(Path.Combine(assemblyRoot, "inference")), new OCRParameter
            {
                use_gpu = useGpu,
                gpu_id = gpuId,
                cpu_math_library_num_threads = 3,
                max_side_len = 960,
                det_db_thresh = profile.DetectionThreshold,
                det_db_box_thresh = profile.DetectionBoxThreshold,
                det_db_unclip_ratio = profile.DetectionUnclipRatio,
                rec_img_h = profile.RecognitionImageHeight,
                rec_score_thresh = 0.5f,
                may_add_rec_session = mayAddSession,
            });
        }
    }
}
