using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using OpenCvSharp;

namespace GI_Test
{
    // The bundled OpenCV has no video module. Read gameplay frames as raw 8-bit BGR through ffmpeg.
    internal static class FfmpegFrames
    {
        public static bool Available() => Run("ffmpeg", "-version") != null && Run("ffprobe", "-version") != null;

        public static double? Fps(string file)
        {
            string output = Run("ffprobe", "-v", "error", "-select_streams", "v:0",
                "-show_entries", "stream=avg_frame_rate,r_frame_rate", "-of", "default=noprint_wrappers=1", file);
            if (output == null) return null;
            double? average = null, nominal = null;
            foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (line.StartsWith("avg_frame_rate=", StringComparison.Ordinal)) average = Ratio(line[15..]);
                else if (line.StartsWith("r_frame_rate=", StringComparison.Ordinal)) nominal = Ratio(line[13..]);
            }
            return average > 0 ? average : nominal > 0 ? nominal : 0;
        }

        /// <summary>Source frames 0, step, 2*step... of the first video stream, in order.</summary>
        public static Reader EveryNth(string file, int step) => new Reader(file, step);

        internal sealed class Reader : IDisposable
        {
            private readonly Process _ffmpeg;
            private readonly string _file;
            private readonly int _width, _height;
            private readonly byte[] _buffer;

            public Reader(string file, int step)
            {
                _file = file;
                string size = Run("ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height",
                    "-of", "csv=p=0:s=x", file)?.Trim();
                string[] parts = size?.Split('x');
                if (parts == null || parts.Length != 2 || !int.TryParse(parts[0], out _width) || !int.TryParse(parts[1], out _height))
                    throw new InvalidDataException($"ffprobe could not read the frame size of {file}.");
                _buffer = new byte[_width * _height * 3];
                var start = new ProcessStartInfo("ffmpeg")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                // -noautorotate: frames come out as coded, so their size is the width and height ffprobe reported.
                foreach (string arg in new[] { "-v", "error", "-nostdin", "-noautorotate", "-i", file, "-map", "0:v:0", "-vf",
                    $"select=not(mod(n\\,{step}))", "-fps_mode", "passthrough", "-pix_fmt", "bgr24", "-f", "rawvideo", "pipe:1" })
                    start.ArgumentList.Add(arg);
                _ffmpeg = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg did not start.");
                _ffmpeg.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Console.WriteLine($"ffmpeg: {e.Data}"); };
                _ffmpeg.BeginErrorReadLine();
            }

            public bool Read(Mat frame)
            {
                int read = _ffmpeg.StandardOutput.BaseStream.ReadAtLeast(_buffer, _buffer.Length, throwOnEndOfStream: false);
                if (read == _buffer.Length)
                {
                    frame.Create(_height, _width, MatType.CV_8UC3);
                    System.Runtime.InteropServices.Marshal.Copy(_buffer, 0, frame.Data, _buffer.Length);
                    return true;
                }
                // Fail on decode errors or partial frames so a short read cannot pass as a complete video.
                _ffmpeg.WaitForExit();
                if (read != 0)
                    throw new InvalidDataException($"ffmpeg stopped inside a frame of {_file} ({read} of {_buffer.Length} bytes).");
                if (_ffmpeg.ExitCode != 0)
                    throw new InvalidDataException($"ffmpeg could not decode {_file} (exit code {_ffmpeg.ExitCode}).");
                return false;
            }

            public void Dispose()
            {
                try { if (!_ffmpeg.HasExited) _ffmpeg.Kill(); } catch (InvalidOperationException) { }
                _ffmpeg.WaitForExit();
                _ffmpeg.Dispose();
            }
        }

        private static double? Ratio(string value)
        {
            string[] parts = value.Split('/');
            if (parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double n)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && d > 0)
                return n / d;
            return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : null;
        }

        private static string Run(string tool, params string[] args)
        {
            var start = new ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (string arg in args) start.ArgumentList.Add(arg);
            try
            {
                using Process process = Process.Start(start);
                if (process == null) return null;
                process.ErrorDataReceived += (_, _) => { };
                process.BeginErrorReadLine();
                string output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                return process.ExitCode == 0 ? output : null;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return null;
            }
        }
    }
}
