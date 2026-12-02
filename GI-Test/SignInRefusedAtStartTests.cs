using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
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
    /// own expiry alive; record: .plan/in-progress/SIGNIN-REFUSED-AT-START.md). The stored activation lives in the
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
            // #518 (2026-12-02): the Worker accepts a signed token of a live, unrevoked device whatever its exp. The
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

        /// <summary>Answers every request on a loopback port with one status and body.</summary>
        private sealed class StubApi : IDisposable
        {
            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _stop = new();

            public StubApi(int status, string body)
            {
                _listener.Start();
                BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
                _ = Task.Run(() => ServeAsync(status, body));
            }

            public string BaseUrl { get; }

            private async Task ServeAsync(int status, string body)
            {
                byte[] payload = Encoding.UTF8.GetBytes(body);
                while (!_stop.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                    catch (Exception) { return; }
                    using (client)
                    {
                        try
                        {
                            var stream = client.GetStream();
                            var request = new StringBuilder();
                            var buffer = new byte[4096];
                            while (!request.ToString().Contains("\r\n\r\n"))
                            {
                                int read = await stream.ReadAsync(buffer, _stop.Token);
                                if (read == 0) break;
                                request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                            }
                            string head = $"HTTP/1.1 {status} Stub\r\nContent-Type: application/json\r\n" +
                                          $"Content-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
                            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), _stop.Token);
                            await stream.WriteAsync(payload, _stop.Token);
                        }
                        catch (Exception) when (_stop.IsCancellationRequested) { return; }
                        catch (IOException) { /* the client hung up; serve the next one */ }
                    }
                }
            }

            public void Dispose()
            {
                _stop.Cancel();
                _listener.Stop();
            }
        }
    }
}
