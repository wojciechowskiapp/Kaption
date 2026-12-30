using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using GI_Subtitles.Services.OCR;
using PaddleOCRSharp;

namespace GI_Subtitles.Views
{
    public partial class MainWindow
    {
        private PaddleOCREngine _widthsEngine;
        private Queue<int> _widthsLeft = new();
        private Task<bool> _widthBuild = Task.FromResult(true);

        // From the capture tick, so only while translation runs with the game in front. One width at a time,
        // and only when no read is due: the picture is the one already read, or an empty read asked for a pause.
        private void PrepareRowWidths(bool pictureChanged)
        {
            if (_isOcrRunning || _readsFailing || !_widthBuild.IsCompleted) return;
            bool pausedOnEmpty = _emptyOcrRetryAttempts > 0 && DateTime.UtcNow < _nextOcrAttemptUtc;
            if (pictureChanged && !pausedOnEmpty) return;
            PaddleOCREngine engine = data.engine;
            if (!ReferenceEquals(engine, _widthsEngine))
            {
                _widthsEngine = engine;
                _widthsLeft = new Queue<int>(RowWidths.For(Game));
            }
            else if (!_widthBuild.IsCompletedSuccessfully || !_widthBuild.Result) _widthsLeft.Clear(); // no memory: the dialogue asks for the widths it meets
            if (_widthsLeft.Count == 0) return;
            int width = _widthsLeft.Dequeue();
            _widthBuild = Task.Run(() => engine.PrepareWidth(width));
        }

        private void LearnRowWidths()
        {
            if (data?.engine is { } engine) RowWidths.Learn(Game, engine.WideRowsRead());
        }
    }
}
