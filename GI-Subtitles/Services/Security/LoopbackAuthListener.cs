using System;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Common;

namespace GI_Subtitles.Services.Security
{
    /// <summary>
    /// Bind only to loopback to avoid LAN access and administrator rights. Never echo callback data to a page or log.
    /// Only a matching path, method and random state can end the wait, so unrelated probes cannot interrupt sign-in.
    /// </summary>
    public sealed class LoopbackAuthListener : IDisposable
    {
        private const string CallbackPath = "/callback";

        private readonly int _port;
        private readonly string _state;
        private readonly HttpListener _listener;
        // Prepare on the UI thread because callbacks arrive on other threads.
        private readonly string _donePage = SignInPage.Done();
        private readonly string _failedPage = SignInPage.Failed();
        private bool _disposed;
        private int _wrongCalls;

        // Answer rejected requests separately so a slow reader cannot block the browser.
        private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(5);

        public int Port => _port;

        public string State => _state;

        public LoopbackAuthListener()
        {
            _state = GenerateStateNonce();
            _port = PickFreeLoopbackPort();

            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
        }

        /// <summary>The web app handles OAuth and redirects to this listener.</summary>
        public string BuildActivationUrl(string appUrl, string deviceName)
        {
            if (string.IsNullOrWhiteSpace(appUrl))
                throw new ArgumentException("appUrl required", nameof(appUrl));

            string baseUrl = appUrl.TrimEnd('/');
            string encodedState = Uri.EscapeDataString(_state);
            string encodedDevice = Uri.EscapeDataString(deviceName ?? "unknown-device");
            string encodedPort = _port.ToString(CultureInfo.InvariantCulture);
            return $"{baseUrl}/activate?state={encodedState}&port={encodedPort}&device={encodedDevice}";
        }

        /// <summary>
        /// Only an error or missing token carrying this sign-in's state can fail the flow.
        /// </summary>
        public async Task<string> WaitForTokenAsync(TimeSpan timeout, CancellationToken ct)
        {
            ThrowIfDisposed();

            try
            {
                _listener.Start();
            }
            catch (HttpListenerException ex)
            {
                throw new LoopbackAuthException(
                    "Could not start the local sign-in listener. Is another instance of Kaption running?", ex);
            }

            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                if (timeout > TimeSpan.Zero && timeout < TimeSpan.MaxValue)
                    timeoutCts.CancelAfter(timeout);

                while (true)
                {
                    HttpListenerContext ctx;
                    try
                    {
                        // Include response time in the sign-in deadline.
                        timeoutCts.Token.ThrowIfCancellationRequested();
                        ctx = await GetContextWithCancellationAsync(timeoutCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        if (ct.IsCancellationRequested)
                            throw;
                        throw new TimeoutException(
                            "The sign-in took too long. Please try again and complete sign-in within a few minutes.");
                    }

                    try
                    {
                        var result = await HandleRequestAsync(ctx).ConfigureAwait(false);
                        if (result.IsComplete)
                        {
                            if (result.IsError)
                                throw new LoopbackAuthException(result.ErrorMessage);
                            return result.Token;
                        }
                    }
                    catch (LoopbackAuthException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // Malformed requests must not stop the listener.
                        Logger.Log.Warn($"Loopback listener ignored a malformed request: {ex.Message}");
                    }
                }
            }
        }

        private readonly struct HandleResult
        {
            public bool IsComplete { get; }
            public bool IsError { get; }
            public string Token { get; }
            public string ErrorMessage { get; }

            private HandleResult(bool complete, bool error, string token, string message)
            {
                IsComplete = complete;
                IsError = error;
                Token = token;
                ErrorMessage = message;
            }

            public static HandleResult Continue() => new HandleResult(false, false, null, null);
            public static HandleResult Success(string token) => new HandleResult(true, false, token, null);
            public static HandleResult Error(string message) => new HandleResult(true, true, null, message);
        }

        private async Task<HandleResult> HandleRequestAsync(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var resp = ctx.Response;

            if (!string.Equals(req.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
            {
                _ = WriteTextResponseAsync(resp, 405, "Method not allowed.");
                return HandleResult.Continue();
            }

            string path = req.Url?.AbsolutePath ?? "/";
            if (!string.Equals(path, CallbackPath, StringComparison.OrdinalIgnoreCase))
            {
                _ = WriteTextResponseAsync(resp, 404, "Not found.");
                return HandleResult.Continue();
            }

            var query = ParseQueryString(req.Url?.Query ?? string.Empty);
            string receivedState = query["state"];
            string token = query["token"];
            string error = query["error"];

            if (!string.Equals(receivedState, _state, StringComparison.Ordinal))
            {
                // A stale or forged callback must leave the valid sign-in pending.
                _ = WriteHtmlResponseAsync(resp, 400, _failedPage);
                // Aggregate repeats so a looping page cannot roll over the log.
                if (++_wrongCalls == 1) Logger.Log.Warn("Loopback listener rejected callback with state mismatch.");
                return HandleResult.Continue();
            }

            // The login site already displays server errors.
            if (!string.IsNullOrEmpty(error))
            {
                await WriteHtmlResponseAsync(resp, 400, _failedPage).ConfigureAwait(false);
                return HandleResult.Error("Activation callback reported an error.");
            }

            if (string.IsNullOrEmpty(token))
            {
                await WriteHtmlResponseAsync(resp, 400, _failedPage).ConfigureAwait(false);
                return HandleResult.Error("Activation callback did not include a token.");
            }

            await WriteHtmlResponseAsync(resp, 200, _donePage).ConfigureAwait(false);
            return HandleResult.Success(token);
        }

        private static Task WriteTextResponseAsync(HttpListenerResponse resp, int statusCode, string body) =>
            WriteResponseAsync(resp, statusCode, "text/plain; charset=utf-8", body);

        private static Task WriteHtmlResponseAsync(HttpListenerResponse resp, int statusCode, string html)
        {
            resp.Headers["Content-Security-Policy"] = SignInPage.ContentSecurityPolicy;
            resp.Headers["Cache-Control"] = "no-store"; // the address carries the token
            resp.Headers["Referrer-Policy"] = "no-referrer";
            return WriteResponseAsync(resp, statusCode, "text/html; charset=utf-8", html);
        }

        private static async Task WriteResponseAsync(HttpListenerResponse resp, int statusCode, string contentType, string body)
        {
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(body);
                resp.StatusCode = statusCode;
                resp.ContentType = contentType;
                resp.Headers["X-Content-Type-Options"] = "nosniff";
                resp.ContentLength64 = bytes.Length;
                await resp.OutputStream.WriteAsync(bytes).AsTask().WaitAsync(AnswerLimit).ConfigureAwait(false);
                resp.Close();
            }
            catch (Exception ex)
            {
                if (statusCode == 200) Logger.Log.Warn($"Could not write the sign-in's last page: {ex.Message}");
                try { resp.Abort(); } catch { /* already gone */ }
            }
        }

        private static NameValueCollection ParseQueryString(string query)
        {
            var result = new NameValueCollection();
            if (string.IsNullOrEmpty(query)) return result;
            if (query.Length > 0 && query[0] == '?') query = query.Substring(1);
            foreach (string pair in query.Split('&'))
            {
                if (pair.Length == 0) continue;
                int eq = pair.IndexOf('=');
                string key, value;
                if (eq < 0)
                {
                    key = WebUtility.UrlDecode(pair);
                    value = string.Empty;
                }
                else
                {
                    key = WebUtility.UrlDecode(pair.Substring(0, eq));
                    value = WebUtility.UrlDecode(pair.Substring(eq + 1));
                }
                result.Add(key, value);
            }
            return result;
        }

        // GetContextAsync ignores cancellation tokens.
        // Closing the listener interrupts the wait.
        private async Task<HttpListenerContext> GetContextWithCancellationAsync(CancellationToken ct)
        {
            var getContext = _listener.GetContextAsync();
            using (ct.Register(() => { try { _listener.Stop(); } catch { /* may already be stopped */ } }))
            {
                try
                {
                    return await getContext.ConfigureAwait(false);
                }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }
                catch (HttpListenerException) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }
            }
        }

        internal static int PickFreeLoopbackPort()
        {
            // The ephemeral port is briefly unreserved between
            // releasing the probe and starting HttpListener.
            var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            try
            {
                return ((IPEndPoint)tcp.LocalEndpoint).Port;
            }
            finally
            {
                tcp.Stop();
            }
        }

        internal static string GenerateStateNonce()
        {
            // Encode 256 random bits as 64 hex characters.
            Span<byte> buf = stackalloc byte[32];
            RandomNumberGenerator.Fill(buf);
            return Convert.ToHexString(buf).ToLowerInvariant();
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(LoopbackAuthListener));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_wrongCalls > 1) Logger.Log.Warn($"Loopback listener refused {_wrongCalls} calls with a wrong state during this sign-in.");
            try
            {
                if (_listener.IsListening)
                    _listener.Stop();
                _listener.Close();
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"LoopbackAuthListener dispose: {ex.Message}");
            }
        }
    }

    public sealed class LoopbackAuthException : Exception
    {
        public LoopbackAuthException(string message) : base(message) { }
        public LoopbackAuthException(string message, Exception inner) : base(message, inner) { }
    }
}
