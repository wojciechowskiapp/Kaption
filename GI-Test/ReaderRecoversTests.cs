using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Threading;
using GI_Subtitles.Services.OCR;
using GI_Subtitles.Services.Translation;
using GI_Subtitles.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;
using PaddleOCRSharp;
using static GI_Test.RenderTestKit;

namespace GI_Test
{
    /// <summary>
    /// After a few failed reads Kaption went quiet: the line on screen was never read again, or the reader stayed dead
    /// until a restart. The real overlay window and the real reader on the processor; only the capture is a picture.
    /// </summary>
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
            using var picture = Cv2.ImRead(Path.GetFullPath(Path.Combine(Assets, "..", "..", "..", "docs", "screenshots", "hero-dialog.jpg")));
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

        /// <summary>The capture tick's decision on a picture that does not change; true when it started a read.</summary>
        private static bool Tick(MainWindow w, Mat frame, System.Drawing.Bitmap picture = null, bool always = false)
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
                new object[] { frame.Clone(), picture, null, ImageProcessor.PreprocessToBinary(frame) });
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

            // The picture goes back to the pool exactly once: never means memory lost with each read, twice means the
            // next read draws over this one.
            var pool = GI_Subtitles.Core.Pooling.BitmapPool.Default;
            var picture = pool.Rent(37, 41);
            Tick(w, frame, picture, always: true);
            var next = pool.Rent(37, 41);
            var after = pool.Rent(37, 41);
            Assert.AreSame(picture, next);
            Assert.AreNotSame(picture, after);
        });

        [TestMethod]
        public void AShortReplyUnderAName_GetsItsLine_AMenuLabelDoesNot() => Overlay((w, settings, frame) =>
        {
            var pack = new Dictionary<string, string> { ["No."] = "Nie.", ["Lv."] = "Poz.", [WholeLine] = Polish };
            settings.contentDict = pack;
            settings.Matcher = new OptimizedMatcher(pack, "EN");
            Set(w, "ocrText", "Lv.");
            w.UpdateText(null, null);
            Assert.AreNotEqual("Poz.", w.SubtitleText.Text);

            Set(w, "ocrText", "No.");
            Set(w, "_detectedNpcName", "Paimon");
            w.UpdateText(null, null);
            Assert.AreEqual("Nie.", w.SubtitleText.Text);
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
