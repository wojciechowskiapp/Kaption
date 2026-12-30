using System;
using System.Globalization;
using System.IO;
using GI_Subtitles.Services.Data;
using OpenCvSharp;
using CvRect = OpenCvSharp.Rect;

namespace GI_Subtitles.Services.Stamina
{
    // Keep diagnostic images local. Save the icon and number on reads or refusals and occasionally the strip on misses.
    // Discard the oldest files first.
    public sealed class StaminaSampleSaver
    {
        public const string FolderName = "stamina-samples";

        /// <summary>How often a strip without an icon is kept; most looks find none.</summary>
        public static readonly TimeSpan MissEvery = TimeSpan.FromMinutes(1);

        private readonly string _dir;
        private readonly Assist.AssistSampleSaver _files;
        private DateTimeOffset _lastMiss = DateTimeOffset.MinValue;
        private StaminaSample _lastSaved;

        public StaminaSampleSaver(string gameId, int limit) : this(FolderFor(gameId), limit, false) { }

        internal StaminaSampleSaver(string dir, int limit, bool _)
        {
            _dir = dir;
            _files = new Assist.AssistSampleSaver(dir, limit, Assist.AssistSettings.SampleBytes);
        }

        public static string FolderFor(string gameId) => Path.Combine(GameDataPaths.GameDir(gameId), FolderName);

        public string Folder => _dir;

        public string Save(Mat strip, StaminaSample sample, DateTimeOffset now)
        {
            if (strip == null || strip.Empty()) return null;
            Mat picture = null;
            try
            {
                string tag;
                switch (sample.Outcome)
                {
                    case StaminaSampleOutcome.NoIcon:
                        if (now - _lastMiss < MissEvery) return null;
                        _lastMiss = now;
                        picture = strip;
                        tag = "no-icon";
                        break;
                    case StaminaSampleOutcome.ReaderBusy:
                        return null;
                    default:
                        // The same number as the last saved one, read from an unchanged picture: nothing new to keep.
                        if (sample.Reused && _lastSaved.Outcome == sample.Outcome && _lastSaved.Value == sample.Value) return null;
                        picture = sample.Line.Width > 0 ? new Mat(strip, Around(sample.Line, strip)) : strip;
                        tag = sample.Outcome == StaminaSampleOutcome.Read
                            ? "read-" + sample.Value.ToString(CultureInfo.InvariantCulture)
                            : sample.Outcome == StaminaSampleOutcome.Refused ? "refused" : "no-number";
                        break;
                }
                _lastSaved = sample;
                return _files.Save(picture, tag, now);
            }
            finally
            {
                if (picture != null && !ReferenceEquals(picture, strip)) picture.Dispose();
            }
        }

        private static CvRect Around(CvRect line, Mat strip)
        {
            int pad = line.Height;
            return new CvRect(line.X - pad * 3, line.Y - pad / 2, line.Width + pad * 5, line.Height + pad)
                & new CvRect(0, 0, strip.Width, strip.Height);
        }
    }
}
