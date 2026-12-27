using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GI_Test
{
    /// <summary>Answers every request on a loopback port with what the test says, and records the paths.</summary>
    internal sealed class StubApi : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<string> _paths = new();
        private readonly List<string> _bodies = new();

        public StubApi(int status, string body) : this(_ => (status, Encoding.UTF8.GetBytes(body))) { }

        public StubApi(Func<string, (int Status, byte[] Body)> answer)
        {
            _listener.Start();
            BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _ = Task.Run(() => ServeAsync(answer));
        }

        public string BaseUrl { get; }

        public IReadOnlyList<string> Paths { get { lock (_paths) return _paths.ToList(); } }

        /// <summary>What each request carried, in order.</summary>
        public IReadOnlyList<string> Bodies { get { lock (_paths) return _bodies.ToList(); } }

        private async Task ServeAsync(Func<string, (int Status, byte[] Body)> answer)
        {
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
                        string received = request.ToString();
                        int bodyAt = received.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4;
                        var length = System.Text.RegularExpressions.Regex.Match(received, @"(?i)\r\nContent-Length: *(\d+)");
                        int whole = length.Success ? bodyAt + int.Parse(length.Groups[1].Value) : bodyAt;
                        while (request.Length < whole) // bodies here are plain ASCII
                        {
                            int read = await stream.ReadAsync(buffer, _stop.Token);
                            if (read == 0) break;
                            request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                        }
                        string[] line = received.Split("\r\n")[0].Split(' ');
                        if (line.Length > 1)
                            lock (_paths)
                            {
                                _paths.Add(line[1]);
                                _bodies.Add(request.ToString(bodyAt, request.Length - bodyAt));
                            }
                        var (status, payload) = answer(line.Length > 1 ? line[1] : "");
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
