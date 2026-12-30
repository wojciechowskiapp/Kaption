using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Network;
using GI_Subtitles.Services.Observability;

namespace GI_Subtitles.Services.Diagnostics
{
    public sealed record RunReport(long Session, string Game, string Version, string Device, string Report);

    // Consent text 3 allows one server row per run, replaced on each send.
    // Queue final numbers for the next launch because shutdown can interrupt uploads, especially for short runs.
    public sealed class PlayerReportSender
    {
        public static readonly TimeSpan FirstAfter = TimeSpan.FromMinutes(10), Every = TimeSpan.FromMinutes(30);
        /// <summary>Subtitles stopping and starting in a row send one report, not one each.</summary>
        public static readonly TimeSpan MinGap = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan LastRunAfter = TimeSpan.FromMinutes(1);
        // Keep the previous report if this run was too short to add useful information.
        public static readonly TimeSpan WorthKeeping = TimeSpan.FromMinutes(1);
        // When offline, keep the newest runs.
        public const int MaxWaiting = 5;

        public static PlayerReportSender Default { get; } = new(
            allowed: () => !E2EMode.IsActive && CrashConsent.Default.Level >= CrashReportLevel.WithRunReports,
            token: () => App.LicenseService?.CurrentActivation?.DeviceSessionJwt,
            device: () => App.LicenseService?.CurrentActivation?.ActivationId,
            build: () => new RunReport(PlayerReport.RunStarted, PlayerReport.LoadedGame,
                Assembly.GetExecutingAssembly().GetName().Version?.ToString(), App.LicenseService?.CurrentActivation?.ActivationId,
                PlayerReport.Build(ReportFor.Run)),
            send: (token, r, ct) => new KaptionApiClient().SendDeviceReportAsync(token, r.Session, r.Game, r.Version, r.Report, ct),
            clock: () => DateTimeOffset.UtcNow,
            file: () => Path.Combine(GameDataPaths.Root, "last-run-report.json"));

        private readonly Func<bool> _allowed;
        private readonly Func<string> _token, _device, _file;
        private readonly Func<RunReport> _build;
        private readonly Func<string, RunReport, CancellationToken, Task> _send;
        private readonly Func<DateTimeOffset> _clock;
        private readonly object _fileGate = new();
        private Timer _timer, _waiting;
        private int _sending, _closing;
        private volatile bool _refused;
        private DateTimeOffset _lastTry = DateTimeOffset.MinValue;

        public PlayerReportSender(Func<bool> allowed, Func<string> token, Func<string> device, Func<RunReport> build,
            Func<string, RunReport, CancellationToken, Task> send, Func<DateTimeOffset> clock, Func<string> file)
        {
            _allowed = allowed;
            _token = token;
            _device = device;
            _build = build;
            _send = send;
            _clock = clock;
            _file = file;
        }

        public void Start()
        {
            _timer ??= new Timer(_ => _ = SendAsync(), null, FirstAfter, Every);
            _waiting ??= new Timer(_ => _ = SendWaitingAsync(), null, LastRunAfter, Every);
        }

        public void Stop()
        {
            _timer?.Dispose();
            _waiting?.Dispose();
            _timer = _waiting = null;
        }

        public void SubtitlesStopped() => _ = Task.Run(SendAsync);

        private bool Closing => Volatile.Read(ref _closing) != 0;

        public async Task<bool> SendAsync()
        {
            if (Interlocked.Exchange(ref _sending, 1) == 1) return false;
            try
            {
                if (_refused || Closing || !_allowed() || _token() is not { Length: > 0 }) return false;
                DateTimeOffset now = _clock();
                if (now - _lastTry < MinGap) return false;
                _lastTry = now;
                Sent sent = await SendAsync(_build()).ConfigureAwait(false);
                if (sent == Sent.Refused) _refused = true;
                return sent == Sent.Yes;
            }
            catch (Exception ex)
            {
                Logger.Log.Info($"Player report: not built ({ex.GetType().Name}).");
                return false;
            }
            finally
            {
                Volatile.Write(ref _sending, 0);
            }
        }

        // Save once on shutdown. A reporting failure must not block exit.
        public void KeepForNextStart()
        {
            if (Interlocked.Exchange(ref _closing, 1) != 0) return;
            try
            {
                if (!_allowed()) { File.Delete(_file()); return; }
                RunReport report = _refused ? null : _build();
                if (report?.Device == null || _clock().ToUnixTimeSeconds() - report.Session < WorthKeeping.TotalSeconds) return;
                lock (_fileGate) Write(Read().Append(report).TakeLast(MaxWaiting).ToList());
            }
            catch (Exception ex)
            {
                Logger.Log.Info($"Player report: the last numbers were not kept ({ex.GetType().Name}).");
            }
        }

        // Recheck consent and account for each queued run.
        public async Task<bool> SendWaitingAsync()
        {
            try
            {
                if (!File.Exists(_file())) return false;
                if (!_allowed()) { File.Delete(_file()); return false; }
                List<RunReport> waiting;
                lock (_fileGate) waiting = Read();
                bool any = false;
                foreach (RunReport report in waiting.ToArray())
                {
                    if (_device() is not { } device) break; // signed out: they wait
                    Sent sent = report.Device == device ? await SendAsync(report).ConfigureAwait(false) : Sent.Refused;
                    if (sent == Sent.NotNow) break;
                    any |= sent == Sent.Yes;
                    waiting.Remove(report);
                }
                // This copy may be closing meanwhile, with its own report in the file.
                lock (_fileGate)
                    if (!Closing) Write(waiting);
                return any;
            }
            catch (Exception ex)
            {
                Logger.Log.Info($"Player report: the last runs were not sent ({ex.GetType().Name}).");
                return false;
            }
        }

        private List<RunReport> Read()
        {
            if (!File.Exists(_file())) return new();
            try
            {
                return JsonSerializer.Deserialize<List<RunReport>>(File.ReadAllText(_file()))?.Where(r => r?.Device != null).ToList() ?? new();
            }
            catch (JsonException) { return new(); } // cut off by a full disk: nothing to send
        }

        private void Write(List<RunReport> waiting)
        {
            if (waiting.Count == 0) File.Delete(_file());
            else File.WriteAllText(_file(), JsonSerializer.Serialize(waiting));
        }

        private enum Sent { Yes, NotNow, Refused }

        private async Task<Sent> SendAsync(RunReport report)
        {
            // Recheck immediately before sending because consent
            // or account can change during report creation.
            if (!_allowed() || _token() is not { Length: > 0 } token || _device() != report.Device) return Sent.NotNow;
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                await _send(token, report, limit.Token).ConfigureAwait(false);
                return Sent.Yes;
            }
            catch (ApiValidationException ex) when (ex.StatusCode != HttpStatusCode.TooManyRequests)
            {
                // Avoid reporting the same clock or server issue on every retry.
                Logger.Log.Info($"Player report: refused ({(int)ex.StatusCode}), not sent again.");
                return Sent.Refused;
            }
            catch (Exception ex)
            {
                Logger.Log.Info($"Player report: not sent ({ex.GetType().Name}); the next one carries the same numbers.");
                return Sent.NotNow;
            }
        }
    }
}
