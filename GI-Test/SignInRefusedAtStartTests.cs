using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Services.Network;
using GI_Subtitles.Services.Security;
using GI_Subtitles.Views.Shell;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    /// <summary>
    /// A PC whose stored sign-in the server refuses must reach the sign-in, never the same dead window on every start
    /// (2026-12-02: the device token died 30 days after its sign-in while heartbeats kept the device row and the PC's
    /// own expiry alive). The stored activation lives in the
    /// test run's temporary data root (TestEnvironment), never the real profile.
    /// </summary>
    [TestClass]
    [DoNotParallelize] // one activation.dat per test process
    public class SignInRefusedAtStartTests
    {
        [TestCleanup]
        public void Cleanup() => ActivationStore.Clear();

        [TestMethod]
        public async Task PastItsExp_TheServerStillDecides_AndTheKeyItGivesIsStored()
        {
            // Since 2026-12-02 the Worker accepts a signed token of a live, unrevoked device whatever its exp. The
            // desktop must ask rather than send the player to the sign-in on its own clock.
            string jwt = Jwt(DateTimeOffset.UtcNow.AddDays(-20));
            ActivationStore.Save(Activation(jwt));
            string secret = Convert.ToBase64String(new byte[32]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var now = DateTimeOffset.UtcNow; // the key is fresh by this run's own clock, whatever the date
            using var server = new StubApi(200,
                $"{{\"device_secret_b64\":\"{secret}\",\"issued_at\":\"{now:O}\"," +
                $"\"expires_at\":\"{now.AddDays(30):O}\",\"version\":{KaptionApiClient.FileProtectionSchemeVersion}," +
                "\"algorithm\":\"x\",\"pbkdf2_iterations\":100000}");
            var api = new KaptionApiClient(server.BaseUrl);
            using var license = new LicenseService(api);

            var result = await DeviceKeyBootstrap.FetchAsync(license, jwt, (_, fallback) => fallback, api: api);

            Assert.IsNull(result.Error, "the server let the token in: " + result.Error);
            Assert.IsFalse(result.SessionRefused);
            Assert.IsTrue(license.CurrentActivation?.HasDeviceFileProtectionSecret == true, "the key is stored");
            Assert.IsNotNull(ActivationStore.Load(), "and the sign-in stays");
        }

        [TestMethod]
        public async Task FileKeyFetch_RefusedWith401_ForgetsTheStoredSignIn()
        {
            string jwt = Jwt(DateTimeOffset.UtcNow.AddDays(3)); // looks alive here, refused there (revoked, or a slow clock)
            ActivationStore.Save(Activation(jwt));
            using var server = new StubApi(401, "{\"error\":\"invalid_token\"}");
            var api = new KaptionApiClient(server.BaseUrl);
            using var license = new LicenseService(api);

            var result = await DeviceKeyBootstrap.FetchAsync(license, jwt, (_, fallback) => fallback, api: api);

            Assert.IsTrue(result.SessionRefused);
            Assert.IsNotNull(result.Error);
            Assert.IsNull(license.CurrentActivation, "the refused session is gone from memory");
            Assert.IsNull(ActivationStore.Load(), "and from disk, so the next start opens the sign-in");
        }

        [TestMethod]
        public async Task FileKeyFetch_ServerDown_KeepsTheStoredSignIn_EvenPastItsExp()
        {
            string jwt = Jwt(DateTimeOffset.UtcNow.AddDays(-20)); // only a 401 signs out, never this PC's clock
            ActivationStore.Save(Activation(jwt));
            using var server = new StubApi(503, "{}");
            var api = new KaptionApiClient(server.BaseUrl);
            using var license = new LicenseService(api);

            var result = await DeviceKeyBootstrap.FetchAsync(license, jwt, (_, fallback) => fallback, api: api);

            Assert.IsFalse(result.SessionRefused);
            Assert.IsNotNull(result.Error);
            Assert.IsNotNull(ActivationStore.Load(), "a network failure never signs the player out");
        }

        /// <summary>A PC that was off for weeks starts without internet: the subtitles on its disk still open.</summary>
        [TestMethod]
        public async Task FileKeyPastItsDate_ServerDown_AnInstalledFileStillOpens()
        {
            string file = Path.Combine(Path.GetTempPath(), $"kaption-key-{Guid.NewGuid():N}.gisub");
            var installed = Activation(Jwt(DateTimeOffset.UtcNow.AddDays(-20)));
            ActivationStore.Save(installed);
            using var server = new StubApi(503, "{}");
            var api = new KaptionApiClient(server.BaseUrl);
            using var license = new LicenseService(api);
            using var app = UseLicense(license);
            try
            {
                new ServerKeyFileProtectionService(() => TestProtection.FakeActivation()).EncryptBytes("subtitles"u8.ToArray(), file);

                Assert.IsTrue(await DeviceKeyBootstrap.EnsureAsync(license, TimeSpan.FromSeconds(1), api), "no answer changes nothing");
                using var stream = FileProtectionFactory.Create().DecryptToStream(file);
                Assert.AreEqual("subtitles", new StreamReader(stream).ReadToEnd());
            }
            finally { File.Delete(file); }
        }

        /// <summary>
        /// Back after more than the sign-in's 30 days: the server renews it without a window, only its refusal asks for a
        /// sign-in, and without an answer the sign-in stays and Kaption opens.
        /// </summary>
        [TestMethod]
        [DataRow(200, true, false)]
        [DataRow(401, false, true)]
        [DataRow(503, false, false)]
        public async Task PastItsThirtyDays_TheServerDecides(int status, bool active, bool signedOut)
        {
            var stored = Activation(Jwt(DateTimeOffset.UtcNow.AddDays(-20)));
            stored.ExpiresAtUnix = DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeSeconds();
            ActivationStore.Save(stored);
            using var server = new StubApi(status, Heartbeat);
            using var license = new LicenseService(new KaptionApiClient(server.BaseUrl));
            Assert.IsFalse(license.IsActivated);

            Assert.AreEqual(active, await license.ConfirmSessionAsync(TimeSpan.FromSeconds(2)));
            Assert.AreEqual(signedOut, license.IsSignedOut);
            Assert.AreEqual(!signedOut, ActivationStore.Load() != null);
        }

        /// <summary>A sign-in made while the PC's clock ran ahead works again once the clock is right and the server answered.</summary>
        [TestMethod]
        public async Task ClockPutBack_TheNextAnswerOpensReadingAgain()
        {
            var stored = Activation(Jwt(DateTimeOffset.UtcNow.AddDays(3)));
            stored.StoredAtUtc = DateTime.UtcNow.AddDays(5);
            ActivationStore.Save(stored);
            using var server = new StubApi(200, Heartbeat);
            using var license = new LicenseService(new KaptionApiClient(server.BaseUrl));
            Assert.IsFalse(license.IsActivated);

            Assert.IsTrue(await license.ConfirmSessionAsync(TimeSpan.FromSeconds(5)));
            Assert.IsFalse(license.ClockLooksWrong);
        }

        /// <summary>The clock is put right while Kaption runs, after an answer it dated weeks ahead: "Try again" really asks.</summary>
        [TestMethod]
        public async Task ClockPutBackWhileRunning_TryAgainAsksTheServer()
        {
            ActivationStore.Save(Activation(Jwt(DateTimeOffset.UtcNow.AddDays(3))));
            using var server = new StubApi(200, Heartbeat);
            using var license = new LicenseService(new KaptionApiClient(server.BaseUrl));
            Assert.IsTrue(await license.ConfirmSessionAsync(TimeSpan.FromSeconds(5)));
            var ahead = DateTime.UtcNow.AddDays(40);
            license.CurrentActivation.StoredAtUtc = ahead;
            typeof(LicenseService).GetField("_lastHeartbeatAtUtc", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).SetValue(license, ahead);
            Assert.IsFalse(license.IsActivated);

            Assert.IsTrue(await license.ConfirmSessionAsync(TimeSpan.FromSeconds(5)));
            Assert.AreEqual(2, server.Paths.Count);
        }

        /// <summary>A PC months ahead: the server renews the sign-in, and here it is over already. The player hears about the date.</summary>
        [TestMethod]
        public async Task ClockMonthsAhead_IsSaid_NotTakenForASignOut()
        {
            ActivationStore.Save(Activation(Jwt(DateTimeOffset.UtcNow.AddDays(3))));
            using var server = new StubApi(200, HeartbeatFor(DateTimeOffset.UtcNow.AddDays(-60)));
            using var license = new LicenseService(new KaptionApiClient(server.BaseUrl));

            Assert.IsFalse(await license.ConfirmSessionAsync(TimeSpan.FromSeconds(5)));
            Assert.IsTrue(license.ClockLooksWrong);
            Assert.IsFalse(license.IsSignedOut);
        }

        /// <summary>
        /// The PC is removed on the site while the player plays: the running app learns it once, keeps the files it uses
        /// open, and a late refusal of the old sign-in does not end the new one.
        /// </summary>
        [TestMethod]
        public async Task RefusedWhilePlaying_IsASignOut_TheAppGoesOn_AndANewSignInStays()
        {
            string file = Path.Combine(Path.GetTempPath(), $"kaption-key-{Guid.NewGuid():N}.gisub");
            var playing = Activation(Jwt(DateTimeOffset.UtcNow.AddDays(3)));
            ActivationStore.Save(playing);
            using var server = new StubApi(401, "{\"error\":\"invalid_token\"}");
            using var license = new LicenseService(new KaptionApiClient(server.BaseUrl));
            using var app = UseLicense(license);
            var watch = new SessionWatch(license);
            var seen = new System.Collections.Generic.List<SessionChange>();
            license.ActivationStateChanged += (_, _) => seen.Add(watch.Next());
            try
            {
                var files = FileProtectionFactory.Create();
                files.EncryptBytes("subtitles"u8.ToArray(), file);

                Assert.IsFalse(await license.RefreshHeartbeatAsync(CancellationToken.None));
                license.ReportRemoteRevocation("a second call that was under way", playing.DeviceSessionJwt);
                CollectionAssert.AreEqual(new[] { SessionChange.SignedOut }, seen, "told once");
                using (var stream = files.DecryptToStream(file))
                    Assert.AreEqual("subtitles", new StreamReader(stream).ReadToEnd(), "what is loaded still reads its files");

                var again = Activation("the-new-sign-in");
                typeof(LicenseService).GetField("_current", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).SetValue(license, again);
                Assert.AreEqual(SessionChange.SignedIn, watch.Next());
                Assert.IsFalse(license.ReportRemoteRevocation("late", playing.DeviceSessionJwt));
                Assert.IsFalse(license.IsSignedOut);
            }
            finally { File.Delete(file); }
        }

        private static string Heartbeat => HeartbeatFor(DateTimeOffset.UtcNow.AddDays(30));

        private static string HeartbeatFor(DateTimeOffset end) =>
            $"{{\"ok\":true,\"soft_expires_at\":{end.AddDays(-7).ToUnixTimeSeconds()},\"hard_expires_at\":{end.ToUnixTimeSeconds()}}}";

        private static ActivationData Activation(string jwt)
        {
            var a = TestProtection.FakeActivation();
            a.DeviceSessionJwt = jwt;
            a.DeviceFileProtectionExpiresAtUnixMs = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds();
            return a;
        }

        /// <summary>A token shaped like the Worker's (HS256, exp in seconds); the signature is never checked here.</summary>
        private static string Jwt(DateTimeOffset exp)
        {
            static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return B64("{\"alg\":\"HS256\",\"typ\":\"JWT\"}") + "." +
                   B64($"{{\"sub\":\"u\",\"purpose\":\"device_session\",\"jti\":\"j\",\"exp\":{exp.ToUnixTimeSeconds()}}}") + ".c2ln";
        }

        /// <summary>Makes <paramref name="license"/> the app's own until disposed: FileProtectionFactory reads it there.</summary>
        private static IDisposable UseLicense(LicenseService license)
        {
            var property = typeof(GI_Subtitles.App).GetProperty(nameof(GI_Subtitles.App.LicenseService));
            object before = property.GetValue(null);
            property.SetValue(null, license);
            return new Restore(() => property.SetValue(null, before));
        }

        private sealed class Restore(Action undo) : IDisposable
        {
            public void Dispose() => undo();
        }
    }
}
