using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Threading;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Core.Pooling;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.OCR;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;
using PaddleOCRSharp;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    // The CPU reader and overlay are real. Only capture is synthetic so an unchanged frame can be retried after failure.
    [TestClass]
    [DoNotParallelize] // one test locks the model files
    public class ReaderRecoversTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private const string Line = "Welcome to my humble shop";
        private const string WholeLine = Line + "! We have some new items in store, if you would be so kind as to take a look at them.";
        private const string Polish = "Witaj w moim skromnym sklepie! Mamy kilka nowych przedmiotów, jeśli zechcesz je obejrzeć.";

        private static readonly string Assets = Path.GetDirectoryName(typeof(OCRModelConfig).Assembly.Location);

        private static T Get<T>(MainWindow w, string name) => (T)typeof(MainWindow).GetField(name, Private).GetValue(w);
        private static void Set(MainWindow w, string name, object value) => typeof(MainWindow).GetField(name, Private).SetValue(w, value);

        private static void Overlay(Action<MainWindow, SettingsWindow, Mat> act) => RunSta(() =>
        {
            using var license = TestProtection.UseFakeLicense();
            var pack = new Dictionary<string, string> { [WholeLine] = Polish };
            var settings = new SettingsWindow("2.5.0", null, 1.0) { contentDict = pack, Matcher = new OptimizedMatcher(pack, "EN") };
            var w = new MainWindow();
            using var picture = Cv2.ImRead(Path.GetFullPath(Path.Combine(Assets, "..", "..", "..", "GI-Test", "Fixtures", "scenes", "linlang-shop.jpg")));
            using var frame = new Mat(picture, new Rect(0, picture.Height * 4 / 5, picture.Width, picture.Height / 5)).Clone();
            try
            {
                Set(w, "data", settings);
                Set(w, "_engineReady", true);
                w.OCRTimer.Start();
                act(w, settings, frame);
            }
            finally
            {
                w.OCRTimer.Stop();
                w.Close();
                settings.engine?.Dispose();
                settings.Close();
            }
        });

        private static void WaitFor(Func<bool> done, string what)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!done())
            {
                Assert.IsTrue(clock.Elapsed < TimeSpan.FromSeconds(90), what);
                DoEvents();
                System.Threading.Thread.Sleep(10);
            }
        }

        private static bool Tick(MainWindow w, Mat frame, System.Drawing.Bitmap picture = null, bool always = false, Mat latest = null)
        {
            var gate = Get<OcrTriggerGate>(w, "_ocrGate");
            var decision = gate.Evaluate(new OcrTriggerGate.Inputs
            {
                ChangeVsPrevious = 0,
                ChangeVsOcrBaseline = Get<Mat>(w, "_lastOcrBinaryFrame") == null ? null : 0,
                StableFramesDefault = 2,
                ForceOcrAfterSeconds = 60,
                NowUtc = DateTime.UtcNow,
            });
            if (!decision.ReadyForOcr && !always) return false;
            gate.NotifyOcrStarted();
            typeof(MainWindow).GetMethod("TriggerOcrAsync", Private).Invoke(w,
                [frame.Clone(), picture, ImageProcessor.PreprocessToBinary(frame, out _, GameRegionProfile.ForCurrentGame().RejectsFadedReads), true]);
            if (latest != null) Set(w, "_lastBinaryFrame", latest);
            WaitFor(() => !Get<bool>(w, "_isOcrRunning"), "the read ended");
            return true;
        }

        private static string Read(MainWindow w) => Get<string>(w, "ocrText");

        [TestMethod]
        public void ThreeFailedReadsOfALine_ThenAGoodReader_TheLineIsRead() => Overlay((w, settings, frame) =>
        {
            settings.engine = SettingsWindow.LoadEngine("EN", false);
            settings.engine.Dispose(); // every read on it throws
            int failed = 0;
            for (int i = 0; i < 6; i++)
                if (Tick(w, frame)) failed++;
            Assert.AreEqual("", Read(w));
            Assert.AreEqual(3, failed, "a line that could not be read is tried again, however often that failed");

            settings.engine = SettingsWindow.LoadEngine("EN", false);
            for (int i = 0; i < 3; i++) Tick(w, frame);
            StringAssert.Contains(Read(w), Line);
            Assert.AreEqual(Polish, w.SubtitleText.Text);
            Assert.IsFalse(Tick(w, frame) || Tick(w, frame) || Tick(w, frame), "a line that was read is not read again");

            // A missing return leaks the image. A second return lets another read overwrite it.
            var pool = GI_Subtitles.Core.Pooling.BitmapPool.Default;
            var picture = pool.Rent(37, 41);
            Tick(w, frame, picture, always: true);
            var next = pool.Rent(37, 41);
            var after = pool.Rent(37, 41);
            Assert.AreSame(picture, next);
            Assert.AreNotSame(picture, after);
        });

        [TestMethod]
        public void AReadThatFinishesOnAnotherLine_DoesNotFlashTheOldOne() => Overlay((w, settings, frame) =>
        {
            settings.engine = SettingsWindow.LoadEngine("EN", false);
            using var next = new Mat(frame.Size(), frame.Type(), Scalar.Black);
            Cv2.PutText(next, "Wait!", new Point(50, 85), HersheyFonts.HersheySimplex, 1, Scalar.White, 2);
            using var changed = ImageProcessor.PreprocessToBinary(next);
            Tick(w, frame, always: true, latest: changed);
            Assert.AreNotEqual(Polish, w.SubtitleText.Text);

            using var longer = ImageProcessor.PreprocessToBinary(frame);
            Cv2.PutText(longer, "And more.", new Point(50, 85), HersheyFonts.HersheySimplex, 1, Scalar.White, 2);
            Tick(w, frame, always: true, latest: longer);
            Assert.AreEqual(Polish, w.SubtitleText.Text);
        });

        [TestMethod]
        public void WhenADimLineDisappears_TheReaderChecksAgain() => Overlay((w, settings, frame) =>
        {
            using var dim = new Mat();
            frame.ConvertTo(dim, frame.Type(), .78);
            using var blank = new Mat(frame.Size(), frame.Type(), Scalar.Black);
            settings.engine = SettingsWindow.LoadEngine("EN", false);
            var game = Config.Get("Game", "Genshin");
            try
            {
                Config.Set("Game", "StarRail");
                Tick(w, dim, always: true);
                Assert.AreEqual(Polish, w.SubtitleText.Text);
                var read = Get<Mat>(w, "_lastOcrBinaryFrame");
                using var now = ImageProcessor.PreprocessToBinary(blank, out int foreground);
                using var diff = new Mat();
                Assert.IsTrue(Get<OcrTriggerGate>(w, "_ocrGate").Evaluate(new()
                {
                    ChangeVsOcrBaseline = BinaryFrameMetrics.Change(now, foreground, read, diff),
                    ChangeOverWindow = 0, NowUtc = DateTime.UtcNow
                }).ReadyForOcr);
            }
            finally { Config.Set("Game", game); }
        });

        [TestMethod]
        public void NarrationDoesNotLoseItsOpeningWord() => Overlay((w, settings, frame) =>
        {
            settings.contentDict = new() { ["Never trust this man."] = "Nie ufaj mu.", ["Trust this man."] = "Zaufaj mu." };
            settings.Matcher = new OptimizedMatcher(settings.contentDict, "EN");
            Set(w, "ocrText", "Never\ntrust this man.");
            w.UpdateText(null, null);
            Assert.AreEqual("Nie ufaj mu.", w.SubtitleText.Text);
        });

        [TestMethod]
        public void AShortReplyUnderAName_GetsItsLine_AMenuLabelDoesNot() => Overlay((w, settings, frame) =>
        {
            var pack = new Dictionary<string, string> { ["No."] = "Nie.", ["No!"] = "Nie!", ["Lv."] = "Poz.", [WholeLine] = Polish };
            settings.contentDict = pack;
            settings.Matcher = new OptimizedMatcher(pack, "EN");
            Set(w, "ocrText", "Lv.");
            w.UpdateText(null, null);
            Assert.AreNotEqual("Poz.", w.SubtitleText.Text);

            Set(w, "ocrText", "Lv!");
            w.UpdateText(null, null);
            Assert.AreNotEqual("Poz.", w.SubtitleText.Text);

            Set(w, "ocrText", "No!");
            w.UpdateText(null, null);
            Assert.AreEqual("Nie!", w.SubtitleText.Text);

            Set(w, "ocrText", "No.");
            Set(w, "_detectedNpcName", "Paimon");
            w.UpdateText(null, null);
            Assert.AreEqual("Nie.", w.SubtitleText.Text);
        });

        [TestMethod]
        public void AnAllocationFailureReleasesIdleFramesButLeavesOtherReadersAlone() => Overlay((w, settings, frame) =>
        {
            var pictures = BitmapPool.Default;
            var mats = MatPool.Default;
            using var active = pictures.Rent(67, 43);
            using var reading = mats.Rent(43, 67, MatType.CV_8UC1);
            foreach (int width in new[] { 811, 913 })
            {
                pictures.Return(pictures.Rent(width, 350));
                mats.Return(mats.Rent(350, width, MatType.CV_8UC1));
            }
            Assert.IsTrue(pictures.Count > 0 && mats.Count > 0);
            typeof(MainWindow).GetMethod("AfterFailedRead", Private).Invoke(w, [new OutOfMemoryException(), false, null]);
            Assert.AreEqual(0, pictures.Count);
            Assert.AreEqual(0, mats.Count);
            Assert.AreEqual(67, active.Width);
            Assert.AreEqual(67, reading.Cols);
            using var retry = pictures.Rent(811, 350);
            using var binary = mats.Rent(350, 811, MatType.CV_8UC1);
            Assert.AreEqual(retry.Width, binary.Cols);
        });

        [TestMethod]
        public void DirectMLBlockedDuringARead_ResumesSubtitlesOnCpuWithoutClosing() => Overlay((w, settings, frame) =>
        {
            var old = settings.engine = SettingsWindow.LoadEngine("EN", false);
            typeof(PaddleOCREngine).GetProperty(nameof(old.IsUsingGpu)).SetValue(old, true);
            var notice = new GI_Subtitles.App.FileBlockNotice();
            bool closing = false;
            w.HandleReaderFileBlock = error => notice.TryHandle(error, _ => { }, enqueue: _ => closing = true);

            var refusal = new DllNotFoundException("DirectML.dll (0x800711C7)");
            typeof(MainWindow).GetMethod("AfterFailedRead", Private).Invoke(w, [refusal, false, old]);
            Assert.IsFalse(closing, "A GPU-only refusal queued the shutdown dialog.");
            WaitFor(() => settings.Engine == SettingsWindow.EngineStatus.Ready && old.IsDisposed, "CPU fallback");
            Assert.IsFalse(closing, "The dispatcher closed the session during CPU recovery.");
            Assert.IsFalse(settings.engine.IsUsingGpu);
            for (int i = 0; i < 3; i++) Tick(w, frame);
            Assert.AreEqual(Polish, w.SubtitleText.Text);
        });

        [TestMethod]
        public void WindowsRefusalOutsideInference_OnlyTheSamePipelineCanShowTheNotice() => Overlay((w, settings, frame) =>
        {
            settings.engine = SettingsWindow.LoadEngine("EN", false);
            var failure = typeof(MainWindow).GetMethod("AfterFailedRead", Private);
            var refusal = new System.ComponentModel.Win32Exception(4551);
            int notices = 0;
            w.HandleReaderFileBlock = error => { notices++; return true; };

            void ReportFromWorker()
            {
                // Do not pump the dispatcher until the worker has queued the notice.
                var task = System.Threading.Tasks.Task.Run(() =>
                {
                    lock (Get<object>(w, "_ocrPipelineStateLock"))
                        return (bool)failure.Invoke(w, [refusal, false, null]);
                });
                Assert.IsTrue(task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
            }

            ReportFromWorker();
            Set(w, "_ocrPipelineGeneration", Get<int>(w, "_ocrPipelineGeneration") + 1);
            DoEvents();
            Assert.AreEqual(0, notices, "The old screen area no longer owns this failure.");
            ReportFromWorker();
            DoEvents();
            Assert.AreEqual(1, notices, "A required library outside the reader still needs the notice.");
        });

        [TestMethod]
        public void WindowsRefusalWhileTheReaderLoads_OnlyTheNewestStartCanShowTheNotice() => Overlay((w, settings, frame) =>
        {
            var handle = typeof(MainWindow).GetMethod("TryHandleInitBlock", Private);
            var refusal = new System.ComponentModel.Win32Exception(4551);
            int notices = 0;
            w.HandleReaderFileBlock = error => { notices++; return true; };
            int first = Get<int>(w, "_engineInitGeneration");

            // A replacement start is queued before the failed one reports.
            w.Dispatcher.BeginInvoke(new Action(() => Set(w, "_engineInitGeneration", first + 1)));
            Assert.IsTrue((bool)handle.Invoke(w, [refusal, first]));
            Assert.AreEqual(0, notices);
            DoEvents();
            Assert.AreEqual(0, notices, "An old start must not end the session of its replacement.");
            Assert.IsTrue((bool)handle.Invoke(w, [refusal, first + 1]));
            DoEvents();
            Assert.AreEqual(1, notices, "The current start still needs the notice.");
        });

        [TestMethod]
        public void PendingResetWinsBeforeAReaderNoticeIsClaimed() => Overlay((w, settings, frame) =>
        {
            var handle = typeof(MainWindow).GetMethod("TryHandleReaderBlock", Private);
            var refusal = new System.ComponentModel.Win32Exception(4551);
            var notice = new GI_Subtitles.App.FileBlockNotice();
            int shown = 0;
            w.HandleReaderFileBlock = error => notice.TryHandle(error, _ => shown++);

            // A reset is already queued while the current UI operation reports a failure.
            w.Dispatcher.BeginInvoke(new Action(() =>
                Set(w, "_ocrPipelineGeneration", Get<int>(w, "_ocrPipelineGeneration") + 1)));
            lock (Get<object>(w, "_ocrPipelineStateLock"))
                Assert.IsTrue((bool)handle.Invoke(w, [refusal, null]));
            Assert.AreEqual(0, shown, "Never display a dialog inside the pipeline lock.");
            DoEvents();
            Assert.AreEqual(0, shown, "The reset must invalidate the pending notice.");
            Assert.IsTrue((bool)handle.Invoke(w, [refusal, null]));
            DoEvents();
            Assert.AreEqual(1, shown, "A stale report must not claim the next valid notice.");
        });

        [TestMethod]
        public void LateWindowsRefusalFromAnOldWorker_DoesNotCloseTheReplacement() => Overlay((w, settings, frame) =>
        {
            var old = settings.engine = SettingsWindow.LoadEngine("EN", false);
            var refusal = new System.ComponentModel.Win32Exception(4551);
            var handle = typeof(MainWindow).GetMethod("TryHandleReaderBlock", Private);
            bool closing = false;
            var notice = new GI_Subtitles.App.FileBlockNotice();
            w.HandleReaderFileBlock = error => notice.TryHandle(error, _ => { }, enqueue: _ => closing = true);

            // An answer read can keep its engine past a replacement. Deliver its failure off the UI thread.
            old.Dispose();
            var current = settings.engine = SettingsWindow.LoadEngine("EN", false);
            var late = System.Threading.Tasks.Task.Run(() => handle.Invoke(w, [refusal, old]));
            WaitFor(() => late.IsCompleted, "the old worker reported the refusal");
            DoEvents();
            Assert.IsTrue((bool)late.GetAwaiter().GetResult());
            Assert.IsFalse(closing, "The old reader shut down a working replacement.");
            for (int i = 0; i < 3; i++) Tick(w, frame);
            Assert.AreEqual(Polish, w.SubtitleText.Text);

            Assert.IsTrue((bool)handle.Invoke(w, [refusal, current]));
            DoEvents();
            Assert.IsTrue(closing, "A required file of the current reader still needs the notice.");
        });

        [TestMethod]
        public void AReadyProcessorDoesNotWaitForTheOldCardsMemory() => Overlay((w, settings, frame) =>
        {
            if (GI_Subtitles.Services.Diagnostics.SystemMemory.NearlyFull)
                Assert.Inconclusive("The PC itself is short of memory, so a CPU switch is not expected.");

            var old = settings.engine = SettingsWindow.LoadEngine("EN", false);
            typeof(PaddleOCREngine).GetProperty(nameof(old.IsUsingGpu)).SetValue(old, true);
            var failed = typeof(MainWindow).GetMethod("AfterFailedRead", Private);
            var guard = Get<OcrMemoryBackoff>(w, "_ocrMemoryBackoff");
            for (int i = 0; i < 3; i++)
                failed.Invoke(w, [new OutOfMemoryException(), false, old]);
            long lastFailure = Environment.TickCount64;
            Assert.IsTrue(guard.Paused(lastFailure));
            WaitFor(() => settings.Engine == SettingsWindow.EngineStatus.Ready && old.IsDisposed, "CPU fallback");
            DoEvents();
            Assert.IsFalse(settings.engine.IsUsingGpu);
            Assert.IsFalse(guard.Paused(lastFailure + 1000), "the CPU inherited the GPU's eight-second pause");
            for (int i = 0; i < 3; i++) Tick(w, frame);
            StringAssert.Contains(Read(w), Line);
        });

        [TestMethod]
        public void ARebuildThatFails_LeavesTheReaderThatWorked() => Overlay((w, settings, frame) =>
        {
            settings.engine = SettingsWindow.LoadEngine("EN", false);
            var models = new List<FileStream>();
            try
            {
                foreach (string model in Directory.GetFiles(Path.Combine(Assets, "inference"), "*.onnx", SearchOption.AllDirectories))
                    models.Add(new FileStream(model, FileMode.Open, FileAccess.Read, FileShare.None));
                Assert.IsTrue(models.Count > 0);
                var build = typeof(MainWindow).GetMethod("KickOffEngineInit", Private);
                build.Invoke(w, build.GetParameters().Select(p => p.Name == "forceCpuForSession" ? true
                    : p.Name == "runtimeRecoveryLevel" ? 2 : p.DefaultValue).ToArray());
                WaitFor(() => settings.Engine != SettingsWindow.EngineStatus.Loading, "the rebuild ended");
            }
            finally
            {
                foreach (FileStream model in models) model.Dispose();
            }
            Assert.AreEqual(SettingsWindow.EngineStatus.Failed, settings.Engine, "its reads failed, so Start does not say Ready");
            Assert.IsNotNull(settings.LastEngineError);
            Assert.IsTrue(Get<bool>(w, "_engineReady"), "the capture tick goes on with the old reader");
            for (int i = 0; i < 3; i++) Tick(w, frame);
            StringAssert.Contains(Read(w), Line);
            WaitFor(() => settings.Engine == SettingsWindow.EngineStatus.Ready, "a line was read, so Start says Ready");
        });
    }
}
