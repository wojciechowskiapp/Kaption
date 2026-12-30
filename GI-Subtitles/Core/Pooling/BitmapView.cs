using System;
using System.Drawing;
using System.Drawing.Imaging;
using OpenCvSharp;

namespace GI_Subtitles.Core.Pooling;

/// <summary>A captured picture's own pixels as a Mat, without a copy. Dispose it before the picture is used or returned.</summary>
internal sealed class BitmapView : IDisposable
{
    private readonly Bitmap _picture;
    private readonly BitmapData _pixels;

    public BitmapView(Bitmap picture)
    {
        _picture = picture;
        _pixels = picture.LockBits(new Rectangle(0, 0, picture.Width, picture.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try { Mat = Mat.FromPixelData(_pixels.Height, _pixels.Width, MatType.CV_8UC4, _pixels.Scan0, _pixels.Stride); }
        catch { picture.UnlockBits(_pixels); throw; }
    }

    public Mat Mat { get; }

    /// <summary>For a read, which outlives this tick. The view ends here.</summary>
    public Mat TakeCopy()
    {
        Mat copy = Mat.Clone();
        Dispose();
        return copy;
    }

    public void Dispose()
    {
        if (Mat.IsDisposed) return;
        Mat.Dispose();
        _picture.UnlockBits(_pixels);
    }
}
