using System;
using System.Globalization;
using System.IO;
using System.Linq;
using GI_Subtitles.Services.Data;
using OpenCvSharp;

namespace GI_Subtitles.Services.Assist
{
    // Diagnostic samples stay local. Save only reader or anchor crops,
    // never full frames or account numbers.
    public sealed class AssistSampleSaver
    {
        public const string FolderName = "assist-samples";

        private readonly string _dir;
        private readonly int _maxFiles;
        private readonly long _maxBytes;

        public AssistSampleSaver(string dir, int maxFiles, long maxBytes)
        {
            _dir = dir ?? throw new ArgumentNullException(nameof(dir));
            _maxFiles = Math.Max(1, maxFiles);
            _maxBytes = Math.Max(1, maxBytes);
        }

        public static string FolderFor(string gameId) => Path.Combine(GameDataPaths.Root, FolderName, Path.GetFileName(GameDataPaths.GameDir(gameId)));

        public string Folder => _dir;

        // Name samples <UTC time>Z-<tag>.png so sorting puts the oldest first.
        public string Save(Mat picture, string tag, DateTimeOffset now)
        {
            if (picture == null || picture.Empty() || string.IsNullOrEmpty(tag)) return null;
            if (!Cv2.ImEncode(".png", picture, out byte[] png)) return null;
            if (png.Length > _maxBytes) return null;
            Directory.CreateDirectory(_dir);
            // UTC in the name: the folder is pruned by name, and local time repeats an hour when the clocks go back.
            string file = Path.Combine(_dir, now.UtcDateTime.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + "Z-" + tag + ".png");
            File.WriteAllBytes(file, png);
            Prune();
            return file;
        }

        private void Prune()
        {
            FileInfo[] files = new DirectoryInfo(_dir).GetFiles("*.png").OrderByDescending(f => f.Name, StringComparer.Ordinal).ToArray();
            long bytes = 0;
            for (int i = 0; i < files.Length; i++)
            {
                bytes += files[i].Length;
                if (i < _maxFiles && bytes <= _maxBytes) continue;
                try { files[i].Delete(); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        // False means some samples remain and the player needs to know.
        public static bool DeleteFolder(string dir)
        {
            try
            {
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
}
