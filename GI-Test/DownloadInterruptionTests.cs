using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Services.Network;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    // A network interruption must allow resuming a roughly 100 MB pack and must not be reported as a disk error.
    [TestClass]
    public class DownloadInterruptionTests
    {
        private const int Size = 300_000, Cut = 4096;
        private static readonly byte[] Payload = Enumerable.Range(0, Size).Select(i => (byte)(i * 31 % 251)).ToArray();

        private static Func<int, TimeSpan> _savedDelay;

        [TestInitialize]
        public void NoWaiting()
        {
            _savedDelay = KaptionApiClient.ResumeDelay;
            KaptionApiClient.ResumeDelay = _ => TimeSpan.Zero;
        }

        [TestCleanup]
        public void Restore() => KaptionApiClient.ResumeDelay = _savedDelay;

        private static FileMetadata Meta() => JsonSerializer.Deserialize<FileMetadata>(
            $"{{\"id\":\"rel_test\",\"game\":\"genshin\",\"language\":\"pl\",\"file_size\":{Size}," +
            $"\"file_sha256\":\"{Convert.ToHexStringLower(SHA256.HashData(Payload))}\"}}");

        [TestMethod]
        public async Task ACutOffDownload_ResumesFromTheBytesOnDisk()
        {
            using var server = new ScriptedServer(
                (_, s) => Send(s, 200, Payload[..Cut], declared: Size),                       // cut off after 4 KB
                (head, s) => head.Contains($"Range: bytes={Cut}-", StringComparison.OrdinalIgnoreCase)
                    ? Send(s, 206, Payload[Cut..], declared: Size - Cut, range: $"bytes {Cut}-{Size - 1}/{Size}")
                    : Send(s, 400, Array.Empty<byte>(), declared: 0));
            string dest = TempDest();
            try
            {
                await new KaptionApiClient(server.BaseUrl).DownloadFileAsync("jwt", Meta(), dest, null, CancellationToken.None);

                CollectionAssert.AreEqual(Payload, File.ReadAllBytes(dest), "the two halves make the whole file");
                Assert.AreEqual(2, server.Requests.Count, "one cut-off request, one resume");
                Assert.IsFalse(Directory.GetFiles(Path.GetDirectoryName(dest), Path.GetFileName(dest) + "*.part").Any());
            }
            finally { Clean(dest); }
        }

        [TestMethod]
        public async Task AServerThatIgnoresRange_StillGivesTheWholeFile()
        {
            // A 200 response to Range contains the full body, so discard the partial file.
            using var server = new ScriptedServer(
                (_, s) => Send(s, 200, Payload[..Cut], declared: Size),
                (_, s) => Send(s, 200, Payload, declared: Size));
            string dest = TempDest();
            try
            {
                await new KaptionApiClient(server.BaseUrl).DownloadFileAsync("jwt", Meta(), dest, null, CancellationToken.None);
                CollectionAssert.AreEqual(Payload, File.ReadAllBytes(dest));
            }
            finally { Clean(dest); }
        }

        [TestMethod]
        public async Task ALinkThatKeepsDropping_FailsAsTheNetworkAndKeepsThePartForTheNextSync()
        {
            using var server = new ScriptedServer(Enumerable.Repeat<Func<string, Stream, Task>>(
                (_, s) => Send(s, 200, Payload[..Cut], declared: Size), 20).ToArray());
            string dest = TempDest();
            try
            {
                var ex = await Assert.ThrowsExactlyAsync<ApiUnavailableException>(() =>
                    new KaptionApiClient(server.BaseUrl).DownloadFileAsync("jwt", Meta(), dest, null, CancellationToken.None));

                StringAssert.Contains(ex.Message, "connection");
                Assert.AreEqual(KaptionApiClient.DownloadAttempts, server.Requests.Count, "every try, then it gives up");
                Assert.IsFalse(File.Exists(dest));
                Assert.IsTrue(Directory.GetFiles(Path.GetDirectoryName(dest), Path.GetFileName(dest) + "*.part").Any(),
                    "the bytes so far stay for the next sync to resume");
            }
            finally { Clean(dest); }
        }

        [TestMethod]
        public async Task ARefusedSession_IsReported_EvenWhenTheCallerGivesUpBeforeTheExplanationArrives()
        {
            using var gaveUp = new CancellationTokenSource();
            var silent = new TaskCompletionSource();
            using var server = new ScriptedServer(async (_, s) =>
            {
                await Send(s, 401, "{"u8.ToArray(), declared: 500);
                gaveUp.CancelAfter(200);
                await silent.Task;
            });
            string dest = TempDest();
            try
            {
                await Assert.ThrowsAsync<UnauthorizedException>(() =>
                    new KaptionApiClient(server.BaseUrl).DownloadFileAsync("jwt", Meta(), dest, null, gaveUp.Token).WaitAsync(TimeSpan.FromSeconds(20)));
            }
            finally
            {
                silent.SetResult();
                Clean(dest);
            }
        }

        [TestMethod]
        public async Task AWholePartFromAnEarlierRun_IsCheckedAndInstalledWithoutAnyRequest()
        {
            // The app stopped after the last byte, before the hash: no download again.
            using var server = new ScriptedServer((_, s) => Send(s, 500, Array.Empty<byte>(), declared: 0));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            string dest = TempDest();
            string sha = Convert.ToHexStringLower(SHA256.HashData(Payload));
            File.WriteAllBytes(dest + "." + sha[..12] + ".part", Payload);
            try
            {
                await new KaptionApiClient(server.BaseUrl).DownloadFileAsync("jwt", Meta(), dest, null, deadline.Token);
                CollectionAssert.AreEqual(Payload, File.ReadAllBytes(dest));
                Assert.AreEqual(0, server.Requests.Count);
            }
            finally { Clean(dest); }
        }

        [TestMethod]
        public async Task AWrongWholePart_IsFetchedAgainInTheSameSync()
        {
            using var server = new ScriptedServer((head, s) => head.Contains("Range:", StringComparison.OrdinalIgnoreCase)
                ? Send(s, 400, Array.Empty<byte>(), declared: 0)
                : Send(s, 200, Payload, declared: Size));
            string dest = TempDest();
            string sha = Convert.ToHexStringLower(SHA256.HashData(Payload));
            File.WriteAllBytes(dest + "." + sha[..12] + ".part", new byte[Size]);   // right length, wrong bytes
            try
            {
                await new KaptionApiClient(server.BaseUrl).DownloadFileAsync("jwt", Meta(), dest, null, CancellationToken.None);
                CollectionAssert.AreEqual(Payload, File.ReadAllBytes(dest));
            }
            finally { Clean(dest); }
        }

        [TestMethod]
        public async Task AMalformedListedChecksum_IsRefusedBeforeAnyDownload()
        {
            using var server = new ScriptedServer((_, s) => Send(s, 200, Payload, declared: Size));
            var meta = JsonSerializer.Deserialize<FileMetadata>(
                $"{{\"id\":\"rel_test\",\"file_size\":{Size},\"file_sha256\":\"{new string('a', 63)}\"}}");
            string dest = TempDest();
            try
            {
                await Assert.ThrowsExactlyAsync<ApiException>(() =>
                    new KaptionApiClient(server.BaseUrl).DownloadFileAsync("jwt", meta, dest, null, CancellationToken.None));
                Assert.AreEqual(0, server.Requests.Count);
                Assert.IsFalse(File.Exists(dest));
            }
            finally { Clean(dest); }
        }

        private static string TempDest() => Path.Combine(Path.GetTempPath(), $"kaption-dl-{Guid.NewGuid():N}.gisub.plain");

        private static void Clean(string dest)
        {
            File.Delete(dest);
            foreach (var p in Directory.GetFiles(Path.GetDirectoryName(dest), Path.GetFileName(dest) + "*")) File.Delete(p);
        }

        private static async Task Send(Stream s, int status, byte[] body, int declared, string range = null)
        {
            string head = $"HTTP/1.1 {status} X\r\nContent-Type: application/octet-stream\r\nContent-Length: {declared}\r\n" +
                          (range != null ? $"Content-Range: {range}\r\n" : "") + "Accept-Ranges: bytes\r\nConnection: close\r\n\r\n";
            await s.WriteAsync(Encoding.ASCII.GetBytes(head));
            await s.WriteAsync(body);
            await s.FlushAsync();
        }

        private sealed class ScriptedServer : IDisposable
        {
            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly List<string> _requests = new();

            public ScriptedServer(params Func<string, Stream, Task>[] scripts)
            {
                _listener.Start();
                BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
                _ = Task.Run(async () =>
                {
                    foreach (var script in scripts)
                    {
                        try
                        {
                            using var client = await _listener.AcceptTcpClientAsync();
                            var stream = client.GetStream();
                            var request = new StringBuilder();
                            var buffer = new byte[4096];
                            while (!request.ToString().Contains("\r\n\r\n"))
                            {
                                int read = await stream.ReadAsync(buffer);
                                if (read == 0) break;
                                request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                            }
                            lock (_requests) _requests.Add(request.ToString());
                            await script(request.ToString(), stream);
                        }
                        catch (Exception) { return; }
                    }
                });
            }

            public string BaseUrl { get; }

            public IReadOnlyList<string> Requests { get { lock (_requests) return _requests.ToList(); } }

            public void Dispose() => _listener.Stop();
        }
    }
}
