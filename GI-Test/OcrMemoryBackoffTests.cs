using System;
using GI_Subtitles.Services.OCR;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;

namespace GI_Test
{
    [TestClass]
    public class OcrMemoryBackoffTests
    {
        private static OpenCVException Failure() => new(ErrorCode.StsNoMem, "allocate", "insufficient memory", "test", 0);

        [TestMethod]
        public void OnlyARunningOutOfMemoryPausesTheReader()
        {
            Assert.IsTrue(OcrMemoryBackoff.IsAllocationFailure(Failure()));
            Assert.IsTrue(OcrMemoryBackoff.IsAllocationFailure(new InvalidOperationException("wrapper", Failure())));
            Assert.IsFalse(OcrMemoryBackoff.IsAllocationFailure(new OpenCVException(ErrorCode.StsBadArg, "allocate", "Failed to allocate", "test", 1)));
            Assert.IsTrue(OcrMemoryBackoff.IsAllocationFailure(new OutOfMemoryException()));
            Assert.IsTrue(OcrMemoryBackoff.IsAllocationFailure(new Exception("[ErrorCode:Fail] Exception(1) tid(10) 8007000E Not enough memory")), "DirectML");
            Assert.IsFalse(OcrMemoryBackoff.IsAllocationFailure(new Exception("887A0005")));
        }

        [TestMethod]
        public void FailedReadDropsItsBaselineSoSameFrameCanTriggerAgain()
        {
            var guard = new OcrMemoryBackoff();
            var gate = new OcrTriggerGate();
            var previous = new Mat(4, 4, MatType.CV_8UC1, Scalar.White);
            var baseline = previous.Clone();
            var stability = new System.Collections.Generic.Queue<Mat>();
            using var buffered = previous.Clone();
            stability.Enqueue(buffered);
            int generation = 1;
            gate.NotifyOcrStarted();
            guard.Record(0);
            GI_Subtitles.Views.MainWindow.DropOcrFrames(ref generation, ref previous, ref baseline, stability, gate);
            Assert.AreEqual(2, generation);
            Assert.IsNull(previous);
            Assert.IsNull(baseline);
            Assert.AreEqual(0, stability.Count);
            Assert.IsTrue(buffered.IsDisposed);
            Assert.IsFalse(guard.Paused(2000));
            OcrTriggerGate.Decision Tick(int ms) => gate.Evaluate(new OcrTriggerGate.Inputs
            {
                ChangeVsPrevious = ms == 2000 ? null : 0,
                ChangeVsOcrBaseline = baseline == null ? null : 0,
                StableFramesDefault = 2,
                ForceOcrAfterSeconds = 1,
                NowUtc = DateTime.UnixEpoch.AddMilliseconds(ms)
            });
            Assert.IsFalse(Tick(2000).ReadyForOcr);
            Assert.IsTrue(Tick(2100).ReadyForOcr);
        }

        [TestMethod]
        public void ASwitchKeepsThePauseForCaptureOrLowSystemMemory()
        {
            var guard = new OcrMemoryBackoff();
            guard.Record(0, gpuRead: true);
            guard.SwitchedToProcessor(memoryNearlyFull: true);
            Assert.IsTrue(guard.Paused(1000));
            guard.Record(2000);
            guard.SwitchedToProcessor(memoryNearlyFull: false);
            Assert.IsTrue(guard.Paused(3000));
        }

        [TestMethod]
        public void RecoveryAttemptsAreSpacedAndBounded_AndTheNoticeIsOnce()
        {
            var guard = new OcrMemoryBackoff();
            Assert.IsFalse(guard.Paused(0));
            Assert.IsFalse(guard.Record(0).Notify);
            Assert.IsTrue(guard.Paused(1999));
            Assert.IsFalse(guard.Paused(2000));
            Assert.IsTrue(guard.Record(2000).Notify);
            Assert.IsTrue(guard.Paused(5999));
            Assert.IsFalse(guard.Paused(6000));
            long now = 6000;
            for (int i = 0; i < 50; i++)
            {
                var decision = guard.Record(now);
                Assert.IsFalse(decision.Notify);
                Assert.IsTrue(decision.DelaySeconds is >= 8 and <= 16);
                now += 1000 * decision.DelaySeconds;
                Assert.IsFalse(guard.Paused(now));
            }
            Assert.AreEqual(2, guard.Record(now + 60000).DelaySeconds, "a later incident starts with a short pause");
            Assert.IsFalse(guard.Record(now + 62000).Notify);
        }
    }
}
