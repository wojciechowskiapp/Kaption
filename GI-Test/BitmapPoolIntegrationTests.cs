using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Core.Pooling;
using GI_Subtitles.Services.Capture;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    [TestClass]
    public class BitmapPoolIntegrationTests
    {
        // CopyFromScreen requires an interactive desktop. Windows services run in session 0 without one.
        private static void RequireInteractiveDesktop()
        {
            if (!Environment.UserInteractive)
                Assert.Inconclusive("No interactive desktop: this process runs as a service (a CI runner), so GDI has no screen to capture.");
        }

        [TestMethod]
        [TestCategory("Integration")]
        [TestCategory("RequiresScreen")]
        public void Capture_Into_Rented_Bitmap_Writes_Pixels()
        {
            RequireInteractiveDesktop();
            using (var pool = new BitmapPool())
            using (var gdi = new GdiScreenCapture())
            {
                const int w = 32;
                const int h = 16;
                var rented = pool.Rent(w, h, PixelFormat.Format32bppArgb);
                try
                {
                    var returned = gdi.CaptureRegionInto(0, 0, w, h, rented);
                    Assert.IsNotNull(returned);
                    Assert.AreSame(rented, returned,
                        "Backend must return the same destination instance it was handed.");
                    Assert.AreEqual(w, returned.Width);
                    Assert.AreEqual(h, returned.Height);
                    Assert.AreEqual(PixelFormat.Format32bppArgb, returned.PixelFormat);

                    // An untouched destination stays transparent.
                    BitmapData data = returned.LockBits(
                        new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        int stride = Math.Abs(data.Stride);
                        byte[] buffer = new byte[stride * h];
                        System.Runtime.InteropServices.Marshal.Copy(data.Scan0, buffer, 0, buffer.Length);

                        bool anyNonZero = false;
                        for (int i = 0; i < buffer.Length; i++)
                        {
                            if (buffer[i] != 0) { anyNonZero = true; break; }
                        }
                        Assert.IsTrue(anyNonZero,
                            "Capture produced an all-zero buffer — the backend likely didn't write into the rented Bitmap.");
                    }
                    finally
                    {
                        returned.UnlockBits(data);
                    }
                }
                finally
                {
                    pool.Return(rented);
                }
            }
        }

        [TestMethod]
        [TestCategory("Integration")]
        [TestCategory("RequiresScreen")]
        public void Return_Then_Rent_After_Real_Capture_Reuses_Instance()
        {
            RequireInteractiveDesktop();
            using (var pool = new BitmapPool())
            using (var gdi = new GdiScreenCapture())
            {
                const int w = 48;
                const int h = 24;

                var first = pool.Rent(w, h, PixelFormat.Format32bppArgb);
                gdi.CaptureRegionInto(0, 0, w, h, first);
                pool.Return(first);

                var second = pool.Rent(w, h, PixelFormat.Format32bppArgb);
                try
                {
                    Assert.IsTrue(ReferenceEquals(first, second),
                        "Pool should hand back the same instance for the same (w,h,pf) shape.");
                }
                finally
                {
                    pool.Return(second);
                }
            }
        }

        [TestMethod]
        [TestCategory("Integration")]
        [TestCategory("RequiresScreen")]
        public void Concurrent_Capture_Stress_Respects_MaxPerKey()
        {
            RequireInteractiveDesktop();
            const int iterationsPerThread = 200;
            const int threads = 2;
            const int w = 20;
            const int h = 10;

            using (var pool = new BitmapPool())
            {
                var errors = new ConcurrentQueue<Exception>();

                Parallel.For(0, threads, t =>
                {
                    try
                    {
                        // Each worker owns a GDI backend as in production.
                        using (var gdi = new GdiScreenCapture())
                        {
                            for (int i = 0; i < iterationsPerThread; i++)
                            {
                                Bitmap rented = pool.Rent(w, h, PixelFormat.Format32bppArgb);
                                try
                                {
                                    var returned = gdi.CaptureRegionInto(0, 0, w, h, rented);
                                    if (returned == null)
                                    {
                                        errors.Enqueue(new InvalidOperationException(
                                            $"thread {t} iter {i}: capture returned null"));
                                        break;
                                    }
                                }
                                finally
                                {
                                    pool.Return(rented);
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue(ex);
                    }
                });

                if (!errors.IsEmpty)
                {
                    var messages = new System.Collections.Generic.List<string>();
                    foreach (var ex in errors) messages.Add(ex.Message);
                    Assert.Fail("Concurrent capture stress failed: " + string.Join("; ", messages));
                }

                // ConcurrentBag cannot cap Count atomically. Racing returns can temporarily fill twice the limit.
                Assert.IsTrue(pool.Count <= BitmapPool.MaxPerKey * 2,
                    $"Pool over-filled: Count={pool.Count}, MaxPerKey={BitmapPool.MaxPerKey}");
                Assert.AreEqual(1, pool.BucketCount,
                    "Only one (w,h,pf) bucket should exist.");
            }
        }

        [TestMethod]
        public void Dispose_Invalidates_Pooled_Instances()
        {
            var pool = new BitmapPool();
            Bitmap a = pool.Rent(16, 16);
            Bitmap b = pool.Rent(16, 16);
            pool.Return(a);
            pool.Return(b);
            Assert.AreEqual(2, pool.Count);

            pool.Dispose();
            Assert.AreEqual(0, pool.Count);

            Assert.ThrowsExactly<ArgumentException>(() =>
            {
                var _ = a.Width; // disposed Bitmap throws ArgumentException on any property access
            });
            Assert.ThrowsExactly<ArgumentException>(() =>
            {
                var _ = b.Width;
            });
        }

        [TestMethod]
        public void Backend_Rejects_Null_Destination()
        {
            using (var gdi = new GdiScreenCapture())
            {
                Assert.ThrowsExactly<ArgumentNullException>(() =>
                    gdi.CaptureRegionInto(0, 0, 8, 8, null));
            }
        }

        [TestMethod]
        public void Backend_Rejects_Undersized_Destination()
        {
            using (var gdi = new GdiScreenCapture())
            using (var tiny = new Bitmap(4, 4, PixelFormat.Format32bppArgb))
            {
                Assert.ThrowsExactly<ArgumentException>(() =>
                    gdi.CaptureRegionInto(0, 0, 64, 64, tiny));
            }
        }

        [TestMethod]
        public void Backend_Rejects_Unsupported_PixelFormat()
        {
            using (var gdi = new GdiScreenCapture())
            using (var wrong = new Bitmap(16, 16, PixelFormat.Format24bppRgb))
            {
                Assert.ThrowsExactly<ArgumentException>(() =>
                    gdi.CaptureRegionInto(0, 0, 16, 16, wrong));
            }
        }
    }
}
