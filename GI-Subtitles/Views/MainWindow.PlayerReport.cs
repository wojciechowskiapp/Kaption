using System;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Detection;
using GI_Subtitles.Services.Diagnostics;
using GI_Subtitles.Services.Translation;

namespace GI_Subtitles.Views
{
    // Report collection runs on a worker. Read fields only and never access controls.
    public partial class MainWindow
    {
        // Last foreground time in Environment.TickCount64 units. Zero means never this run.
        private long _gameLastInFront;
        private static readonly TimeSpan ReportAtExitWait = TimeSpan.FromSeconds(2);
        private int _captureFallbacks;

        private void RegisterPlayerReport()
        {
            PlayerReport.LoadedGame = Game;
            PlayerReport.SetSection("game", GameForReport);
            PlayerReport.SetSection("reader", ReaderForReport);
            PlayerReport.SetSection("area", AreaForReport);
            PlayerReport.SetSection("auto_start", AutoStartForReport);
            PlayerReportSender.Default.Start();
            Closed += (_, _) => PlayerReportSender.Default.Stop();
            // Velopack and Environment.Exit can skip OnClosed.
            // Bound the wait because a hung UI thread may hold report data.
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Task.Run(PlayerReportSender.Default.KeepForNextStart).Wait(ReportAtExitWait);
        }

        private JsonNode GameForReport()
        {
            // The game this run loaded: a switch is saved before the restart,
            // and the numbers belong to the old one.
            string output = Config.Get("Output", "PL") ?? "PL";
            var o = new JsonObject
            {
                ["selected"] = Game,
                ["translating"] = OCRTimer.IsEnabled,
                ["subtitles_shown"] = ShowText,
                ["pack"] = DictionarySyncService.GetInstalledVersion(Game, output),
                ["pack_ready"] = data?.IsMatcherReady == true,
                ["other_running"] = _otherGameSeen,
            };
            // A note is written with Kaption in front, so "in front now" would say nothing.
            if (_gameLastInFront > 0) o["in_front_s_ago"] = (Environment.TickCount64 - _gameLastInFront) / 1000;
            // While a switch waits for its restart the probe watches the other game.
            if (GameSwitchPending()) o["switching_to"] = Config.Get<string>("Game", null);
            else o["running"] = _lastGameRunning;
            if (_gameGateBypassedThisSession) o["played_from_cloud"] = true;
            if (_areaClient is { } client) o["window"] = $"{client.Width}x{client.Height} at {client.X},{client.Y}";
            // Without it a line with the player's name in it may not be found.
            o["player_name_set"] = !string.IsNullOrWhiteSpace(Config.Get<string>("PlayerName", ""));
            return o;
        }

        private JsonNode ReaderForReport()
        {
            var o = new JsonObject { ["state"] = data?.Engine.ToString() };
            if (PcSnapshot.Reader is { } reader)
            {
                o["provider"] = reader.Provider;
                o["model"] = reader.Model;
                o["warm_up_ms"] = reader.WarmUpMs;
            }
            if (data?.CurrentReaderState() is { } state)
            {
                o["on_gpu"] = state.OnGpu;
                if (state.GpuSwitchedOff) o["gpu_switched_off"] = true;
                if (state.GpuQuarantined) o["gpu_quarantined"] = true;
            }
            o["capture"] = _magnifier != null ? "Magnifier" : _captureBackend is Services.Capture.DxgiScreenCapture ? "DXGI" : "GDI";
            if (_captureFallbacks > 0) o["capture_fallbacks"] = _captureFallbacks;
            o["pacing"] = GameOcrTuning.Describe();
            if (data?.LastEngineError is { } error) o["error"] = $"{error.GetType().Name}: {error.Message}";
            return o;
        }

        private JsonNode AreaForReport()
        {
            var o = new JsonObject
            {
                ["mode"] = DialogueArea.Name(_areaMode),
                ["region"] = DescribeRegion(notify?.Region),
                ["scale"] = Scale,
            };
            if (_areaHold != AreaHold.None) o["hold"] = _areaHold.ToString();
            if (_areaVerdict != AreaVerdict.None) o["verdict"] = _areaVerdict.ToString();
            SessionEvidenceSnapshot seen = _sessionEvidence.Snapshot();
            if (seen.BlackSeconds > 0) o["black_s"] = Math.Round(seen.BlackSeconds);
            o["text_reads"] = seen.TextReads;
            o["dialogue_reads"] = seen.DialogueReads;
            o["matched_reads"] = seen.MatchedReads;
            o["other_game_text"] = seen.PackHits;
            return o;
        }

        private JsonNode AutoStartForReport()
        {
            if (_autoStart == null) return null;
            var o = new JsonObject { ["state"] = _autoStart.State.ToString() };
            if (_autoStart.BlockingGate != Services.Automation.StartGate.None) o["gate"] = _autoStart.BlockingGate.ToString();
            if (App.GameSwitchedTo != null) o["started_by_game_switch"] = true;
            return o;
        }
    }
}
