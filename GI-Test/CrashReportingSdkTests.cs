// ─────────────────────────────────────────────────────────────────────────────
//  CrashReportingSdkTests.cs
//  ---------------------------------------------------------------------------
//  The crash-report path with the real Sentry SDK, sending to a listener on
//  this machine (never the kaption-desktop project): an Error log line becomes
//  an event without the player's name, folders or tokens, nothing leaves without
//  consent or with an empty DSN, and only error events ever leave (no logs,
//  metrics, sessions or transactions). A major SDK release can flip a default;
//  these tests are what tells.
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Core.Logging;
using GI_Subtitles.Services.Diagnostics;
using GI_Subtitles.Services.Observability;
using GI_Subtitles.Services.OCR;
using log4net.Appender;
using log4net.Repository.Hierarchy;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Sentry;
using AppConfig = GI_Subtitles.Core.Config.Config;
using AppLogger = GI_Subtitles.Common.Logger;

namespace GI_Test
{
    [TestClass]
    [DoNotParallelize] // one Sentry SDK, one log4net root and one Config per test process
    public class CrashReportingSdkTests
    {
        private const string ConsentKey = "CrashReportingEnabled";
        private const string DsnKey = "SentryDsn";

        private static Hierarchy Repo => (Hierarchy)log4net.LogManager.GetRepository(typeof(AppLogger).Assembly);

        private LoopbackSentry _server;
        private SentryAppender _appender;
        private bool _repoWasConfigured;
        private bool _hadConsent, _hadDsn;
        private bool _consent;
        private string _dsn;

        [TestInitialize]
        public void SetUp()
        {
            _hadConsent = AppConfig.Has(ConsentKey);
            _consent = AppConfig.Get(ConsentKey, false);
            _hadDsn = AppConfig.Has(DsnKey);
            _dsn = AppConfig.Get<string>(DsnKey, null);

            // Whatever started the SDK before this class (another test, a bootstrap) is closed first: StartSdk keeps
            // a running SDK, so its DSN would win over the local one and these Error lines would leave the machine.
            CrashReportingService.Shutdown();
            if (SentrySdk.IsEnabled) SentrySdk.Close();
            Assert.IsFalse(SentrySdk.IsEnabled, "no Sentry SDK may be running when a test starts");

            _server = new LoopbackSentry();
            CrashReportingService.TestOptions = o => o.DisableFileWrite = true;
            CrashReportingService.Budget = new ReportBudget(() => DateTimeOffset.UtcNow);
            _repoWasConfigured = Repo.Configured;
            Repo.Configured = true;
            _appender = new SentryAppender();
            _appender.ActivateOptions();
            Repo.Root.AddAppender(_appender);
        }

        [TestCleanup]
        public void TearDown()
        {
            AppConfig.Set(ConsentKey, false);
            CrashReportingService.RefreshConsent();
            CrashReportingService.Shutdown();
            CrashReportingService.TestOptions = null;
            CrashReportingService.SetUserContext(null, null);
            if (_appender != null)
            {
                Repo.Root.RemoveAppender(_appender);
                Repo.Configured = _repoWasConfigured;
            }
            PcSnapshot.SetCurrentForTests(null, null);
            Restore(ConsentKey, _hadConsent, _consent);
            Restore(DsnKey, _hadDsn, _dsn);
            _server?.Dispose();
        }

        private static void Restore<T>(string key, bool had, T value)
        {
            if (had) AppConfig.Set(key, value);
            else AppConfig.Remove(key);
        }

        /// <summary>The DSN goes in first and is read back, so consent never meets the baked production DSN.</summary>
        private void StartWithConsent(string dsn)
        {
            AppConfig.Set(DsnKey, dsn);
            Assert.AreEqual(dsn, AppConfig.Get<string>(DsnKey, null), "the DSN must be the local one before consent is given");
            AppConfig.Set(ConsentKey, true);
            CrashReportingService.Initialize();
        }

        [TestMethod]
        public void Options_KeepThePrivacySettings()
        {
            var o = new SentryOptions();
            CrashReportingService.Configure(o, _server.Dsn, "Kaption@1.2.3.4", "beta");

            Assert.AreEqual(_server.Dsn, o.Dsn);
            Assert.AreEqual("Kaption@1.2.3.4", o.Release);
            Assert.AreEqual("beta", o.Environment);
            Assert.IsFalse(o.SendDefaultPii, "no user name, machine name or IP");
            Assert.IsFalse(o.AutoSessionTracking, "sessions are usage data");
            Assert.AreEqual(0.0, o.TracesSampleRate, "no tracing");
            Assert.IsNull(o.TracesSampler, "no tracing");
            Assert.IsNull(o.ProfilesSampleRate, "no profiling");
            Assert.IsTrue(o.AttachStacktrace);
            Assert.IsFalse(o.Debug);
            Assert.AreEqual(50, o.MaxBreadcrumbs);
        }

        /// <summary>
        /// What a player who said yes is promised: a report names the error and the file, and nowhere in it, whatever field
        /// the SDK puts it in, is their Windows name, a folder of theirs or a token. So every string of the event is read.
        /// </summary>
        [TestMethod]
        public void ErrorReports_CarryNoWindowsNameFolderOrToken()
        {
            string id = Guid.NewGuid().ToString("N");
            string secret = "s3cr3t" + id;
            string user = Environment.UserName;
            string path = $@"C:\Users\{user}\AppData\Roaming\Kaption\{id}.json";
            CrashReportingService.SetUserContext("install-" + id, $"mail-{id}@example.com"); // signed in before reports were switched on
            StartWithConsent(_server.Dsn);
            Assert.IsTrue(CrashReportingService.IsEnabled, "consent and a DSN start the SDK");

            AppLogger.Log.Error($"Saving {path} failed for SOMEPC\\{user.ToUpperInvariant()} ({id}-message)\n" +
                $"  Authorization: Bearer {secret}\nGET https://example.com/back?code={secret}&state={secret}\n" +
                $"{{\"path\":\"{path.Replace(@"\", @"\\")}\",\"session_id\":\"{secret}\"}}");
            var failure = new IOException($"Could not find file '{path}'.",
                new UnauthorizedAccessException($"Access to the path '{path.Replace('\\', '/')}' is denied."));
            failure.Data["file"] = path;
            AppLogger.Log.Error($"Reading {path} failed ({id}-exception)", Thrown(failure));
            // The SDK repeats an earlier exception's message on the reports after it.
            AppLogger.Log.Error($"Next line ({id}-after)");

            var events = _server.WaitFor(items => items.Count(i => i.Type == "event") >= 3).Where(i => i.Type == "event").ToList();
            Assert.AreEqual(3, events.Count, "one event per Error line");
            foreach (var e in events)
            {
                using var doc = JsonDocument.Parse(e.Payload);
                var root = doc.RootElement;
                Assert.AreEqual("error", root.GetProperty("level").GetString());
                foreach (string text in Strings(root))
                {
                    Assert.IsFalse(text.Contains(user, StringComparison.OrdinalIgnoreCase), "the Windows name left: " + text);
                    Assert.IsFalse(Regex.IsMatch(text, @"(?<![A-Za-z])[A-Za-z]:[\\/]"), "a folder left: " + text);
                    Assert.IsFalse(text.Contains(secret), "a token left: " + text);
                    Assert.IsFalse(text.Contains("mail-" + id), "the e-mail left: " + text);
                }
                // The fields the SDK fills with the machine or the person when SendDefaultPii is on.
                Assert.IsFalse(root.TryGetProperty("server_name", out _), "no server name");
                if (root.TryGetProperty("contexts", out var contexts) && contexts.TryGetProperty("device", out var device))
                    Assert.IsFalse(device.TryGetProperty("name", out _), "no device name");
                Assert.AreEqual($"{{\"id\":\"install-{id}\"}}", root.GetProperty("user").GetRawText(), "the install id and nothing else");
            }
            using var message = JsonDocument.Parse(events.Single(e => e.Payload.Contains(id + "-message")).Payload);
            using var exception = JsonDocument.Parse(events.Single(e => e.Payload.Contains(id + "-exception")).Payload);
            StringAssert.Contains(MessageText(message.RootElement), $"Saving {id}.json failed", "which file it was is why the report is worth having");
            StringAssert.Contains(ExceptionValue(exception.RootElement), $"'{id}.json'");
        }

        /// <summary>Every name and string value of an event.</summary>
        private static IEnumerable<string> Strings(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Object => e.EnumerateObject().SelectMany(p => Strings(p.Value).Prepend(p.Name)),
            JsonValueKind.Array => e.EnumerateArray().SelectMany(Strings),
            JsonValueKind.String => new[] { e.GetString() },
            _ => Array.Empty<string>(),
        };

        [TestMethod]
        public void ABlockedLibrary_CountedOnceEvenWhenTheSdkSeesTheCrashFirst()
        {
            StartWithConsent(_server.Dsn);
            var error = Thrown(new DllNotFoundException("OpenCvSharpExtern (0x800711C7)"));
            SentrySdk.CaptureException(error);
            var notice = new GI_Subtitles.App.FileBlockNotice();
            Assert.IsTrue(notice.TryHandle(error, _ => { }, requireLibraryLoad: true));
            CrashReportingService.Shutdown();
            _server.WaitFor(items => items.Any(i => i.Type == "event"));
            using var payload = JsonDocument.Parse(_server.Items.Single(i => i.Type == "event").Payload);
            Assert.AreEqual("app-control", payload.RootElement.GetProperty("tags").GetProperty("context").GetString());
        }

        [TestMethod]
        public void ABlockedReaderAndItsRetry_ShowOneNoticeAndCountAsOneWindowsBlock()
        {
            StartWithConsent(_server.Dsn);
            var notice = new GI_Subtitles.App.FileBlockNotice();
            var native = new DllNotFoundException("OpenCvSharpExtern (0x800711C7)");
            var error = new Exception("Failed to load both OCR models",
                new TypeInitializationException("OpenCvSharp.Internal.NativeMethods", native));
            var files = new List<string>();
            Action queued = null;
            Assert.IsFalse(notice.TryHandle(new DllNotFoundException("missing"), b => files.Add(b.File)));
            Assert.IsTrue(notice.TryHandle(error, _ => files.Add("queued"), enqueue: callback => queued = callback));
            Assert.AreEqual(0, files.Count);
            // A terminating thread must be able to display help before the dispatcher runs.
            Assert.IsTrue(notice.TryHandle(new AggregateException(error), b => files.Add(b.File)));
            queued();
            CollectionAssert.AreEqual(new[] { "OpenCvSharpExtern.dll" }, files);
            CrashReportingService.Shutdown();
            _server.WaitFor(items => items.Any(i => i.Type == "event"));
            using var payload = JsonDocument.Parse(_server.Items.Single(i => i.Type == "event").Payload);
            Assert.AreEqual("app-control", payload.RootElement.GetProperty("tags").GetProperty("context").GetString());
        }

        /// <summary>
        /// The unhandled-exception handlers log the crash and report its exception: one crash, one event
        /// (KAPTION-DESKTOP-4 and -5 were the same start-up crash, once from each).
        /// </summary>
        [TestMethod]
        public void AHandlerLineItReportsItself_IsOneEvent()
        {
            StartWithConsent(_server.Dsn);
            string id = Guid.NewGuid().ToString("N");
            var ex = Thrown(new InvalidOperationException($"crash {id}"));

            SentryAppender.LogWithoutForwarding(() => AppLogger.Log.Error($"Unhandled UI exception: {ex}"));
            CrashReportingService.ReportException(ex, "ui");
            AppLogger.Log.Error($"after {id}");

            CrashReportingService.Shutdown();
            _server.WaitFor(all => all.Count(i => i.Type == "event" && i.Payload.Contains(id)) >= 2);
            Thread.Sleep(500);
            var events = _server.Items.Where(i => i.Type == "event" && i.Payload.Contains(id)).ToList();
            Assert.AreEqual(2, events.Count, "the crash once, then the next Error line still leaves");
            Assert.IsFalse(events.Any(e => e.Payload.Contains("Unhandled UI exception")), "the handler's own line stays local");
        }

        /// <summary>
        /// An error in a loop, whichever way it goes out, gets a few reports a day. It must not hide another error that fails in
        /// the same .NET call, nor the crash that closes the app, and the player's own log keeps every one of them.
        /// </summary>
        [TestMethod]
        public void OneRepeatingError_NeverHidesAnotherOrTheCrash_AndEachDayStartsFresh()
        {
            var now = new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);
            CrashReportingService.Budget = new ReportBudget(() => now);
            var log = new MemoryAppender();
            log.ActivateOptions();
            Repo.Root.AddAppender(log);
            try
            {
                StartWithConsent(_server.Dsn);
                string id = Guid.NewGuid().ToString("N");
                void Repeat(int times, Action<int> error)
                {
                    for (int i = 0; i < times; i++) { now = now.AddMinutes(2); error(i); }
                }

                Repeat(6, i => AppLogger.Log.Error($"settings-{id} try {i}", Denied(SentryAppender.LogWithoutForwarding)));
                Repeat(1, _ => AppLogger.Log.Error($"dictionary-{id}", Denied(open => new ReportBudget(() => { open(); return now; }).TryTake("", false, out string _))));
                Repeat(6, _ => AppLogger.Log.Error($"picture-{id}", Denied(open => open())));
                Repeat(1, _ => AppLogger.Log.Error($"sound-{id}", Denied(open => open())));
                Repeat(6, _ => CrashReportingService.ReportException(Thrown(new InvalidOperationException($"layout-{id}")), "ui"));
                LeaveFaultedTasks($"task-{id}");
                Repeat(20, i => AppLogger.Log.Error($"{i} other-{id}"));
                CrashReportingService.ReportException(Thrown(new InvalidOperationException($"fatal-{id}")), "fatal", endsApp: true);
                now = now.AddDays(1);
                AppLogger.Log.Error($"settings-{id} next day", Denied(SentryAppender.LogWithoutForwarding));

                CrashReportingService.Shutdown();
                _server.WaitFor(all => all.Any(i => i.Payload.Contains("next day")));
                Thread.Sleep(500);
                var sent = _server.Items.Where(i => i.Type == "event").Select(i => JsonDocument.Parse(i.Payload).RootElement)
                    .Select(e => e.TryGetProperty("extra", out var x) && x.TryGetProperty("log_message", out var m) ? m.GetString()
                        : e.TryGetProperty("exception", out _) ? ExceptionValue(e) : MessageText(e)).ToList();
                int Sent(string what) => sent.Count(t => t.Contains($"{what}-{id}"));

                Assert.AreEqual(ReportBudget.PerError + 1, Sent("settings"), "three on the first day, one on the next");
                Assert.AreEqual(1, Sent("dictionary"), "the same .NET call, another place of ours");
                Assert.AreEqual(ReportBudget.PerError, Sent("picture"));
                Assert.AreEqual(1, Sent("sound"), "the same .NET call and no place of ours: the line tells them apart");
                Assert.AreEqual(ReportBudget.PerError, Sent("layout"), "a reported exception counts as well");
                Assert.AreEqual(0, Sent("task"), "the SDK sends nothing past the budget by itself");
                Assert.AreEqual(ReportBudget.PerDay, sent.Count - Sent("fatal") - 1, "the day's total");
                Assert.AreEqual(1, Sent("fatal"), "the crash that closes the app goes out on a used-up day");

                var lines = log.GetEvents().Select(e => e.RenderedMessage).ToList();
                Assert.AreEqual(6, lines.Count(l => l.StartsWith("[CRASH-REPORT:ui]")), "the local record stays in every case");
                Assert.AreEqual(4, lines.Count(l => l.StartsWith("Crash reports: ")), "said once for each error held back, once for the total");
            }
            finally
            {
                Repo.Root.RemoveAppender(log);
            }
        }

        /// <summary>One .NET failure reached through <paramref name="ours"/>: the deepest frame is always the same.</summary>
        private static Exception Denied(Action<Action> ours)
        {
            try { ours(() => File.ReadAllText(Path.GetTempPath() + "no such folder/x")); }
            catch (IOException ex) { return ex; }
            throw new AssertFailedException("the read had to fail");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void StartFaultedTask(string message) => Task.Run(() => throw new InvalidOperationException(message)).ContinueWith(_ => { }).Wait();

        private static void LeaveFaultedTasks(string message)
        {
            for (int i = 0; i < 3; i++) StartFaultedTask(message);
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        [TestMethod]
        public void NothingLeaves_WithoutConsentOrWithAnEmptyDsn()
        {
            AppConfig.Set(DsnKey, _server.Dsn);
            AppConfig.Set(ConsentKey, false);
            CrashReportingService.Initialize();
            Assert.IsFalse(CrashReportingService.IsEnabled, "no consent: the SDK stays off");
            Assert.IsFalse(SentrySdk.IsEnabled);
            WriteEveryPcLine(Guid.NewGuid().ToString("N"));
            AppLogger.Log.Error($"no consent {Guid.NewGuid():N}");
            CrashReportingService.ReportException(Thrown(new InvalidOperationException("no consent")), "test");

            // On, then switched off again in the same run.
            AppConfig.Set(ConsentKey, true);
            CrashReportingService.RefreshConsent();
            Assert.IsTrue(CrashReportingService.IsEnabled);
            AppConfig.Set(ConsentKey, false);
            CrashReportingService.RefreshConsent();
            Assert.IsFalse(SentrySdk.IsEnabled, "switched off: the SDK is closed");
            WriteEveryPcLine(Guid.NewGuid().ToString("N"));
            AppLogger.Log.Error($"switched off {Guid.NewGuid():N}");
            CrashReportingService.ReportException(Thrown(new InvalidOperationException("switched off")), "test");

            AppConfig.Set(DsnKey, "");
            AppConfig.Set(ConsentKey, true);
            CrashReportingService.Initialize();
            Assert.IsFalse(CrashReportingService.IsEnabled, "an empty DSN keeps the SDK off");
            Assert.IsFalse(SentrySdk.IsEnabled);
            AppLogger.Log.Error($"empty dsn {Guid.NewGuid():N}");
            CrashReportingService.ReportException(Thrown(new InvalidOperationException("empty dsn")), "test");

            Thread.Sleep(1000);
            Assert.AreEqual(0, _server.RequestCount, "nothing reached the listener");
        }

        [TestMethod]
        public void OnlyErrorEventsLeave_NoLogsMetricsSessionsOrTraces()
        {
            StartWithConsent(_server.Dsn);
            Assert.IsTrue(CrashReportingService.IsEnabled);

            string id = Guid.NewGuid().ToString("N");
            SentrySdk.Logger.LogError("structured log {0}", id);
            SentrySdk.Metrics.EmitCounter("kaption.test.counter", 1);
            SentrySdk.StartTransaction("kaption.test", "test").Finish();
            AppLogger.Log.Error($"sentinel {id}");

            // Close drains every queue and batch, so whatever would leave has left once it returns.
            CrashReportingService.Shutdown();
            _server.WaitFor(all => all.Any(i => i.Type == "event" && i.Payload.Contains(id)));
            Thread.Sleep(500);
            var items = _server.Items;

            Assert.IsTrue(items.Any(i => i.Type == "event" && i.Payload.Contains(id)), "the sentinel error arrived");
            var others = items.Select(i => i.Type).Where(t => t is not ("event" or "client_report")).Distinct().ToList();
            Assert.AreEqual(0, others.Count, "only error events (and the SDK's dropped-event counts) leave: " + string.Join(", ", others));
        }

        /// <summary>
        /// A yes to the first consent text sends what it said (the error, no PC facts) until the new text is answered;
        /// then reports carry the PC. The exhausted recovery is one event however often it is hit, never an Error line too.
        /// </summary>
        [TestMethod]
        public void PcFacts_OnlyAfterTheNewConsent_AndExhaustedRecoveryIsOneEvent()
        {
            // The temporary test profile: these keys start absent and are removed again.
            string[] keys = { CrashConsent.TextVersionKey, CrashConsent.PromptShownKey, CrashConsent.PromptShownAtKey, CrashConsent.QuestionVersionKey, CrashConsent.PcFactsKey };
            string id = Guid.NewGuid().ToString("N");
            try
            {
                AppConfig.Remove(CrashConsent.TextVersionKey);
                AppConfig.Remove(CrashConsent.QuestionVersionKey);
                AppConfig.Remove(CrashConsent.PcFactsKey);
                AppConfig.Set(CrashConsent.PromptShownKey, true);
                StartWithConsent(_server.Dsn);
                Assert.AreEqual(CrashReportLevel.ErrorsOnly, CrashConsent.Default.Level);
                var timings = PcCheck.Default.Timings;
                timings.ReaderBuilt(PcVerdicts.WarmUpReads);
                for (int i = 0; i < PcVerdicts.WarmUpReads; i++) timings.Record(3000, false);
                for (int i = 0; i < PcVerdicts.WindowReads; i++) timings.Record(100, true);
                for (int i = 0; i < PcVerdicts.WindowReads; i++) timings.Record(1700, true);
                WriteEveryPcLine(id);
                AppLogger.Log.Error($"old consent {id}");
                CrashReportingService.ReportException(Thrown(new OcrRuntimeUnavailableException("0x8007045A",
                    OcrRuntimeDiagnostics.Probe(), new DllNotFoundException($"old crash {id}"))), "engine-init");
                Assert.IsFalse(CrashReportingService.PcReports.CannotKeepUp(PcReason.ReadingSlow), "no PC event on the old text");

                var old = _server.WaitFor(all => all.Count(i => i.Type == "event") >= 3).Where(i => i.Type == "event").Select(i => i.Payload).ToList();
                Assert.AreEqual(3, old.Count, "the exhausted recovery, the Error line and the crash");
                foreach (string p in old) AssertNoPcFacts(p);

                CrashConsent.Default.Answer(true, "test");
                AppLogger.Log.Error($"new consent {id}");
                var check = new PcCheck(new MemorySettingsStore(), () => DateTimeOffset.UtcNow, () => null, CrashReportingService.PcReports);
                check.RecoveryExhausted();
                check.RecoveryExhausted();
                Assert.IsTrue(CrashReportingService.PcReports.CannotKeepUp(PcReason.ReadingSlow), "the PC event on the new text");

                CrashReportingService.Shutdown();
                _server.WaitFor(all => all.Count(i => i.Type == "event") >= 6);
                Thread.Sleep(500);
                var events = _server.Items.Where(i => i.Type == "event").Select(i => i.Payload).Except(old).ToList();

                string fresh = events.Single(p => p.Contains("new consent " + id));
                StringAssert.Contains(fresh, $"Test CPU {id}");
                StringAssert.Contains(fresh, "pc.memory_gb");
                StringAssert.Contains(fresh, $"Test model {id}");

                var exhausted = events.Where(p => p.Contains("ocr-recovery-exhausted")).ToList();
                Assert.AreEqual(1, exhausted.Count, "one event for the exhausted recovery");
                Assert.IsFalse(events.Any(p => p.Contains("automatic runtime recovery is exhausted")), "its log line stays local");
                string slow = events.Single(p => p.Contains("pc-cannot-keep-up"));
                using var doc = JsonDocument.Parse(slow);
                Assert.AreEqual("warning", doc.RootElement.GetProperty("level").GetString());
                Assert.AreEqual("Reading cannot keep up on this PC", MessageText(doc.RootElement), "a constant title groups it");
                var facts = doc.RootElement.GetProperty("contexts").GetProperty("pc");
                Assert.AreEqual(100, facts.GetProperty("initial_median_read_ms").GetInt32());
                Assert.AreEqual(1700, facts.GetProperty("median_read_ms").GetInt32());
            }
            finally
            {
                PcCheck.Default.Timings.StartWindow();
                foreach (string k in keys) AppConfig.Remove(k);
            }
        }

        /// <summary>The whole event as it left: no PC name or figure anywhere, and only the fields the first consent text's events had.</summary>
        private static void AssertNoPcFacts(string payload)
        {
            foreach (string fact in new[] { "Test CPU", "Test GPU", "Test provider", "Test model", "logical cores", "Reading summary", "free memory", "\"pc." })
                Assert.IsFalse(payload.Contains(fact), $"\"{fact}\" left on the old consent: {payload}");
            if (GI_Subtitles.Services.Capture.DxgiScreenCapture.TryGetAdapterName(0, out string card) && !string.IsNullOrWhiteSpace(card))
                Assert.IsFalse(payload.Contains(card), "this machine's graphics card left on the old consent");

            // Names, not values: whatever a new SDK version adds by itself (2.7.0's sent memory and the core count) fails here.
            using var doc = JsonDocument.Parse(payload);
            JsonElement root = doc.RootElement;
            Assert.IsFalse(root.TryGetProperty("breadcrumbs", out _), "log lines are no breadcrumbs");
            Assert.IsFalse(root.TryGetProperty("extra", out _));
            JsonElement contexts = root.GetProperty("contexts");
            AssertOnly(contexts, "app", "device", "os", "runtime", "trace", "Current Culture", "Current UI Culture", "Dynamic Code");
            AssertOnly(contexts.GetProperty("device"), "type", "timezone", "timezone_display_name", "boot_time");
            AssertOnly(root.GetProperty("tags"), "context", "log_level", "activation_id");
            Assert.IsFalse(root.TryGetProperty("user", out var user) && user.TryGetProperty("id", out _), "nobody signed in, yet an id of this PC left (the SDK's own)");
        }

        private static void AssertOnly(JsonElement element, params string[] allowed) =>
            Assert.AreEqual("", string.Join(", ", element.EnumerateObject().Select(p => p.Name).Except(allowed)), "fields the first consent text does not cover");

        /// <summary>Every log line and report of the PC check: the facts, the reader, a slow PC, an exhausted recovery, the summary.</summary>
        private static void WriteEveryPcLine(string id)
        {
            var pc = new PcSnapshot(8_350_000_000UL, 600_000_000UL, 4, $"Test CPU {id}", X86Level.V3, new[] { new GpuFact($"Test GPU {id}", 128, false) }, "10.0.19045.0");
            var reader = new ReaderFacts($"Test provider {id}", $"Test model {id}", false, 900);
            PcSnapshot.SetCurrentForTests(pc, reader);
            AppLogger.Log.Info(pc.Describe());
            var check = new PcCheck(new MemorySettingsStore(), () => DateTimeOffset.UtcNow, () => 600_000_000UL, CrashReportingService.PcReports);
            check.ReaderReady(reader);
            check.SessionStarted();
            for (int i = 0; i < PcVerdicts.WarmUpReads + PcVerdicts.SustainedReads; i++) check.RecordRead(1700, true);
            check.RecoveryExhausted();
            check.EndSession("stopped");
        }

        private static Exception Thrown(Exception ex)
        {
            try { throw ex; }
            catch (Exception caught) { return caught; }
        }

        private static string MessageText(JsonElement root)
        {
            // The SDK writes a captured message as "logentry"; older payloads used "message".
            if (!root.TryGetProperty("logentry", out var m)) m = root.GetProperty("message");
            if (m.ValueKind == JsonValueKind.String) return m.GetString();
            return m.TryGetProperty("message", out var raw) ? raw.GetString()
                : m.TryGetProperty("formatted", out var formatted) ? formatted.GetString() : m.GetRawText();
        }

        private static string ExceptionValue(JsonElement root) =>
            string.Join("\n", root.GetProperty("exception").GetProperty("values").EnumerateArray()
                .Select(v => v.TryGetProperty("value", out var value) ? value.GetString() : ""));

        /// <summary>
        /// A Sentry ingest endpoint on localhost: takes envelopes, answers 200 and keeps every item it was sent.
        /// HttpListener on a localhost prefix needs no URL reservation or admin rights.
        /// </summary>
        private sealed class LoopbackSentry : IDisposable
        {
            public sealed record Item(string Type, string Payload);

            private readonly HttpListener _listener = new();
            private readonly List<Item> _items = new();
            private readonly CancellationTokenSource _stop = new();
            private readonly Task _loop;
            private int _requests;

            public LoopbackSentry()
            {
                int port = FreePort();
                _listener.Prefixes.Add($"http://localhost:{port}/");
                _listener.Start();
                Dsn = $"http://kaptiontest@localhost:{port}/1";
                _loop = Task.Run(ServeAsync);
            }

            public string Dsn { get; }
            public int RequestCount => Volatile.Read(ref _requests);

            public IReadOnlyList<Item> Items
            {
                get { lock (_items) return _items.ToList(); }
            }

            public IReadOnlyList<Item> WaitFor(Func<IReadOnlyList<Item>, bool> done, int timeoutMs = 15000)
            {
                var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while (DateTime.UtcNow < deadline)
                {
                    var now = Items;
                    if (done(now)) return now;
                    SentrySdk.Flush(TimeSpan.FromMilliseconds(200));
                    Thread.Sleep(50);
                }
                return Items;
            }

            private async Task ServeAsync()
            {
                while (!_stop.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch (Exception) when (_stop.IsCancellationRequested || !_listener.IsListening) { return; }

                    Interlocked.Increment(ref _requests);
                    try
                    {
                        byte[] body = Decode(ctx.Request.InputStream, ctx.Request.Headers["Content-Encoding"]);
                        var parsed = ParseEnvelope(body);
                        lock (_items) _items.AddRange(parsed);
                    }
                    finally
                    {
                        ctx.Response.StatusCode = 200;
                        byte[] ok = Encoding.UTF8.GetBytes("{}");
                        ctx.Response.ContentType = "application/json";
                        ctx.Response.OutputStream.Write(ok, 0, ok.Length);
                        ctx.Response.Close();
                    }
                }
            }

            private static byte[] Decode(Stream input, string encoding)
            {
                using Stream decoded = encoding?.Trim().ToLowerInvariant() switch
                {
                    "gzip" => new GZipStream(input, CompressionMode.Decompress),
                    "deflate" => new ZLibStream(input, CompressionMode.Decompress),
                    "br" => new BrotliStream(input, CompressionMode.Decompress),
                    _ => input,
                };
                using var ms = new MemoryStream();
                decoded.CopyTo(ms);
                return ms.ToArray();
            }

            /// <summary>Envelope: a header line, then per item a header line and a payload (length bytes, or one line).</summary>
            private static List<Item> ParseEnvelope(byte[] body)
            {
                var items = new List<Item>();
                int pos = 0;
                ReadLine(body, ref pos);
                while (pos < body.Length)
                {
                    string header = ReadLine(body, ref pos);
                    if (string.IsNullOrWhiteSpace(header)) continue;
                    using var doc = JsonDocument.Parse(header);
                    string type = doc.RootElement.GetProperty("type").GetString();
                    string payload;
                    if (doc.RootElement.TryGetProperty("length", out var length))
                    {
                        int n = length.GetInt32();
                        payload = Encoding.UTF8.GetString(body, pos, n);
                        pos += n;
                        if (pos < body.Length && body[pos] == (byte)'\n') pos++;
                    }
                    else
                    {
                        payload = ReadLine(body, ref pos);
                    }
                    items.Add(new Item(type, payload));
                }
                return items;
            }

            private static string ReadLine(byte[] body, ref int pos)
            {
                int end = Array.IndexOf(body, (byte)'\n', pos);
                if (end < 0) end = body.Length;
                string line = Encoding.UTF8.GetString(body, pos, end - pos);
                pos = Math.Min(end + 1, body.Length);
                return line;
            }

            private static int FreePort()
            {
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                int port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
                return port;
            }

            public void Dispose()
            {
                _stop.Cancel();
                _listener.Stop();
                _listener.Close();
                try { _loop.Wait(2000); } catch (AggregateException) { }
                _stop.Dispose();
            }
        }
    }
}
