// Copyright (c) 2021 raoyutian Authors. All Rights Reserved.
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.
//
// Changed by qew21 (September 2024; January 2026, rewritten for ONNX Runtime; February 2026) and by Kaption (since
// 15 April 2026).
// Kaption's changes are under the Apache License, Version 2.0, too.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using OpenCvSharp.Extensions;
using CvPoint = OpenCvSharp.Point;
using CvSize = OpenCvSharp.Size;
// Import only TensorPrimitives to avoid a Tensor<T> conflict with ONNX Runtime.
using TensorPrimitives = System.Numerics.Tensors.TensorPrimitives;
using log4net;

namespace PaddleOCRSharp
{
    public class PaddleOCREngine : IDisposable
    {
        // Replaced only under _gate, by RebuildDetector, when the dialogue area's detector shape changes.
        private InferenceSession _detSession;
        private readonly string _detModelPath;
        // Zero until the first DirectML run. Remember a failed shape to avoid rebuilding on every tick.
        private long _detectorShape;
        private long _detectorShapeFailed;
        private readonly InferenceSession _recSession;

        // DirectML optimizes only the first shape per session. PP-OCRv6 Small took 35.0 ms for a 640 px row
        // after warming at 320 px, versus 4.7 ms in its own session. CPU has no such penalty.
        private readonly Dictionary<int, InferenceSession> _recPool =
            new Dictionary<int, InferenceSession>();
        private readonly string _recModelPath;
        private readonly PendingWidths _pending = new();
        // Asking costs microseconds, while every wide row reads 50 to 80 ms slower until the answer changes.
        internal static readonly TimeSpan SessionRoomRetry = TimeSpan.FromSeconds(5);
        // Rows read per width step since the reader started. Written under _gate. An outdated count does no harm.
        private readonly int[] _rowsPerStep = new int[MaxSessionWidth / RecognitionWidthStep + 1];
        private readonly List<string> _labels;
        private readonly OCRParameter _parameter;

        // Serialize native calls to avoid DirectML resource-pool races in ONNX Runtime 1.23.x.
        // Hold the gate across all crops so disposal cannot free a handle between calls.
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        // When the read that holds the gate took it (Stopwatch ticks); 0 while nobody does.
        private long _heldSince;
        private volatile bool _disposed;

        private void EnterGate(CancellationToken token)
        {
            _gate.Wait(token);
            Volatile.Write(ref _heldSince, Stopwatch.GetTimestamp());
        }

        private bool TryEnterGate()
        {
            if (!_gate.Wait(0)) return false;
            Volatile.Write(ref _heldSince, Stopwatch.GetTimestamp());
            return true;
        }

        private void LeaveGate()
        {
            Volatile.Write(ref _heldSince, 0);
            _gate.Release();
        }

        public TimeSpan BusyFor =>
            Volatile.Read(ref _heldSince) is var since and not 0 ? Stopwatch.GetElapsedTime(since) : TimeSpan.Zero;

        public bool IsDisposed => _disposed;

        public bool IsUsingGpu { get; private set; }

        public string ExecutionProvider { get; private set; } = "CPUExecutionProvider";

        public string ModelName { get; private set; } = "PaddleOCR";

        // Zero until the first warm-up finishes.
        public TimeSpan LastWarmUp { get; private set; }

        private const int DetMinSize = 3;

        // Honor the configured box threshold.
        // PaddleOCR's default is 0.6 and a fixed 0.7 rejects more boxes.
        private int DetMaxSize => Math.Max(32, _parameter.max_side_len);
        private float DetBoxScoreThreshold => Clamp(_parameter.det_db_box_thresh, 0f, 1f);
        private float DetBoxThreshold => Clamp(_parameter.det_db_thresh, 0f, 1f);
        private float DetUnclipRatio => Math.Max(0.1f, _parameter.det_db_unclip_ratio);
        private int RecImgHeight => Math.Max(8, _parameter.rec_img_h);
        private float RecScoreThreshold => Clamp(_parameter.rec_score_thresh, 0f, 1f);
        private const int RecognitionWidthStep = 320;
        private const int RecognitionMaxWidth = 3200;

        private static T Clamp<T>(T value, T min, T max) where T : IComparable<T>
        {
            if (value.CompareTo(min) < 0) return min;
            if (value.CompareTo(max) > 0) return max;
            return value;
        }

        // PaddleOCR V6 uses a 320 px base and supports widths through 3200 px.
        // Buckets preserve aspect ratio and avoid compiling a different shape for each line.
        internal static int GetRecognitionInputWidth(
            int sourceWidth, int sourceHeight, int recognitionHeight)
        {
            if (sourceWidth <= 0 || sourceHeight <= 0)
                return RecognitionWidthStep;

            int height = Math.Max(8, recognitionHeight);
            double scaled = height * (sourceWidth / (double)sourceHeight);
            int contentWidth = Math.Max(16, (int)Math.Ceiling(scaled));
            int bucket = ((contentWidth + RecognitionWidthStep - 1) /
                          RecognitionWidthStep) * RecognitionWidthStep;
            return Clamp(bucket, RecognitionWidthStep, RecognitionMaxWidth);
        }

        private static Mat SafeClone(Mat src)
        {
            if (src == null)
                throw new ArgumentNullException(nameof(src));

            if (src.IsDisposed)
                throw new ObjectDisposedException(nameof(src), "Mat object has been disposed");

            try
            {
                if (src.Empty())
                {
                    var size = src.Size();
                    var type = src.Type();
                    return new Mat(size, type);
                }

                // CopyTo gives the new Mat independent storage to avoid native access violations.
                var result = new Mat();
                src.CopyTo(result);
                return result;
            }
            catch (AccessViolationException)
            {
                try
                {
                    return src.Clone();
                }
                catch (AccessViolationException ex)
                {
                    string sizeInfo = "Unknown";
                    string typeInfo = "Unknown";
                    try
                    {
                        if (!src.IsDisposed)
                        {
                            sizeInfo = src.Size().ToString();
                            typeInfo = src.Type().ToString();
                        }
                    }
                    catch
                    {
                        Logger.Log.Error($"Failed to clone Mat object: Mat may be corrupted or memory has been released. Size={sizeInfo}, Type={typeInfo}, IsDisposed={src.IsDisposed}");
                    }

                    throw new InvalidOperationException(
                        $"Failed to clone Mat object: Mat may be corrupted or memory has been released. Size={sizeInfo}, Type={typeInfo}, IsDisposed={src.IsDisposed}", ex);
                }
            }
            catch (Exception ex)
            {
                if (ex is AccessViolationException)
                    throw;

                string sizeInfo = "Unknown";
                string typeInfo = "Unknown";
                try
                {
                    if (!src.IsDisposed)
                    {
                        sizeInfo = src.Size().ToString();
                        typeInfo = src.Type().ToString();
                    }
                }
                catch
                {
                    Logger.Log.Error(
                        $"Failed to clone Mat object: Mat may be corrupted or memory has been released. Size={sizeInfo}, Type={typeInfo}, IsDisposed={src.IsDisposed} ex = {ex.Message}");
                }

                throw new InvalidOperationException(
                    $"Failed to clone Mat object: {ex.GetType().Name} - {ex.Message}. Size={sizeInfo}, Type={typeInfo}, IsDisposed={src.IsDisposed}", ex);
            }
        }

        internal static List<string> LoadLabelsFromYaml(string yamlPath)
        {
            var labels = new List<string>();
            var lines = File.ReadAllLines(yamlPath, System.Text.Encoding.UTF8);
            bool inCharacterDict = false;
            var regex = new System.Text.RegularExpressions.Regex(@"^\s*-\s*(.+)");

            foreach (var line in lines)
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("character_dict:"))
                {
                    inCharacterDict = true;
                    continue;
                }
                else if (inCharacterDict)
                {
                    var match = regex.Match(line);
                    if (match.Success)
                    {
                        var label = ParseYamlListScalar(match.Groups[1].Value);
                        labels.Add(label);
                    }
                    else if (!string.IsNullOrWhiteSpace(trimmed))
                    {
                        break;
                    }
                }
            }

            if (labels.Count == 0)
            {
                throw new InvalidOperationException($"Failed to read character dictionary from YAML file: {yamlPath}");
            }

            return labels;
        }

        // PP-OCRv6 quotes punctuation in character_dict.
        // Keeping YAML quotes corrupts the decoded alphabet.
        internal static string ParseYamlListScalar(string rawValue)
        {
            string value = (rawValue ?? string.Empty).TrimStart();
            if (value.Length >= 2 && value[0] == '\'' && value[value.Length - 1] == '\'')
            {
                return value.Substring(1, value.Length - 2).Replace("''", "'");
            }

            if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
            {
                return value.Substring(1, value.Length - 2)
                    .Replace("\\\"", "\"")
                    .Replace("\\\\", "\\")
                    .Replace("\\n", "\n")
                    .Replace("\\r", "\r")
                    .Replace("\\t", "\t");
            }

            return value.TrimEnd();
        }

        public PaddleOCREngine(OCRModelConfig config, OCRParameter parameter = null)
        {
            if (config == null)
                throw new ArgumentNullException(nameof(config));

            if (parameter == null)
                parameter = new OCRParameter();
            _parameter = parameter;
            ModelName = string.IsNullOrWhiteSpace(config.model_name)
                ? "PaddleOCR"
                : config.model_name;

            if (!File.Exists(config.det_infer))
                throw new FileNotFoundException($"Detection model file not found: {config.det_infer}");
            if (!File.Exists(config.rec_infer))
                throw new FileNotFoundException($"Recognition model file not found: {config.rec_infer}");

            // Prefer the embedded inference.yml dictionary and fall back to the keys file.
            var inferenceYmlPath = Path.Combine(Path.GetDirectoryName(config.rec_infer), "inference.yml");
            if (File.Exists(inferenceYmlPath))
            {
                _labels = LoadLabelsFromYaml(inferenceYmlPath);
            }
            else if (!string.IsNullOrEmpty(config.keys) && File.Exists(config.keys))
            {
                _labels = File.ReadAllLines(config.keys).ToList();
            }
            else
            {
                throw new FileNotFoundException($"Character dictionary file not found: {inferenceYmlPath} or {config.keys}");
            }

            _detModelPath = config.det_infer;

            if (parameter.use_gpu)
            {
                try
                {
                    using var gpuOptions = CreateSessionOptions(parameter, useDirectML: true);
                    _detSession = new InferenceSession(config.det_infer, gpuOptions);
                    _recSession = new InferenceSession(config.rec_infer, gpuOptions);
                    _recModelPath = config.rec_infer;
                    _recPool[WarmUpRecognitionWidth] = _recSession;
                    IsUsingGpu = true;
                    ExecutionProvider = "DmlExecutionProvider";
                    Logger.Log.Info($"OCR engine initialized with DirectML GPU acceleration (device {parameter.gpu_id})");
                }
                catch (Exception ex)
                {
                    // Release partial GPU sessions before creating CPU replacements.
                    IsUsingGpu = false;
                    ExecutionProvider = "CPUExecutionProvider";
                    Logger.Log.Warn($"DirectML GPU initialization failed, falling back to CPU: {ex.Message}");

                    _detSession?.Dispose();
                    _recSession?.Dispose();
                    _detSession = null;
                    _recSession = null;

                    using var cpuOptions = CreateSessionOptions(parameter, useDirectML: false);
                    _detSession = new InferenceSession(config.det_infer, cpuOptions);
                    _recSession = new InferenceSession(config.rec_infer, cpuOptions);
                    Logger.Log.Info("OCR engine initialized with CPU execution provider (GPU fallback)");
                }
            }
            else
            {
                using var cpuOptions = CreateSessionOptions(parameter, useDirectML: false);
                _detSession = new InferenceSession(config.det_infer, cpuOptions);
                _recSession = new InferenceSession(config.rec_infer, cpuOptions);
                IsUsingGpu = false;
                ExecutionProvider = "CPUExecutionProvider";
                Logger.Log.Info("OCR engine initialized with CPU execution provider (GPU disabled in settings)");
            }
        }

        // Cap dedicated sessions at six widths through 1920 px.
        // Each costs 100–200 MB, so rare wider rows use the primary.
        private const int MaxSessionWidth = 6 * RecognitionWidthStep;

        // One slot per shape. The idle tick only asks whether work is due.
        // Selection and all changes run under the reader gate.
        internal sealed class PendingWidths
        {
            private readonly long[] _due = new long[MaxSessionWidth / RecognitionWidthStep + 1];
            private readonly int[] _failures = new int[MaxSessionWidth / RecognitionWidthStep + 1];
            private long _roomAt;
            private int _last;

            public void Miss(int width)
            {
                ref long due = ref _due[width / RecognitionWidthStep];
                if (due == 0) due = 1;
            }

            public bool Due(int width, long now)
            {
                long at = _due[width / RecognitionWidthStep];
                return at > 0 && now >= at && now >= _roomAt;
            }

            public int Next(long now)
            {
                for (int i = 1; i <= _due.Length; i++)
                {
                    int width = (_last + i) % _due.Length * RecognitionWidthStep;
                    if (Due(width, now)) return width;
                }
                return 0;
            }

            public void Refused(long now)
            {
                if (_roomAt == 0) Logger.Log.Info("No memory to spare for another recognition session. New row widths read slower for now.");
                _roomAt = now + (long)SessionRoomRetry.TotalMilliseconds;
            }

            public void Failed(int width, long now)
            {
                _last = width / RecognitionWidthStep;
                // A failed build can stall a read. Back off just this width, up to five minutes.
                _failures[_last] = Math.Min(7, _failures[_last] + 1);
                _due[_last] = now + Math.Min(300_000, 5000 << (_failures[_last] - 1));
            }

            public void Ready(int width)
            {
                _last = width / RecognitionWidthStep;
                _due[_last] = 0;
            }
        }

        // Hold _gate. Use the primary session for a new width until its own session is ready.
        // This preserves the input pixels and recognition result at the cost of a slower first read.
        private InferenceSession GetRecognitionSession(int inputWidth)
        {
            if (!IsUsingGpu) return _recSession;
            if (inputWidth <= MaxSessionWidth) _rowsPerStep[inputWidth / RecognitionWidthStep]++;

            if (_recPool.TryGetValue(inputWidth, out var pooled)) return pooled;

            if (inputWidth > RecognitionWidthStep && inputWidth <= MaxSessionWidth) _pending.Miss(inputWidth);
            return _recSession;
        }

        // Release the reader before scheduling compilation.
        // A failed or cancelled read must not give the device more work.
        private void LeaveGateAfterRead(bool succeeded)
        {
            bool prepare = succeeded && HasPendingWidth;
            LeaveGate();
            if (prepare) _ = System.Threading.Tasks.Task.Run(PrepareNextWidth);
        }

        /// <summary>The wide rows read since this reader started, per input width. Empty on the processor.</summary>
        public IReadOnlyDictionary<int, int> WideRowsRead()
        {
            var rows = new Dictionary<int, int>();
            for (int step = 2; step < _rowsPerStep.Length; step++)
                if (_rowsPerStep[step] > 0) rows[step * RecognitionWidthStep] = _rowsPerStep[step];
            return rows;
        }

        /// <summary>
        /// Builds the session of a width before a row needs it. Holds the reader for 0.2 to 0.8 s, so call it off the UI thread
        /// and only while no read is due. A deferred width stays queued for a later read or idle tick.
        /// </summary>
        public bool PrepareWidth(int inputWidth) =>
            !_disposed && IsUsingGpu &&
            (inputWidth <= RecognitionWidthStep || inputWidth > MaxSessionWidth || inputWidth % RecognitionWidthStep != 0 ||
             BuildWidth(inputWidth));

        public bool HasPendingWidth => IsUsingGpu && !_disposed && _pending.Next(Environment.TickCount64) != 0;

        public bool PrepareNextWidth() => IsUsingGpu && !_disposed && BuildWidth(0);

        // Compile under the gate to avoid concurrent device use.
        // Build only one width per successful read so readers get a turn.
        private bool BuildWidth(int inputWidth)
        {
            InferenceSession built = null;
            bool entered = false;
            try
            {
                using var raised = new RaisedPriority(true);
                EnterGate(CancellationToken.None);
                entered = true;
                long now = Environment.TickCount64;
                if (inputWidth == 0) inputWidth = _pending.Next(now);
                if (_disposed || inputWidth == 0 || _recPool.ContainsKey(inputWidth)) return true;
                _pending.Miss(inputWidth);
                if (!_pending.Due(inputWidth, now)) return false;
                if (_parameter.may_add_rec_session is { } mayAdd && !mayAdd(_recPool.Count))
                {
                    _pending.Refused(now);
                    return false;
                }

                var timer = Stopwatch.StartNew();
                using (SessionOptions options = CreateSessionOptions(_parameter, useDirectML: true))
                    built = new InferenceSession(_recModelPath, options);
                using (var runOptions = new RunOptions())
                using (var blank = new Mat(RecImgHeight, inputWidth, MatType.CV_8UC3, new Scalar(127.5, 127.5, 127.5)))
                using (RunOnPooledInput(built, blank, FillRecognitionInput, runOptions)) { }

                // Dispose may have timed out waiting for the gate and marked the engine dead meanwhile.
                if (_disposed) return true;
                _recPool[inputWidth] = built;
                _pending.Ready(inputWidth);
                built = null;
                Logger.Log.Info(
                    $"OCR recognition session added for width {inputWidth} in {timer.ElapsedMilliseconds}ms " +
                    $"({_recPool.Count}/{MaxSessionWidth / RecognitionWidthStep} in use).");
            }
            catch (ObjectDisposedException) when (_disposed) { }
            catch (Exception ex)
            {
                // Warn: rows of this width keep reading, only slower. A lost device surfaces on the next read.
                if (entered && inputWidth != 0) _pending.Failed(inputWidth, Environment.TickCount64);
                Logger.Log.Warn($"Could not create a recognition session for width {inputWidth}, using the primary session for now: {ex.Message}");
                return false;
            }
            finally
            {
                built?.Dispose();
                if (entered)
                {
                    try { LeaveGate(); } catch (ObjectDisposedException) { }
                }
            }
            return true;
        }

        // A demanding game keeps every core busy, and a reading thread of normal priority then waits between its steps:
        // a read took 103 ms instead of 48, a new width 763 ms instead of 434. With a core to spare nothing changes.
        private readonly ref struct RaisedPriority
        {
            private readonly ThreadPriority? _before;

            public RaisedPriority(bool raise)
            {
                Thread thread = Thread.CurrentThread;
                if (!raise || thread.Priority >= ThreadPriority.AboveNormal) return;
                _before = thread.Priority;
                thread.Priority = ThreadPriority.AboveNormal;
            }

            public void Dispose()
            {
                if (_before is { } before) Thread.CurrentThread.Priority = before;
            }
        }

        private static SessionOptions CreateSessionOptions(OCRParameter parameter, bool useDirectML)
        {
            var options = new SessionOptions
            {
                IntraOpNumThreads = parameter.cpu_math_library_num_threads > 0
                    ? parameter.cpu_math_library_num_threads
                    : 2,
                InterOpNumThreads = 1,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                // DirectML forbids memory patterns and parallel graph execution.
                // Either can force an unintended CPU fallback.
                EnableMemoryPattern = !useDirectML,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            };

            if (useDirectML)
            {
                // ONNX Runtime chooses the first compatible provider. Register DirectML first
                // and expect failure if its native DLL is missing.
                options.AppendExecutionProvider_DML(parameter.gpu_id);
                Logger.Log.Debug($"Appended DirectML execution provider (device {parameter.gpu_id})");
            }

            options.AppendExecutionProvider_CPU();

            return options;
        }

        public OCRResult DetectText(string imagefile)
        {
            if (!File.Exists(imagefile))
                throw new FileNotFoundException($"File not found: {imagefile}");

            using var image = new Bitmap(imagefile);
            return DetectText(image);
        }

        public OCRResult DetectText(Image image)
        {
            if (image == null)
                throw new ArgumentNullException(nameof(image));

            var bitmap = image as Bitmap;
            if (bitmap == null)
                throw new ArgumentException("Image must be a Bitmap", nameof(image));

            using var mat = bitmap.ToMat();
            return DetectTextFromMat(mat);
        }

        public OCRResult DetectText(byte[] imagebyte)
        {
            if (imagebyte == null)
                throw new ArgumentNullException(nameof(imagebyte));

            using var ms = new MemoryStream(imagebyte);
            using var image = new Bitmap(ms);
            return DetectText(image);
        }

        public OCRResult DetectTextFromMat(Mat src, CancellationToken cancellationToken = default)
        {
            if (src == null || src.IsDisposed || src.Empty())
                throw new ArgumentException("Invalid Mat object", nameof(src));

            if (_disposed)
                throw new ObjectDisposedException(nameof(PaddleOCREngine));

            EnterGate(cancellationToken);
            return DetectHoldingGate(src, cancellationToken);
        }

        // Waiting behind another read would consume the live timeout
        // and make a busy engine look stalled.
        public bool TryDetectTextFromMat(Mat src, out OCRResult result, CancellationToken cancellationToken = default)
        {
            result = null;
            if (src == null || src.IsDisposed || src.Empty())
                throw new ArgumentException("Invalid Mat object", nameof(src));
            if (_disposed)
                throw new ObjectDisposedException(nameof(PaddleOCREngine));
            if (!TryEnterGate()) return false;
            result = DetectHoldingGate(src, cancellationToken);
            return true;
        }

        // The caller acquired _gate. This method releases it.
        private OCRResult DetectHoldingGate(Mat src, CancellationToken cancellationToken)
        {
            bool succeeded = false;
            try
            {
                // Reading on the processor is all work: there the game's threads go first.
                using var raised = new RaisedPriority(IsUsingGpu);
                if (_disposed)
                    throw new ObjectDisposedException(nameof(PaddleOCREngine));

                using var runOptions = new RunOptions();
                using var cancellationRegistration = cancellationToken.Register(() =>
                {
                    try { runOptions.Terminate = true; }
                    catch (ObjectDisposedException) { /* inference already completed */ }
                });

                string inferenceStage = "detection";
                var totalTimer = Stopwatch.StartNew();
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var stageTimer = Stopwatch.StartNew();
                    var rects = DetectTextRegions(src, runOptions, cancellationToken);
                    long detectionMs = stageTimer.ElapsedMilliseconds;

                    var textBlocks = new List<TextBlock>();
                    long recognitionMs = 0;
                    if (rects.Length > 0)
                    {
                        var croppedMats = new List<Mat>();
                        var validRectIndices = new List<int>();
                        try
                        {
                            var srcSize = src.Size();
                            for (int i = 0; i < rects.Length; i++)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                var rect = rects[i];
                                var croppedRect = GetCroppedRect(rect.BoundingRect(), srcSize);

                                if (croppedRect.X < 0 || croppedRect.Y < 0 ||
                                    croppedRect.X + croppedRect.Width > srcSize.Width ||
                                    croppedRect.Y + croppedRect.Height > srcSize.Height ||
                                    croppedRect.Width <= 0 || croppedRect.Height <= 0)
                                {
                                    continue;
                                }

                                var roi = src[croppedRect];
                                croppedMats.Add(roi);
                                validRectIndices.Add(i); // Keep the source index when a crop is skipped
                            }

                            inferenceStage = "recognition";
                            stageTimer.Restart();
                            var results = RecognizeText(croppedMats.ToArray(), runOptions, cancellationToken);
                            recognitionMs = stageTimer.ElapsedMilliseconds;
                            for (int i = 0; i < results.Count && i < validRectIndices.Count; i++)
                            {
                                if (string.IsNullOrWhiteSpace(results[i].Text) ||
                                    results[i].Score < RecScoreThreshold)
                                {
                                    continue;
                                }

                                var originalIndex = validRectIndices[i];
                                var textBlock = new TextBlock
                                {
                                    Text = results[i].Text,
                                    Score = results[i].Score,
                                    BoxPoints = GetBoxPoints(rects[originalIndex])
                                };
                                textBlocks.Add(textBlock);
                            }
                        }
                        finally
                        {
                            foreach (var mat in croppedMats)
                                mat.Dispose();
                        }
                    }

                    totalTimer.Stop();
                    // Built only when written: this runs on every read, and the root level is INFO.
                    string Timing() =>
                        $"OCR inference: provider={ExecutionProvider}, source={src.Width}x{src.Height}, " +
                        $"detection={detectionMs}ms, regions={rects.Length}, " +
                        $"recognition={recognitionMs}ms, accepted={textBlocks.Count}, " +
                        $"total={totalTimer.ElapsedMilliseconds}ms";
                    if (totalTimer.ElapsedMilliseconds >= 2000)
                        Logger.Log.Warn(Timing());
                    else if (Logger.Log.IsDebugEnabled)
                        Logger.Log.Debug(Timing());

                    succeeded = true;
                    return new OCRResult
                    {
                        TextBlocks = textBlocks,
                        Text = string.Join("\n", textBlocks.Select(tb => tb.Text))
                    };
                }
                catch (Exception ex) when (cancellationToken.IsCancellationRequested)
                {
                    Logger.Log.Warn(
                        $"OCR inference cancelled during {inferenceStage} after " +
                        $"{totalTimer.ElapsedMilliseconds}ms (provider={ExecutionProvider}, " +
                        $"source={src.Width}x{src.Height}).");
                    throw new OperationCanceledException(
                        $"OCR inference was cancelled during {inferenceStage}.",
                        ex,
                        cancellationToken);
                }
            }
            finally
            {
                LeaveGateAfterRead(succeeded);
            }
        }

        // Skip busy engines. A pre-cropped line needs only recognition, avoiding an extra DirectML detector shape.
        // Short lines use the width compiled during warm-up.
        public bool TryRecognizeLine(Mat line, out string text, out float score, CancellationToken cancellationToken = default)
        {
            text = string.Empty;
            score = 0f;
            if (line == null || line.IsDisposed || line.Empty())
                throw new ArgumentException("Invalid Mat object", nameof(line));
            if (_disposed || !TryEnterGate()) return false;
            bool succeeded = false;
            try
            {
                if (_disposed) return false;
                using var runOptions = new RunOptions();
                using var cancellationRegistration = cancellationToken.Register(() =>
                {
                    try { runOptions.Terminate = true; }
                    catch (ObjectDisposedException) { /* inference already completed */ }
                });
                var results = RecognizeText(new[] { line }, runOptions, cancellationToken);
                succeeded = true;
                if (results.Count == 0) return true;
                text = results[0].Text ?? string.Empty;
                score = results[0].Score;
                return true;
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("Line recognition was cancelled.", ex, cancellationToken);
            }
            finally
            {
                LeaveGateAfterRead(succeeded);
            }
        }

        private RotatedRect[] DetectTextRegions(
            Mat src, RunOptions runOptions, CancellationToken cancellationToken)
            => DetectTextRegions(src, runOptions, cancellationToken, _detSession);

        private RotatedRect[] DetectTextRegions(
            Mat src, RunOptions runOptions, CancellationToken cancellationToken, InferenceSession session)
        {
            if (src == null || src.IsDisposed || src.Empty())
                throw new ArgumentException("Invalid Mat object", nameof(src));

            using var padded = src.Channels() switch
            {
                4 => src.CvtColor(ColorConversionCodes.BGRA2BGR),
                1 => src.CvtColor(ColorConversionCodes.GRAY2BGR),
                _ => SafeClone(src)
            };

            using var resized = ResizeImage(padded, DetMaxSize);
            var resizedSize = new CvSize(resized.Width, resized.Height);
            using var padded32 = PadTo32(resized);

            cancellationToken.ThrowIfCancellationRequested();
            using var outputs = RunOnPooledInput(session, padded32, FillDetectionInput, runOptions);
            // DirectML binds the session's fast path to the first shape it runs: remember which one that was.
            if (ReferenceEquals(session, _detSession) && Volatile.Read(ref _detectorShape) == 0)
                Volatile.Write(ref _detectorShape, PackShape(padded32.Size()));
            var output = outputs.First().AsTensor<float>();

            using var pinned = PinnedOutput(output, out Mat pred);
            using var _ = pred;

            using var cbuf = new Mat();
            using var roi = pred[new Rect(0, 0, resizedSize.Width, resizedSize.Height)];
            roi.ConvertTo(cbuf, MatType.CV_8UC1, 255);

            using var binary = cbuf.Threshold((int)(DetBoxThreshold * 255), 255, ThresholdTypes.Binary);
            using var dilated = new Mat();
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new CvSize(2, 2));
            Cv2.Dilate(binary, dilated, kernel);

            var contours = dilated.FindContoursAsArray(RetrievalModes.List, ContourApproximationModes.ApproxSimple);
            var scaleRate = 1.0 * src.Width / resizedSize.Width;

            var rects = contours
                .Where(x => GetScore(x, pred) > DetBoxScoreThreshold)
                .Select(Cv2.MinAreaRect)
                .Where(x => x.Size.Width > DetMinSize && x.Size.Height > DetMinSize)
                .Select(rect =>
                {
                    var minEdge = Math.Min(rect.Size.Width, rect.Size.Height);
                    var newSize = new Size2f(
                        (rect.Size.Width + DetUnclipRatio * minEdge) * scaleRate,
                        (rect.Size.Height + DetUnclipRatio * minEdge) * scaleRate);
                    return new RotatedRect(rect.Center * scaleRate, newSize, rect.Angle);
                })
                .OrderBy(v => v.Center.Y)
                .ThenBy(v => v.Center.X)
                .ToArray();

            return rects;
        }

        private List<(string Text, float Score)> RecognizeText(
            Mat[] srcs, RunOptions runOptions, CancellationToken cancellationToken)
        {
            if (srcs.Length == 0)
                return new List<(string Text, float Score)>();

            var results = new List<(string Text, float Score)>();
            foreach (var src in srcs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (src == null || src.IsDisposed || src.Empty())
                {
                    results.Add((string.Empty, 0f));
                    continue;
                }

                using var channel3 = src.Channels() switch
                {
                    4 => src.CvtColor(ColorConversionCodes.BGRA2BGR),
                    1 => src.CvtColor(ColorConversionCodes.GRAY2BGR),
                    _ => SafeClone(src)
                };

                // Pad without stretching the text.
                // Mid-gray maps to normalized zero as required by PaddleOCR.
                var ratio = channel3.Width / (double)channel3.Height;
                int contentWidth = (int)Math.Ceiling(RecImgHeight * ratio);
                contentWidth = Clamp(contentWidth, 16, RecognitionMaxWidth);
                int inputWidth = GetRecognitionInputWidth(
                    channel3.Width, channel3.Height, RecImgHeight);
                InferenceSession recSession = GetRecognitionSession(inputWidth);
                using var padded = new Mat(
                    RecImgHeight,
                    inputWidth,
                    MatType.CV_8UC3,
                    new Scalar(127.5, 127.5, 127.5));
                using (var content = new Mat(padded, new Rect(0, 0, contentWidth, RecImgHeight)))
                {
                    Cv2.Resize(channel3, content, new CvSize(contentWidth, RecImgHeight));
                }

                // Normalize to [-1, 1].
                using var outputs = RunOnPooledInput(recSession, padded, FillRecognitionInput, runOptions);
                var output = outputs.First().AsTensor<float>();

                results.Add(DecodeText(output, _labels));
            }

            return results;
        }

        // All 150 sampled Genshin frames produced 960×224 inputs after scaling the long edge to 960
        // and padding both dimensions to multiples of 32. Use that shape when no region is configured.
        private const int FallbackDetectorHeight = 224;
        private const int FallbackDetectorWidth = 960;

        // Warm only the most frequent width. Extra shapes consume the GPU budget without gaining a fast path.
        // Of 434 regions, 42.6% used 320 px, then 1600 (18.9%), 1280 (15.9%), 640 (12.4%), 960 (9.2%) and 1920 (0.9%).
        private const int WarmUpRecognitionWidth = 320;

        // Compile lazily loaded kernels before live dialogue can time out. Elapsed time determines GPU suitability.
        // Stop if the remaining budget cannot cover the slowest shape so far. Cancellation can leave a kernel half compiled.
        public TimeSpan WarmUp(TimeSpan timeout) => WarmUp(timeout, null);

        // Pass a blank capture through the real resize and padding path
        // so the detector warms at the exact input size.
        public TimeSpan WarmUp(TimeSpan timeout, CvSize? captureRegion)
        {
            if (timeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(timeout));
            if (_disposed)
                throw new ObjectDisposedException(nameof(PaddleOCREngine));

            using var cts = new CancellationTokenSource(timeout);
            CancellationToken token = cts.Token;
            EnterGate(token);
            var timer = Stopwatch.StartNew();
            try
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(PaddleOCREngine));

                using var runOptions = new RunOptions();
                using var cancellationRegistration = token.Register(() =>
                {
                    try { runOptions.Terminate = true; }
                    catch (ObjectDisposedException) { }
                });

                long slowestShapeMs = 0;
                int shapesWarmed = 0;
                bool budgetExhausted = false;

                bool HasBudgetForAnotherShape()
                {
                    if (slowestShapeMs <= 0) return true;
                    long remainingMs = (long)timeout.TotalMilliseconds - timer.ElapsedMilliseconds;
                    if (remainingMs > slowestShapeMs) return true;
                    budgetExhausted = true;
                    return false;
                }

                // Blank images are intentional: the graph is compiled and
                // validated without manufacturing OCR text.
                (int detWidth, int detHeight) = WarmUpDetectorShape(captureRegion);

                if (HasBudgetForAnotherShape())
                {
                    token.ThrowIfCancellationRequested();
                    long shapeStartMs = timer.ElapsedMilliseconds;
                    using (var detectorInput = new Mat(
                        detHeight, detWidth, MatType.CV_8UC3, Scalar.All(0)))
                    {
                        _ = DetectTextRegions(detectorInput, runOptions, token);
                    }
                    slowestShapeMs = Math.Max(slowestShapeMs, timer.ElapsedMilliseconds - shapeStartMs);
                    shapesWarmed++;
                }

                // Recognition remains batch=1, so this also matches the exact
                // production tensor layout.
                if (HasBudgetForAnotherShape())
                {
                    token.ThrowIfCancellationRequested();
                    long shapeStartMs = timer.ElapsedMilliseconds;
                    using (var recognitionInput = new Mat(
                        RecImgHeight, WarmUpRecognitionWidth, MatType.CV_8UC3,
                        new Scalar(127.5, 127.5, 127.5)))
                    {
                        _ = RecognizeText(new[] { recognitionInput }, runOptions, token);
                    }
                    slowestShapeMs = Math.Max(slowestShapeMs, timer.ElapsedMilliseconds - shapeStartMs);
                    shapesWarmed++;
                }

                timer.Stop();
                const int totalShapes = 2;
                string budgetNote = budgetExhausted
                    ? $" — stopped early, {timeout.TotalSeconds:F0}s budget would not fit another shape " +
                      $"(slowest so far {slowestShapeMs}ms)"
                    : string.Empty;
                Logger.Log.Info(
                    $"OCR warm-up completed in {timer.ElapsedMilliseconds}ms " +
                    $"(provider={ExecutionProvider}, model={ModelName}, " +
                    $"det={detWidth}x{detHeight}, rec={WarmUpRecognitionWidth}, " +
                    $"shapes={shapesWarmed}/{totalShapes}){budgetNote}.");
                LastWarmUp = timer.Elapsed;
                return timer.Elapsed;
            }
            catch (Exception ex) when (cts.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"OCR warm-up exceeded {timeout.TotalSeconds:F0}s " +
                    $"(provider={ExecutionProvider}, model={ModelName}).",
                    ex);
            }
            finally
            {
                LeaveGate();
            }
        }

        private static (int Width, int Height) WarmUpDetectorShape(CvSize? captureRegion) =>
            captureRegion is { Width: > 0, Height: > 0 } region
                ? (region.Width, region.Height)
                : (FallbackDetectorWidth, FallbackDetectorHeight);

        public static CvSize WarmUpDetectorSize(CvSize? captureRegion)
        {
            (int width, int height) = WarmUpDetectorShape(captureRegion);
            return new CvSize(width, height);
        }

        // Match OpenCV's nearest-even rounding before padding to a multiple of 32.
        internal static CvSize DetectorInputShape(CvSize frame, int maxSide)
        {
            double scale = 1.0 * maxSide / Math.Max(frame.Width, frame.Height);
            int width = scale < 1.0 ? (int)Math.Round(frame.Width * scale) : frame.Width;
            int height = scale < 1.0 ? (int)Math.Round(frame.Height * scale) : frame.Height;
            return new CvSize(32 * (int)Math.Ceiling(width / 32.0), 32 * (int)Math.Ceiling(height / 32.0));
        }

        private static long PackShape(CvSize shape) => ((long)shape.Width << 32) | (uint)shape.Height;

        private static CvSize UnpackShape(long packed) => new CvSize((int)(packed >> 32), (int)(packed & 0xFFFFFFFF));

        public CvSize? DetectorShape
        {
            get
            {
                long packed = Volatile.Read(ref _detectorShape);
                return packed == 0 ? null : UnpackShape(packed);
            }
        }

        public bool NeedsDetectorFor(CvSize frame)
        {
            if (_disposed || !IsUsingGpu || frame.Width <= 0 || frame.Height <= 0) return false;
            long current = Volatile.Read(ref _detectorShape);
            if (current == 0) return false; // the first read compiles whatever shape it brings
            long wanted = PackShape(DetectorInputShape(frame, DetMaxSize));
            return wanted != current && wanted != Volatile.Read(ref _detectorShapeFailed);
        }

        // Rebuilding can block for about a second. Never call on the UI thread.
        public bool PrepareDetectorFor(CvSize frame, TimeSpan budget) =>
            NeedsDetectorFor(frame) && RebuildDetector(frame, budget);

        // Compile under the gate before swapping sessions.
        // Keep the existing detector on failure and dispose it only after success.
        internal bool RebuildDetector(CvSize frame, TimeSpan budget)
        {
            if (frame.Width <= 0 || frame.Height <= 0)
                throw new ArgumentOutOfRangeException(nameof(frame));
            if (_disposed) return false;

            CvSize shape = DetectorInputShape(frame, DetMaxSize);
            CvSize? previous = DetectorShape;
            using var cts = new CancellationTokenSource(budget);
            InferenceSession built = null;
            bool entered = false;
            var timer = Stopwatch.StartNew();
            try
            {
                EnterGate(cts.Token);
                entered = true;
                if (_disposed) return false;

                using (SessionOptions options = CreateSessionOptions(_parameter, IsUsingGpu))
                    built = new InferenceSession(_detModelPath, options);
                long buildMs = timer.ElapsedMilliseconds;

                using var runOptions = new RunOptions();
                using var cancellationRegistration = cts.Token.Register(() =>
                {
                    try { runOptions.Terminate = true; }
                    catch (ObjectDisposedException) { }
                });
                using (var blank = new Mat(frame.Height, frame.Width, MatType.CV_8UC3, Scalar.All(0)))
                    _ = DetectTextRegions(blank, runOptions, cts.Token, built);

                // Dispose may have timed out waiting for the gate and marked the engine dead meanwhile.
                if (_disposed) return false;
                InferenceSession old = _detSession;
                _detSession = built;
                built = null;
                Volatile.Write(ref _detectorShape, PackShape(shape));
                old?.Dispose();
                Logger.Log.Info(
                    $"OCR detector rebuilt for a {frame.Width}x{frame.Height} area in {timer.ElapsedMilliseconds}ms " +
                    $"(session {buildMs}ms, compile {timer.ElapsedMilliseconds - buildMs}ms, " +
                    $"provider={ExecutionProvider}, det={shape.Width}x{shape.Height}, " +
                    $"was {(previous is { } was ? $"{was.Width}x{was.Height}" : "none")}).");
                return true;
            }
            catch (Exception ex)
            {
                // Warn: the old detector keeps reading, only slower. A lost device surfaces on the next read.
                Volatile.Write(ref _detectorShapeFailed, PackShape(shape));
                Logger.Log.Warn(
                    $"OCR detector rebuild for a {frame.Width}x{frame.Height} area failed after " +
                    $"{timer.ElapsedMilliseconds}ms ({ex.GetType().Name}: {ex.Message}); keeping the current detector.");
                return false;
            }
            finally
            {
                built?.Dispose();
                if (entered)
                {
                    try { LeaveGate(); } catch (ObjectDisposedException) { }
                }
            }
        }

        // Measure a warmed frame separately because DirectML compilation dominates startup time.
        public TimeSpan ProbeSteadyState(TimeSpan timeout, CvSize? captureRegion)
        {
            if (timeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(timeout));
            if (_disposed)
                throw new ObjectDisposedException(nameof(PaddleOCREngine));

            using var cts = new CancellationTokenSource(timeout);
            CancellationToken token = cts.Token;
            EnterGate(token);
            try
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(PaddleOCREngine));

                using var runOptions = new RunOptions();
                using var cancellationRegistration = token.Register(() =>
                {
                    try { runOptions.Terminate = true; }
                    catch (ObjectDisposedException) { }
                });

                (int detWidth, int detHeight) = WarmUpDetectorShape(captureRegion);
                var timer = Stopwatch.StartNew();
                using (var detectorInput = new Mat(detHeight, detWidth, MatType.CV_8UC3, Scalar.All(0)))
                {
                    _ = DetectTextRegions(detectorInput, runOptions, token);
                }
                using (var recognitionInput = new Mat(
                    RecImgHeight, WarmUpRecognitionWidth, MatType.CV_8UC3, new Scalar(127.5, 127.5, 127.5)))
                {
                    _ = RecognizeText(new[] { recognitionInput }, runOptions, token);
                }
                timer.Stop();

                Logger.Log.Info(
                    $"OCR steady-state probe: {timer.ElapsedMilliseconds}ms " +
                    $"[provider={ExecutionProvider}, det={detWidth}x{detHeight}, rec={WarmUpRecognitionWidth}).");
                return timer.Elapsed;
            }
            catch (Exception ex) when (cts.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"OCR steady-state probe exceeded {timeout.TotalSeconds:F0}s (provider={ExecutionProvider}).", ex);
            }
            finally
            {
                LeaveGate();
            }
        }

        // Match OpenCV 4.14 blobFromImagesNCHWImpl bit for bit. Keep BGR order and use a single-precision
        // subtraction of 127.5 followed by multiplication by (float)(2.0 / 255.0).
        private const float RecognitionMean = 127.5f;
        private static readonly float RecognitionScale = (float)(2.0 / 255.0);

        // The detector's ImageNet normalisation over 0-255, per channel of the picture as it arrives.
        private static readonly float[] DetectionMean = { 0.485f, 0.456f, 0.406f };
        private static readonly float[] DetectionStd = { 0.229f, 0.224f, 0.225f };
        private const float DetectionScale = 1.0f / 255.0f;

        private delegate void InputFill(Mat image, Span<float> chw);

        internal static unsafe void FillRecognitionInput(Mat bgr, Span<float> chw)
        {
            int plane = CheckInput(bgr, chw);
            int rows = bgr.Rows, cols = bgr.Cols;
            Span<float> c0 = chw.Slice(0, plane), c1 = chw.Slice(plane, plane), c2 = chw.Slice(2 * plane, plane);
            for (int y = 0; y < rows; y++)
            {
                byte* pixel = (byte*)bgr.Ptr(y);
                for (int at = y * cols, end = at + cols; at < end; at++, pixel += 3)
                {
                    c0[at] = (pixel[0] - RecognitionMean) * RecognitionScale;
                    c1[at] = (pixel[1] - RecognitionMean) * RecognitionScale;
                    c2[at] = (pixel[2] - RecognitionMean) * RecognitionScale;
                }
            }
        }

        // Keep ConvertTo for identical CPU rounding.
        // Match OpenCvSharp's swapRB default by sending channel i to plane 2 - i.
        internal static unsafe void FillDetectionInput(Mat bgr, Span<float> chw)
        {
            int plane = CheckInput(bgr, chw);
            Mat[] channels = bgr.Split();
            try
            {
                fixed (float* start = chw)
                {
                    for (int i = 0; i < 3; i++)
                    {
                        var target = (IntPtr)(start + (2 - i) * plane);
                        using Mat planeMat = Mat.FromPixelData(bgr.Rows, bgr.Cols, MatType.CV_32FC1, target);
                        channels[i].ConvertTo(planeMat, MatType.CV_32FC1, DetectionScale / DetectionStd[i], -DetectionMean[i] / DetectionStd[i]);
                        // ConvertTo would quietly allocate a destination of another shape: it must have written here.
                        if (planeMat.Data != target)
                            throw new InvalidOperationException("ConvertTo did not write into the detector's input buffer.");
                    }
                }
            }
            finally
            {
                foreach (Mat channel in channels) channel.Dispose();
            }
        }

        private static int CheckInput(Mat bgr, Span<float> chw)
        {
            if (bgr == null || bgr.IsDisposed || bgr.Empty() || bgr.Type() != MatType.CV_8UC3)
                throw new ArgumentException("The OCR input must be an 8-bit, 3-channel picture.", nameof(bgr));
            int plane = bgr.Rows * bgr.Cols;
            if (chw.Length < 3 * plane)
                throw new ArgumentException($"The buffer holds {chw.Length} floats; the picture needs {3 * plane}.", nameof(chw));
            return plane;
        }

        // Run stops using the input when it returns. Return the buffer then
        // to avoid large-object allocations per line.
        private static IDisposableReadOnlyCollection<DisposableNamedOnnxValue> RunOnPooledInput(
            InferenceSession session, Mat image, InputFill fill, RunOptions runOptions)
        {
            int length = 3 * image.Rows * image.Cols;
            float[] input = ArrayPool<float>.Shared.Rent(length);
            try
            {
                fill(image, input.AsSpan(0, length));
                var tensor = new DenseTensor<float>(input.AsMemory(0, length), [1, 3, image.Rows, image.Cols]);
                var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor(session.InputNames[0], tensor) };
                return session.Run(inputs, session.OutputNames, runOptions);
            }
            finally
            {
                ArrayPool<float>.Shared.Return(input);
            }
        }

        internal static (string Text, float Score) DecodeText(
            Tensor<float> output, IReadOnlyList<string> labels)
        {
            if (output == null) throw new ArgumentNullException(nameof(output));
            if (labels == null) throw new ArgumentNullException(nameof(labels));

            var dimensions = output.Dimensions;
            if (dimensions.Length != 3 || dimensions[0] != 1)
                throw new ArgumentException("Recognition output must have shape [1, time, labels].", nameof(output));

            var charCount = dimensions[1];
            var labelCount = dimensions[2];

            var text = new System.Text.StringBuilder(charCount);
            var lastIndex = 0;
            var score = 0f;
            var validChars = 0;

            // Tensor[0,n,i] allocates an int[3] per element, about 120 MB per line at 18,709 labels.
            // DenseTensor stores rows contiguously, so use the span directly.
            var dense = output as DenseTensor<float>;
            var buffer = dense != null ? dense.Buffer.Span : default;

            for (var n = 0; n < charCount; n++)
            {
                var maxIdx = 0;
                var maxVal = float.MinValue;

                if (dense != null)
                {
                    maxIdx = ArgMax(buffer.Slice(n * labelCount, labelCount), out maxVal);
                }
                else
                {
                    for (var i = 0; i < labelCount; i++)
                    {
                        var val = output[0, n, i];
                        if (val > maxVal)
                        {
                            maxVal = val;
                            maxIdx = i;
                        }
                    }
                }

                if (maxIdx > 0 && !(n > 0 && maxIdx == lastIndex))
                {
                    score += maxVal;
                    validChars++;
                    // CTC class 0 is blank. Dictionary labels are one-based
                    // and the following class is space.
                    if (maxIdx <= labels.Count)
                    {
                        text.Append(labels[maxIdx - 1]);
                    }
                    else if (maxIdx == labels.Count + 1)
                    {
                        text.Append(' ');
                    }
                }

                lastIndex = maxIdx;
            }

            return (text.ToString(), validChars > 0 ? score / validChars : 0f);
        }

        // Keep the first maximum above float.MinValue. Ignore NaNs, treat signed zeros as equal and default to index zero.
        // Use the scalar loop when IndexOfMax would differ.
        internal static int ArgMax(ReadOnlySpan<float> row, out float max)
        {
            int index = TensorPrimitives.IndexOfMax(row);
            if (index >= 0)
            {
                float value = row[index];
                if (value > float.MinValue && value != 0f)
                {
                    max = value;
                    return index;
                }
            }

            index = 0;
            max = float.MinValue;
            for (int i = 0; i < row.Length; i++)
            {
                if (row[i] > max)
                {
                    max = row[i];
                    index = i;
                }
            }
            return index;
        }

        internal static Mat ResizeImage(Mat src, int maxSize)
        {
            if (src == null || src.IsDisposed || src.Empty())
                throw new ArgumentException("Invalid Mat object", nameof(src));

            var size = src.Size();
            var longEdge = Math.Max(size.Width, size.Height);
            var scaleRate = 1.0 * maxSize / longEdge;
            return scaleRate < 1.0 ? src.Resize(default, scaleRate, scaleRate) : SafeClone(src);
        }

        internal static Mat PadTo32(Mat src)
        {
            var size = src.Size();
            var newSize = new OpenCvSharp.Size(
                32 * (int)Math.Ceiling(1.0 * size.Width / 32),
                32 * (int)Math.Ceiling(1.0 * size.Height / 32));
            return src.CopyMakeBorder(0, newSize.Height - size.Height, 0, newSize.Width - size.Width, BorderTypes.Constant, Scalar.Black);
        }

        // A view of the runtime's own memory: a copy would be a large-object allocation for every read.
        // Valid until the handle and the session's outputs are released.
        private static unsafe System.Buffers.MemoryHandle PinnedOutput(Tensor<float> tensor, out Mat map)
        {
            var dimensions = tensor.Dimensions;
            if (dimensions.Length != 4 || dimensions[0] != 1 || dimensions[1] != 1)
                throw new ArgumentException($"Detector output has an unexpected shape: {string.Join(",", dimensions.ToArray())}");

            Memory<float> values = tensor is DenseTensor<float> dense ? dense.Buffer : tensor.ToArray();
            System.Buffers.MemoryHandle handle = values.Pin();
            try { map = Mat.FromPixelData(dimensions[2], dimensions[3], MatType.CV_32FC1, (IntPtr)handle.Pointer); }
            catch { handle.Dispose(); throw; }
            return handle;
        }

        private float GetScore(CvPoint[] contour, Mat pred)
        {
            var width = pred.Width;
            var height = pred.Height;
            var boxX = contour.Select(v => v.X).ToArray();
            var boxY = contour.Select(v => v.Y).ToArray();

            var xmin = Clamp(boxX.Min(), 0, width - 1);
            var xmax = Clamp(boxX.Max(), 0, width - 1);
            var ymin = Clamp(boxY.Min(), 0, height - 1);
            var ymax = Clamp(boxY.Max(), 0, height - 1);

            var rootPoints = contour.Select(v => new CvPoint(v.X - xmin, v.Y - ymin)).ToArray();
            using var mask = new Mat(ymax - ymin + 1, xmax - xmin + 1, MatType.CV_8UC1, Scalar.Black);
            Cv2.FillPoly(mask, new[] { rootPoints }, new Scalar(1));

            using var croppedMat = pred[new Rect(xmin, ymin, xmax - xmin + 1, ymax - ymin + 1)];
            return (float)croppedMat.Mean(mask).Val0;
        }

        private Rect GetCroppedRect(Rect rect, CvSize size)
        {
            var x = Clamp(rect.X, 0, size.Width - 1);
            var y = Clamp(rect.Y, 0, size.Height - 1);

            var maxWidth = size.Width - x;
            var maxHeight = size.Height - y;

            var width = Clamp(rect.Width, 1, maxWidth);
            var height = Clamp(rect.Height, 1, maxHeight);

            if (x + width > size.Width)
                width = size.Width - x;
            if (y + height > size.Height)
                height = size.Height - y;

            if (width < 1) width = 1;
            if (height < 1) height = 1;

            return new Rect(x, y, width, height);
        }

        private PointF[] GetBoxPoints(RotatedRect rect)
        {
            unsafe
            {
                var points = rect.Points();
                var result = new PointF[4];
                for (int i = 0; i < 4; i++)
                {
                    result[i] = new PointF(points[i].X, points[i].Y);
                }
                return result;
            }
        }

        // Wait up to 1.5 s for native inference. Freeing an active handle can cause an access violation in RunImpl.
        // After a timeout leave the sessions for ONNX Runtime's finalizer.
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            bool acquired = false;
            try
            {
                acquired = _gate.Wait(TimeSpan.FromSeconds(1.5));
            }
            catch (ObjectDisposedException)
            {
                acquired = true;
            }

            try
            {
                if (acquired)
                {
                    _detSession?.Dispose();
                    _recSession?.Dispose();
                    foreach (var pooled in _recPool.Values)
                    {
                        if (!ReferenceEquals(pooled, _recSession))
                        {
                            try { pooled?.Dispose(); } catch { }
                        }
                    }
                    _recPool.Clear();
                }
                else
                {
                    Logger.Log.Warn(
                        "PaddleOCREngine.Dispose: timed out waiting for in-flight Run(); " +
                        "skipping native session dispose to avoid AccessViolation. " +
                        "Sessions will be reclaimed by the ORT finalizer.");
                }
            }
            finally
            {
                if (acquired)
                {
                    try { _gate.Release(); } catch { }
                    try { _gate.Dispose(); } catch { }
                }
                // A timed-out Run still owns the gate and must release it.
                // Disposing it here would throw during cleanup.
            }
        }
    }
}
