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
// Only the alias: System.Numerics.Tensors has a Tensor<T> of its own beside ONNX Runtime's.
using TensorPrimitives = System.Numerics.Tensors.TensorPrimitives;
using log4net;

namespace PaddleOCRSharp
{
    /// <summary>
    /// Paddle OCR Engine
    /// </summary>
    public class PaddleOCREngine : IDisposable
    {
        // Replaced only under _gate, by RebuildDetector, when the dialogue area's detector shape changes.
        private InferenceSession _detSession;
        private readonly string _detModelPath;
        // The detector input shape _detSession's DirectML fast path is bound to, packed by PackShape; 0 until its
        // first Run. _detectorShapeFailed is the last shape a rebuild failed for, so it is not retried every tick.
        private long _detectorShape;
        private long _detectorShapeFailed;
        private readonly InferenceSession _recSession;

        // One recognition session per input width.
        //
        // ONNX Runtime's DirectML provider compiles a fast path for exactly one
        // input shape per session -- the first one executed -- and every other
        // shape stays slow permanently. Measured on PP-OCRv6 Small: 640px costs
        // 35.0ms on a session warmed at 320, but 4.7ms on its own session.
        // Giving each width its own session is the only way to make more than
        // one shape fast, and unlike padding to a common width it cannot change
        // a single pixel of the input, so recognised text is unaffected.
        //
        // The primary session takes the first width it runs (warm-up's). Another width is read on the primary, slowly,
        // until its own session is built after that read (BuildMissedWidth). A session costs 100 to 200 MB, so
        // only widths the game shows get one. GPU only: the CPU provider has no per-shape compile penalty.
        private readonly Dictionary<int, InferenceSession> _recPool =
            new Dictionary<int, InferenceSession>();
        // Widths whose own session could not be built. Building fails slowly, so it is not tried again on every read.
        private readonly HashSet<int> _recPoolFailed = new HashSet<int>();
        private readonly string _recModelPath;
        // The last width a read found without a session; 0 for none. Used only by the holder of _gate.
        private int _recWidthMissed;
        // When memory was last refused for one more session (Stopwatch ticks); 0 if never. Used only under _gate.
        private long _recRefusedAt;
        /// <summary>How long a refusal for lack of memory holds before a read may ask again.</summary>
        internal static readonly TimeSpan SessionRoomRetry = TimeSpan.FromSeconds(30);
        private readonly List<string> _labels;
        private readonly OCRParameter _parameter;

        // Serialises every native Run() on the shared InferenceSessions.
        // Prevents three documented crash paths at RunImpl:
        //   1. engine.Dispose() racing an in-flight Run() during app shutdown
        //      or SettingsWindow.LoadEngine() (GPU toggle / language switch).
        //   2. Concurrent Run() from TriggerOcrAsync + RunAnswerOnlyOcrAsync +
        //      ForceOcrTranslate on the same DirectML session (ORT 1.23.x has
        //      known DML resource-pool races under concurrent Run).
        //   3. Dispose during re-entrant recognition (N crops → N Run() calls
        //      per frame) where any intermediate step could see a freed handle.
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

        /// <summary>How long the read that has the engine now has had it; zero when it is free.</summary>
        public TimeSpan BusyFor =>
            Volatile.Read(ref _heldSince) is var since and not 0 ? Stopwatch.GetElapsedTime(since) : TimeSpan.Zero;

        /// <summary>True once <see cref="Dispose"/> was called: every read is refused from then on.</summary>
        public bool IsDisposed => _disposed;

        /// <summary>
        /// Whether the engine is currently using GPU (DirectML) acceleration.
        /// False if GPU was not requested, unavailable, or failed to initialize.
        /// </summary>
        public bool IsUsingGpu { get; private set; }

        /// <summary>
        /// Name of the active ONNX Runtime execution provider (e.g. "DmlExecutionProvider" or "CPUExecutionProvider").
        /// </summary>
        public string ExecutionProvider { get; private set; } = "CPUExecutionProvider";

        /// <summary>
        /// Human-readable active model family, included in diagnostics and UI.
        /// </summary>
        public string ModelName { get; private set; } = "PaddleOCR";

        /// <summary>How long the last completed warm-up took (zero before one), for the PC facts line.</summary>
        public TimeSpan LastWarmUp { get; private set; }

        // Detection model parameters
        private const int DetMinSize = 3;

        // Read the public OCRParameter values instead of silently shadowing them with
        // unrelated constants. The old hard-coded box score (0.7) was notably stricter
        // than both our declared default and PaddleOCR's current pipeline default (0.6).
        private int DetMaxSize => Math.Max(32, _parameter.max_side_len);
        private float DetBoxScoreThreshold => Clamp(_parameter.det_db_box_thresh, 0f, 1f);
        private float DetBoxThreshold => Clamp(_parameter.det_db_thresh, 0f, 1f);
        private float DetUnclipRatio => Math.Max(0.1f, _parameter.det_db_unclip_ratio);
        private int RecImgHeight => Math.Max(8, _parameter.rec_img_h);
        private float RecScoreThreshold => Clamp(_parameter.rec_score_thresh, 0f, 1f);
        private const int RecognitionWidthStep = 320;
        private const int RecognitionMaxWidth = 3200;

        /// <summary>
        /// Clamp helper method - .NET Framework 4.8 does not contain Math.Clamp
        /// </summary>
        private static T Clamp<T>(T value, T min, T max) where T : IComparable<T>
        {
            if (value.CompareTo(min) < 0) return min;
            if (value.CompareTo(max) > 0) return max;
            return value;
        }

        /// <summary>
        /// Quantizes dynamic recognition widths to a small set of stable tensor
        /// shapes. DirectML compiles kernels per input shape; using every exact
        /// subtitle width caused cold compiles to repeat for each detected line.
        /// PaddleOCR's official V6 preprocessing uses 320 as its base width and
        /// supports dynamic widths up to 3200, so 320-wide buckets preserve the
        /// source aspect ratio while making the compiled shapes reusable.
        /// </summary>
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

        /// <summary>
        /// Safely clone Mat object, avoid AccessViolationException
        /// Use CopyTo as the main method, if it fails, try Clone
        /// </summary>
        private static Mat SafeClone(Mat src)
        {
            if (src == null)
                throw new ArgumentNullException(nameof(src));

            // Check if Mat is disposed
            if (src.IsDisposed)
                throw new ObjectDisposedException(nameof(src), "Mat object has been disposed");

            try
            {
                // Check if Mat is empty
                if (src.Empty())
                {
                    // If empty, return an empty Mat instead of throwing an exception
                    var size = src.Size();
                    var type = src.Type();
                    return new Mat(size, type);
                }

                // Use CopyTo method, it is usually safer than Clone
                // CopyTo will create a new Mat and copy data, without depending on the underlying pointer of the original Mat
                var result = new Mat();
                src.CopyTo(result);
                return result;
            }
            catch (AccessViolationException)
            {
                // If CopyTo fails, try using Clone as a backup solution
                try
                {
                    return src.Clone();
                }
                catch (AccessViolationException ex)
                {
                    // If both methods fail, provide detailed error information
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
                // Skip AccessViolationException, it has already been handled above
                if (ex is AccessViolationException)
                    throw;

                // Handle other types of exceptions (e.g. OutOfMemoryException, etc.)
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

        /// <summary>
        /// Load character dictionary from YAML file
        /// </summary>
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
                    // Use regular expression to match list items
                    var match = regex.Match(line);
                    if (match.Success)
                    {
                        var label = ParseYamlListScalar(match.Groups[1].Value);
                        labels.Add(label);
                    }
                    else if (!string.IsNullOrWhiteSpace(trimmed))
                    {
                        // If not a list item, end character dictionary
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

        /// <summary>
        /// Parses the small YAML scalar subset used by PaddleOCR's
        /// character_dict. PP-OCRv6 quotes punctuation such as '#', quotes
        /// and backslashes; retaining those quote marks would shift/corrupt
        /// every decoded character.
        /// </summary>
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

        /// <summary>
        /// PaddleOCR Engine initialization
        /// </summary>
        /// <param name="config">Model configuration object</param>
        /// <param name="parameter">Recognition parameters</param>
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

            // Check if model files exist
            if (!File.Exists(config.det_infer))
                throw new FileNotFoundException($"Detection model file not found: {config.det_infer}");
            if (!File.Exists(config.rec_infer))
                throw new FileNotFoundException($"Recognition model file not found: {config.rec_infer}");

            // Load character dictionary - first from inference.yml, if not, from keys file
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

            // Create ONNX Runtime sessions with optional DirectML GPU acceleration
            if (parameter.use_gpu)
            {
                try
                {
                    using var gpuOptions = CreateSessionOptions(parameter, useDirectML: true);
                    _detSession = new InferenceSession(config.det_infer, gpuOptions);
                    _recSession = new InferenceSession(config.rec_infer, gpuOptions);
                    _recModelPath = config.rec_infer;
                    IsUsingGpu = true;
                    ExecutionProvider = "DmlExecutionProvider";
                    Logger.Log.Info($"OCR engine initialized with DirectML GPU acceleration (device {parameter.gpu_id})");
                }
                catch (Exception ex)
                {
                    // DirectML failed — dispose any partially created sessions and fall back to CPU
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

        /// <summary>
        /// The widest row (1920) that gets a session of its own, so at most six sessions. Longer rows are rare, in a
        /// very wide area or a Ctrl+Q read, and their session is the most expensive: they stay on the primary one.
        /// </summary>
        private const int MaxSessionWidth = 6 * RecognitionWidthStep;

        /// <summary>
        /// Session whose DirectML fast path matches <paramref name="inputWidth"/>. Falls back to the
        /// primary session, which still produces identical output, just slower.
        /// Callers must hold <see cref="_gate"/>.
        /// </summary>
        private InferenceSession GetRecognitionSession(int inputWidth)
        {
            if (!IsUsingGpu) return _recSession;

            if (_recPool.TryGetValue(inputWidth, out var pooled)) return pooled;

            if (_recPool.Count == 0) _recPool[inputWidth] = _recSession;
            else if (inputWidth <= MaxSessionWidth && !_recPoolFailed.Contains(inputWidth) &&
                     (_recRefusedAt == 0 || Stopwatch.GetElapsedTime(_recRefusedAt) >= SessionRoomRetry))
                _recWidthMissed = inputWidth;
            return _recSession;
        }

        /// <summary>Ends a read: lets go of the engine, then builds the session the read missed, off this thread.</summary>
        /// <param name="succeeded">False after a failed or cancelled read: a device in trouble gets no more work.</param>
        private void LeaveGateAfterRead(bool succeeded)
        {
            int missed = _recWidthMissed;
            _recWidthMissed = 0;
            LeaveGate();
            if (succeeded && missed != 0) _ = System.Threading.Tasks.Task.Run(() => BuildMissedWidth(missed));
        }

        /// <summary>
        /// Builds the session for one more row width and compiles its fast path with a blank row, under the gate: a
        /// read never runs beside it on the same device. One width per read, so reads get their turn in between.
        /// </summary>
        private void BuildMissedWidth(int inputWidth)
        {
            InferenceSession built = null;
            bool entered = false;
            try
            {
                EnterGate(CancellationToken.None);
                entered = true;
                if (_disposed || _recPool.ContainsKey(inputWidth) || _recPoolFailed.Contains(inputWidth)) return;
                if (_parameter.may_add_rec_session is { } mayAdd && !mayAdd(_recPool.Count))
                {
                    if (_recRefusedAt == 0)
                        Logger.Log.Info(
                            $"No memory to spare for a recognition session of width {inputWidth} ({_recPool.Count} in use): " +
                            "rows of a new width read slower for now.");
                    _recRefusedAt = Stopwatch.GetTimestamp();
                    return;
                }

                var timer = Stopwatch.StartNew();
                using (SessionOptions options = CreateSessionOptions(_parameter, useDirectML: true))
                    built = new InferenceSession(_recModelPath, options);
                using (var runOptions = new RunOptions())
                using (var blank = new Mat(RecImgHeight, inputWidth, MatType.CV_8UC3, new Scalar(127.5, 127.5, 127.5)))
                using (RunOnPooledInput(built, blank, FillRecognitionInput, runOptions)) { }

                // Dispose may have timed out waiting for the gate and marked the engine dead meanwhile.
                if (_disposed) return;
                _recPool[inputWidth] = built;
                built = null;
                Logger.Log.Info(
                    $"OCR recognition session added for width {inputWidth} in {timer.ElapsedMilliseconds}ms " +
                    $"({_recPool.Count}/{MaxSessionWidth / RecognitionWidthStep} in use).");
            }
            catch (ObjectDisposedException) when (_disposed) { }
            catch (Exception ex)
            {
                // Warn: rows of this width keep reading, only slower. A lost device surfaces on the next read.
                if (entered) _recPoolFailed.Add(inputWidth);
                Logger.Log.Warn(
                    $"Could not create a recognition session for width {inputWidth}, " +
                    $"using the primary session: {ex.Message}");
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

        /// <summary>
        /// Creates ONNX Runtime SessionOptions with the appropriate execution provider.
        /// When useDirectML is true, appends the DML provider first (GPU), then CPU as fallback.
        /// The DML append itself may throw if the DirectML native library is not available.
        /// </summary>
        /// <param name="parameter">OCR parameters containing thread counts and GPU device ID</param>
        /// <param name="useDirectML">Whether to attempt adding the DirectML execution provider</param>
        /// <returns>Configured SessionOptions instance</returns>
        private static SessionOptions CreateSessionOptions(OCRParameter parameter, bool useDirectML)
        {
            var options = new SessionOptions
            {
                IntraOpNumThreads = parameter.cpu_math_library_num_threads > 0
                    ? parameter.cpu_math_library_num_threads
                    : 2,
                InterOpNumThreads = 1,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                // DirectML explicitly forbids memory-pattern optimisation and
                // parallel graph execution. Keeping these options explicit
                // prevents a capable GPU from failing session creation and
                // silently dropping to CPU when ORT defaults change.
                EnableMemoryPattern = !useDirectML,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            };

            if (useDirectML)
            {
                // DirectML provider must be appended before CPU.
                // ONNX Runtime evaluates providers in order and uses the first one that supports the graph.
                // This call will throw if the native onnxruntime.dll was not built with DirectML support
                // or if DirectML.dll is not available on the system.
                options.AppendExecutionProvider_DML(parameter.gpu_id);
                Logger.Log.Debug($"Appended DirectML execution provider (device {parameter.gpu_id})");
            }

            // CPU always present as fallback (or as primary when GPU is not used)
            options.AppendExecutionProvider_CPU();

            return options;
        }

        /// <summary>
        /// Text recognition for image file
        /// </summary>
        /// <param name="imagefile">Image file</param>
        /// <returns>OCR recognition result</returns>
        public OCRResult DetectText(string imagefile)
        {
            if (!File.Exists(imagefile))
                throw new FileNotFoundException($"File not found: {imagefile}");

            using var image = new Bitmap(imagefile);
            return DetectText(image);
        }

        /// <summary>
        /// Text recognition for image object
        /// </summary>
        /// <param name="image">Image</param>
        /// <returns>OCR recognition result</returns>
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

        /// <summary>
        /// Text recognition for image byte array
        /// </summary>
        /// <param name="imagebyte">Image byte array</param>
        /// <returns>OCR recognition result</returns>
        public OCRResult DetectText(byte[] imagebyte)
        {
            if (imagebyte == null)
                throw new ArgumentNullException(nameof(imagebyte));

            using var ms = new MemoryStream(imagebyte);
            using var image = new Bitmap(ms);
            return DetectText(image);
        }

        /// <summary>
        /// Text recognition for image base64 string
        /// </summary>
        /// <param name="imagebase64">Image base64</param>
        /// <returns>OCR recognition result</returns>
        public OCRResult DetectTextBase64(string imagebase64)
        {
            if (string.IsNullOrEmpty(imagebase64))
                throw new ArgumentNullException(nameof(imagebase64));

            var imageBytes = Convert.FromBase64String(imagebase64);
            return DetectText(imageBytes);
        }

        /// <summary>
        /// 从Mat进行OCR识别
        /// </summary>
        public OCRResult DetectTextFromMat(Mat src, CancellationToken cancellationToken = default)
        {
            if (src == null || src.IsDisposed || src.Empty())
                throw new ArgumentException("Invalid Mat object", nameof(src));

            // Serialise all native Run() calls against this engine — both
            // detection and recognition — and guarantee Dispose cannot free
            // the native session handle while a Run is on the stack.
            if (_disposed)
                throw new ObjectDisposedException(nameof(PaddleOCREngine));

            EnterGate(cancellationToken);
            return DetectHoldingGate(src, cancellationToken);
        }

        /// <summary>
        /// <see cref="DetectTextFromMat"/> only when the engine is free: the live read must not spend its time limit
        /// waiting behind another read and then look like a stalled engine.
        /// </summary>
        /// <returns>False when another read holds the engine; nothing was read.</returns>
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

        /// <summary>The caller has taken <see cref="_gate"/>; it is released here.</summary>
        private OCRResult DetectHoldingGate(Mat src, CancellationToken cancellationToken)
        {
            bool succeeded = false;
            try
            {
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

                    // Text detection
                    var stageTimer = Stopwatch.StartNew();
                    var rects = DetectTextRegions(src, runOptions, cancellationToken);
                    long detectionMs = stageTimer.ElapsedMilliseconds;

                    // Text recognition
                    var textBlocks = new List<TextBlock>();
                    long recognitionMs = 0;
                    if (rects.Length > 0)
                    {
                        var croppedMats = new List<Mat>();
                        var validRectIndices = new List<int>(); // Record indices of valid rectangles
                        try
                        {
                            var srcSize = src.Size();
                            for (int i = 0; i < rects.Length; i++)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                var rect = rects[i];
                                var croppedRect = GetCroppedRect(rect.BoundingRect(), srcSize);

                                // Additional safety check: ensure rectangle is within Mat boundaries
                                if (croppedRect.X < 0 || croppedRect.Y < 0 ||
                                    croppedRect.X + croppedRect.Width > srcSize.Width ||
                                    croppedRect.Y + croppedRect.Height > srcSize.Height ||
                                    croppedRect.Width <= 0 || croppedRect.Height <= 0)
                                {
                                    // If rectangle is invalid, skip this region
                                    continue;
                                }

                                var roi = src[croppedRect];
                                croppedMats.Add(roi);
                                validRectIndices.Add(i); // Record original index of valid rectangles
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

        /// <summary>
        /// Reads one already-cropped text line with the recognizer only, and only when the engine is free: it never
        /// waits behind (or in front of) a dialogue pass. No text detection runs, so no new detector shape is compiled
        /// under DirectML, and a short line pads into the recognition bucket the warm-up compiled.
        /// </summary>
        /// <returns>False when the engine is busy or disposed; the caller tries again on its next sample.</returns>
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

        /// <summary>
        /// Text detection
        /// </summary>
        private RotatedRect[] DetectTextRegions(
            Mat src, RunOptions runOptions, CancellationToken cancellationToken)
            => DetectTextRegions(src, runOptions, cancellationToken, _detSession);

        /// <param name="session">The engine's detector, or a new one <see cref="RebuildDetector"/> is compiling.</param>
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

            // Resize
            using var resized = ResizeImage(padded, DetMaxSize);
            var resizedSize = new CvSize(resized.Width, resized.Height);
            using var padded32 = PadTo32(resized);

            // Normalize and run the detection model
            cancellationToken.ThrowIfCancellationRequested();
            using var outputs = RunOnPooledInput(session, padded32, FillDetectionInput, runOptions);
            // DirectML binds the session's fast path to the first shape it runs: remember which one that was.
            if (ReferenceEquals(session, _detSession) && Volatile.Read(ref _detectorShape) == 0)
                Volatile.Write(ref _detectorShape, PackShape(padded32.Size()));
            var output = outputs.First().AsTensor<float>();

            // Convert to Mat
            using var pred = TensorToMat(output);

            // Post-processing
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

        /// <summary>
        /// Text recognition
        /// </summary>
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

                // Preserve the text aspect ratio, then pad to a reusable width
                // bucket. Padding with mid-gray maps to 0 after normalization,
                // matching PaddleOCR's normalized zero-padding. The old path fed
                // each exact crop width to DirectML and repeatedly paid the
                // dynamic-shape compilation cost.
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

                // Normalize to [-1, 1] and run the recognition model
                using var outputs = RunOnPooledInput(recSession, padded, FillRecognitionInput, runOptions);
                var output = outputs.First().AsTensor<float>();

                // Decode text
                results.Add(DecodeText(output, _labels));
            }

            return results;
        }

        /// <summary>
        /// Fallback detector input when the caller does not supply a capture
        /// region. 960x224 is what a wide dialogue region produces: the long
        /// edge is scaled to <see cref="DetMaxSize"/> (960) and both edges are
        /// padded to a multiple of 32. Measured over 150 real Genshin frames,
        /// 960x224 was the input shape for 100% of them.
        /// </summary>
        private const int FallbackDetectorHeight = 224;
        private const int FallbackDetectorWidth = 960;

        /// <summary>
        /// The single recognition width to warm.
        ///
        /// <para>ONNX Runtime's DirectML provider gives a compiled fast path to
        /// exactly ONE input shape per session — the first one executed — and
        /// every other shape stays slow permanently, no matter how often it
        /// runs. Warming further shapes therefore buys almost nothing while
        /// spending warm-up budget that the GPU-fitness gate is measured
        /// against.</para>
        ///
        /// <para>320 is the plurality bucket: measured over 434 real regions,
        /// 320 accounted for 42.6%, ahead of 1600 (18.9%), 1280 (15.9%),
        /// 640 (12.4%), 960 (9.2%) and 1920 (0.9%). No bucket dominates, so a
        /// single slot cannot cover the corpus (a DirectML shape bug).
        /// Read up on it before changing this.</para>
        /// </summary>
        private const int WarmUpRecognitionWidth = 320;

        /// <summary>
        /// Executes representative detector and recognizer shapes before the
        /// application reports the engine as ready. ONNX Runtime's DirectML
        /// provider compiles device-specific kernels lazily, so doing this on
        /// the background engine-initialization task prevents the first real
        /// dialogue from paying that cost (or being killed by the live timeout).
        ///
        /// Every shape runs under one cumulative budget. The
        /// CancellationTokenSource enforces the hard limit; we additionally
        /// stop before starting a shape once the remaining budget is smaller
        /// than the slowest shape observed so far, because aborting mid-Run
        /// leaves the kernel half-compiled anyway.
        /// </summary>
        /// <returns>How long the warm-up actually took. Callers use this to
        /// decide whether a provider that technically succeeded is still too
        /// slow to be worth using.</returns>
        public TimeSpan WarmUp(TimeSpan timeout) => WarmUp(timeout, null);

        /// <summary>
        /// Warms the detector shape that <paramref name="captureRegion"/> will
        /// actually produce, by pushing a blank frame of that exact size through
        /// the real resize/pad path rather than asserting a height by hand.
        /// Pass the configured capture region; null falls back to a wide
        /// dialogue region.
        /// </summary>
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

                // Slowest single shape so far; the early-abort predictor.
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

        /// <summary>The frame size warm-up compiles the detector for; later passes of this size reuse that shape.</summary>
        public static CvSize WarmUpDetectorSize(CvSize? captureRegion)
        {
            (int width, int height) = WarmUpDetectorShape(captureRegion);
            return new CvSize(width, height);
        }

        /// <summary>
        /// The detector input a frame of <paramref name="frame"/> becomes: <see cref="ResizeImage"/> to
        /// <paramref name="maxSide"/>, then <see cref="PadTo32"/>. OpenCV rounds the scaled size to nearest-even, as
        /// <see cref="Math.Round(double)"/> does.
        /// </summary>
        internal static CvSize DetectorInputShape(CvSize frame, int maxSide)
        {
            double scale = 1.0 * maxSide / Math.Max(frame.Width, frame.Height);
            int width = scale < 1.0 ? (int)Math.Round(frame.Width * scale) : frame.Width;
            int height = scale < 1.0 ? (int)Math.Round(frame.Height * scale) : frame.Height;
            return new CvSize(32 * (int)Math.Ceiling(width / 32.0), 32 * (int)Math.Ceiling(height / 32.0));
        }

        private static long PackShape(CvSize shape) => ((long)shape.Width << 32) | (uint)shape.Height;

        private static CvSize UnpackShape(long packed) => new CvSize((int)(packed >> 32), (int)(packed & 0xFFFFFFFF));

        /// <summary>The detector input shape the detector session is compiled for; null before its first pass.</summary>
        public CvSize? DetectorShape
        {
            get
            {
                long packed = Volatile.Read(ref _detectorShape);
                return packed == 0 ? null : UnpackShape(packed);
            }
        }

        /// <summary>
        /// Whether reads of <paramref name="frame"/>-sized areas would run on the detector's slow path: only on
        /// DirectML, once the detector has run, for a shape that differs and has not already failed a rebuild. Cheap
        /// enough for the OCR tick.
        /// </summary>
        public bool NeedsDetectorFor(CvSize frame)
        {
            if (_disposed || !IsUsingGpu || frame.Width <= 0 || frame.Height <= 0) return false;
            long current = Volatile.Read(ref _detectorShape);
            if (current == 0) return false; // the first read compiles whatever shape it brings
            long wanted = PackShape(DetectorInputShape(frame, DetMaxSize));
            return wanted != current && wanted != Volatile.Read(ref _detectorShapeFailed);
        }

        /// <summary>
        /// Rebuilds the detector for <paramref name="frame"/> when <see cref="NeedsDetectorFor"/> says reads of that
        /// size are on the slow path. Blocks the calling thread (never the UI thread) for about a second.
        /// </summary>
        /// <returns>True when the detector now has the new shape's fast path.</returns>
        public bool PrepareDetectorFor(CvSize frame, TimeSpan budget) =>
            NeedsDetectorFor(frame) && RebuildDetector(frame, budget);

        /// <summary>
        /// Builds a new detector session, runs one blank <paramref name="frame"/>-sized pass on it so DirectML compiles
        /// that shape's fast path, then swaps it in and disposes the old one. Built and compiled under the gate: a read
        /// waits for it instead of running beside it on the same device. On any failure the old detector stays.
        /// Any provider, so tests can drive it on the processor.
        /// </summary>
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

        /// <summary>
        /// Times one detector + recogniser pass over the shapes <see cref="WarmUp(TimeSpan, CvSize?)"/>
        /// compiled. Warm-up time is mostly DirectML kernel compilation; this is what a frame costs.
        /// </summary>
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

        // The recogniser's input as CvDnn.BlobFromImage(padded, 2.0 / 255.0, mean 127.5, swapRB: false) made it: planar
        // floats (b - 127.5f) * (float)(2.0 / 255.0), one subtraction and one multiplication in single precision, the
        // arithmetic of OpenCV 4.14's blobFromImagesNCHWImpl. GI-Test holds it to the bit for every byte value.
        private const float RecognitionMean = 127.5f;
        private static readonly float RecognitionScale = (float)(2.0 / 255.0);

        // The detector's ImageNet normalisation over 0-255, per channel of the picture as it arrives.
        private static readonly float[] DetectionMean = { 0.485f, 0.456f, 0.406f };
        private static readonly float[] DetectionStd = { 0.229f, 0.224f, 0.225f };
        private const float DetectionScale = 1.0f / 255.0f;

        private delegate void InputFill(Mat image, Span<float> chw);

        /// <summary>Fills <paramref name="chw"/> with the recogniser's input for an 8-bit BGR line picture.</summary>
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

        /// <summary>
        /// Fills <paramref name="chw"/> with the detector's input for an 8-bit BGR picture. OpenCV's ConvertTo still does
        /// the arithmetic, so its rounding stays what it was on every CPU; what CvDnn.BlobFromImage(stdMat) added was only
        /// the planar copy, with OpenCvSharp's default swapRB = true: channel i goes to plane 2 - i.
        /// </summary>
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

        // The plane size of an 8-bit, 3-channel picture whose planar floats fit in the buffer.
        private static int CheckInput(Mat bgr, Span<float> chw)
        {
            if (bgr == null || bgr.IsDisposed || bgr.Empty() || bgr.Type() != MatType.CV_8UC3)
                throw new ArgumentException("The OCR input must be an 8-bit, 3-channel picture.", nameof(bgr));
            int plane = bgr.Rows * bgr.Cols;
            if (chw.Length < 3 * plane)
                throw new ArgumentException($"The buffer holds {chw.Length} floats; the picture needs {3 * plane}.", nameof(chw));
            return plane;
        }

        /// <summary>
        /// Fills a pooled buffer with the session's input for <paramref name="image"/> and runs it. Run is done with its
        /// input when it returns, so the buffer goes back to the pool then: no new float array (most of them on the large
        /// object heap) for every frame and every line.
        /// </summary>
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

        /// <summary>
        /// Decode recognition result
        /// </summary>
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

            // Tensor<float> has no (int,int,int) indexer, so output[0, n, i] binds to
            // this[params int[]] and heap-allocates an int[3] for every element read.
            // At labelCount 18709 that is ~120 MB of Gen0 garbage per recognised line.
            // DenseTensor is row-major, so [0, n, i] == Buffer.Span[n * labelCount + i].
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
                    // Index mapping rules:
                    // Index 0 = blank (CTC blank character, skip)
                    // Index 1 to _labels.Count = characters in dictionary (index 1 corresponds to _labels[0])
                    // Index _labels.Count + 1 = space character
                    if (maxIdx <= labels.Count)
                    {
                        text.Append(labels[maxIdx - 1]);
                    }
                    else if (maxIdx == labels.Count + 1)
                    {
                        // Handle space character
                        text.Append(' ');
                    }
                    // If index is out of range, skip
                }

                lastIndex = maxIdx;
            }

            return (text.ToString(), validChars > 0 ? score / validChars : 0f);
        }

        /// <summary>
        /// The old loop's class: first index of the largest score above float.MinValue (NaN never, ±0 equal), else 0.
        /// IndexOfMax also keeps the first of equal maxima (11.0.1 source); its NaN, +0 > -0 and empty-row cases use the loop.
        /// </summary>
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

        /// <summary>
        /// Convert Bitmap to Mat
        /// </summary>
        private Mat BitmapToMat(Bitmap bitmap)
        {
            var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            var bmpData = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);

            try
            {
                // Use FromPixelData to create Mat, then immediately clone to ensure independent data copy
                // This can avoid the problem of memory failure after UnlockBits
                using var tempMat = Mat.FromPixelData(bitmap.Height, bitmap.Width, MatType.CV_8UC3, bmpData.Scan0, bmpData.Stride);
                // Create independent data copy
                var mat = new Mat();
                tempMat.CopyTo(mat);
                // Convert BGR to RGB
                Cv2.CvtColor(mat, mat, ColorConversionCodes.BGR2RGB);
                return mat;
            }
            finally
            {
                bitmap.UnlockBits(bmpData);
            }
        }

        /// <summary>
        /// Resize image
        /// </summary>
        internal static Mat ResizeImage(Mat src, int maxSize)
        {
            if (src == null || src.IsDisposed || src.Empty())
                throw new ArgumentException("Invalid Mat object", nameof(src));

            var size = src.Size();
            var longEdge = Math.Max(size.Width, size.Height);
            var scaleRate = 1.0 * maxSize / longEdge;
            return scaleRate < 1.0 ? src.Resize(default, scaleRate, scaleRate) : SafeClone(src);
        }

        /// <summary>
        /// Pad to 32's multiple
        /// </summary>
        internal static Mat PadTo32(Mat src)
        {
            var size = src.Size();
            var newSize = new OpenCvSharp.Size(
                32 * (int)Math.Ceiling(1.0 * size.Width / 32),
                32 * (int)Math.Ceiling(1.0 * size.Height / 32));
            return src.CopyMakeBorder(0, newSize.Height - size.Height, 0, newSize.Width - size.Width, BorderTypes.Constant, Scalar.Black);
        }

        /// <summary>
        /// Convert Tensor to Mat
        /// </summary>
        private Mat TensorToMat(Tensor<float> tensor)
        {
            var dimensions = tensor.Dimensions;
            if (dimensions.Length != 4 || dimensions[0] != 1 || dimensions[1] != 1)
                throw new ArgumentException($"错误的tensor形状: {string.Join(",", dimensions.ToString())}");

            var data = tensor.ToArray();
            return Mat.FromPixelData(dimensions[2], dimensions[3], MatType.CV_32FC1, data);
        }

        /// <summary>
        /// Get contour score
        /// </summary>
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

        /// <summary>
        /// Get cropped region, ensure it does not exceed Mat boundaries
        /// </summary>
        private Rect GetCroppedRect(Rect rect, CvSize size)
        {
            // Ensure starting coordinates are within valid range
            var x = Clamp(rect.X, 0, size.Width - 1);
            var y = Clamp(rect.Y, 0, size.Height - 1);

            // Calculate maximum available width and height
            var maxWidth = size.Width - x;
            var maxHeight = size.Height - y;

            // Ensure width and height are within valid range, and do not exceed boundaries
            var width = Clamp(rect.Width, 1, maxWidth);
            var height = Clamp(rect.Height, 1, maxHeight);

            // Final validation: ensure X + Width <= size.Width and Y + Height <= size.Height
            if (x + width > size.Width)
                width = size.Width - x;
            if (y + height > size.Height)
                height = size.Height - y;

            // Ensure width and height are at least 1
            if (width < 1) width = 1;
            if (height < 1) height = 1;

            return new Rect(x, y, width, height);
        }

        /// <summary>
        /// Get four corners of rotated rectangle
        /// </summary>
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

        /// <summary>
        /// Release resources.
        /// Waits up to 1.5s for any in-flight Run() to finish before freeing
        /// native session handles. If the wait times out (rare — a Run stuck
        /// >1.5s implies GPU TDR or a pathological frame), we skip the native
        /// Dispose and let OnnxRuntime's finalizer reclaim the sessions.
        /// Freeing while native code holds the handle causes AccessViolation
        /// in InferenceSession.RunImpl — that is exactly what this guards.
        /// </summary>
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
                // Gate already disposed — nothing to coordinate with.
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
                    try { _gate.Release(); } catch { /* disposed */ }
                    try { _gate.Dispose(); } catch { /* idempotent */ }
                }
                // On timeout an in-flight Run still owns the semaphore and
                // will Release it. Disposing the gate here would turn that
                // normal unwind into ObjectDisposedException. The engine is
                // already marked disposed, so leaving the tiny gate alive is
                // safer than racing the active native call.
            }
        }
    }
}
