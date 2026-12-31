using System;
using System.Collections.Generic;
using System.Drawing;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Assist;
using GI_Subtitles.Services.Capture;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Diagnostics;
using GI_Subtitles.Services.Games;
using OpenCvSharp;
using PaddleOCRSharp;

namespace GI_Subtitles.Views
{
    // Screen reads require opt-in and stay on this PC.
    // Never send input or access game processes, memory or files.
    public partial class MainWindow : IAssistHost
    {
        private AssistWatch _assist;
        private PaddleOCREngine _assistLineEngine;
        private AssistLineReader _assistLineReader;

        private void InitAssist()
        {
            _assist = new AssistWatch(this, AssistReaders.Create, AssistSettings.IsOn, AssistStore.Default,
                game => GameRegistry.Current.Find(game), () => GameRegistry.Current.Listed);
            _assist.Read += OnAssistReading;
            AssistSettings.Changed += OnAssistSettingsChanged;
            DiagnosticBundle.RegisterStateProvider("In-game helper", () => _assist?.Describe() ?? "not started");
            Closed += (_, __) =>
            {
                AssistSettings.Changed -= OnAssistSettingsChanged;
                _assist?.Dispose();
                AssistStore.Default.Flush();
            };
        }

        private void OnAssistSettingsChanged()
        {
            if (!Dispatcher.CheckAccess())
            {
                if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(OnAssistSettingsChanged));
                return;
            }
            _assist?.SettingsChanged();
        }

        // Deliver readings on the UI thread.
        private void OnAssistReading(AssistReading reading)
        {
            if (reading.ReaderId == AssistSettings.StaminaReader) OnStaminaValue(reading.GameId, reading.Value, reading.At);
        }

        // The filtered reader holds only the dialogue. Use the watch's existing single-copy budget.
        IScreenCapture IAssistHost.Capture => _magnifier == null ? _captureBackend : _readCheckHost.ScreenCopy;

        // GDI holds no frame and cannot tell whether the
        // screen changed: a new number every time.
        long IAssistHost.FrameSerial => DialogueReader is DxgiScreenCapture ? DxgiScreenCapture.FrameSerial : Environment.TickCount64;

        string IAssistHost.SelectedGame => Config.Get<string>("Game", Game ?? "Genshin");

        // The tick runs only while the game is the foreground window,
        // so that window is the game's.
        bool IAssistHost.TryGetGameClient(out Rectangle client) => GameWindowDetector.TryGetClientArea(GetForegroundWindow(), out client);

        // Mask current and previous panel positions
        // because capture can lag layout by one frame.
        IReadOnlyList<Rectangle> IAssistHost.OwnWindowAreas()
        {
            if (!OwnWindowsCanBeInFrame) return Array.Empty<Rectangle>();
            if (_magnifier != null) return OverlayAreasForOneOffRead();
            IReadOnlyList<Rectangle> now = OwnAreasInFrame();
            IReadOnlyList<Rectangle> before = _overlayAreaHistory.Observe(now, Environment.TickCount64, withoutPanel: PanelProvenOutOfReads);
            if (before == null || before.Count == 0) return now;
            var all = new List<Rectangle>(now.Count + before.Count);
            all.AddRange(now);
            all.AddRange(before);
            return all;
        }

        // Use recognition only when idle.
        // A new DirectML detector shape stays slow and can delay dialogue.
        AssistLineReader IAssistHost.LineReader
        {
            get
            {
                PaddleOCREngine engine = data != null && data.Engine == SettingsWindow.EngineStatus.Ready ? data.engine : null;
                if (engine == null) return null;
                if (!ReferenceEquals(engine, _assistLineEngine))
                {
                    _assistLineEngine = engine;
                    _assistLineReader = (Mat line, out string text, out float score) => engine.TryRecognizeLine(line, out text, out score);
                }
                return _assistLineReader;
            }
        }

        bool IAssistHost.Post(Action onUiThread)
        {
            if (Dispatcher.HasShutdownStarted) return false;
            Dispatcher.BeginInvoke(onUiThread);
            return true;
        }
    }
}
