using System.Collections.Generic;
using GI_Subtitles.Models;
using PaddleOCRSharp;

namespace GI_Subtitles.Services.OCR.Classification
{
    /// <summary>
    /// Choose by game because ZZZ names lack the accent colour used in Genshin and Star Rail.
    /// This runs every OCR tick. Avoid WPF measurement, layout and extra per-pixel buffers.
    /// </summary>
    public interface ITextBlockClassifier
    {
        /// <summary>
        /// Box points are image pixels. Colour classifiers need a BGR frame, while geometry accepts null.
        /// Return an empty result when no blocks are usable.
        /// </summary>
        DetectedTextResult Classify(OpenCvSharp.Mat colorFrame, List<TextBlock> textBlocks);
    }
}
