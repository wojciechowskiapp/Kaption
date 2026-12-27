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
    /// One-shot loopback HTTP listener used by the desktop OAuth flow.
    ///
    /// Lifecycle:
    ///   1. <see cref="BuildActivationUrl(string, string)"/> picks a free ephemeral
    ///      port on 127.0.0.1, generates a cryptographic state nonce, and returns
    ///      the URL the user should open in their browser.
    ///   2. <see cref="WaitForTokenAsync"/> starts the listener and blocks (async)
    ///      until the browser posts back to /callback with a token, or the timeout
    ///      elapses, or the caller cancels.
    ///   3. The instance is disposable — calling Dispose stops the listener and
    ///      releases the bound port.
    ///
    /// Security:
    ///   * The listener binds to 127.0.0.1 only, never to 0.0.0.0. No LAN exposure.
    ///   * A 256-bit random state nonce is generated and checked on the callback —
    ///     prevents a malicious local process from impersonating the OAuth return.
    ///   * Non-matching paths, methods, and state values get a 404/400 and do NOT
    ///     complete the wait — so a drive-by browser probe can't spoof a token, nor
    ///     end the sign-in with an error: the state is checked before anything else.
    ///   * Nothing from the address reaches the page or the log (<see cref="SignInPage"/>).
    ///   * Localhost HttpListener prefixes do NOT require administrator on Windows.
    ///
    /// Why not use IAsyncResult/GetContextAsync's full surface? Because we want
    /// strict control over which request completes the wait (correct path, correct
    /// state); everything else is rejected and the listener keeps waiting.
    /// </summary>
    public sealed class LoopbackAuthListener : IDisposable
    {
        private const string CallbackPath = "/callback";

        private readonly int _port;
        private readonly string _state;
        private readonly HttpListener _listener;
        // Built with the listener, on the caller's (UI) thread: the requests arrive on others.
        private readonly string _donePage = SignInPage.Done();
        private readonly string _failedPage = SignInPage.Failed();
        private bool _disposed;
        private int _wrongCalls;

        /// <summary>How long a caller may take to read its answer. The refused are answered beside the loop, so none holds up the browser's call.</summary>
        private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(5);

        /// <summary>Port the listener is (or will be) bound to. Read-only after construction.</summary>
        public int Port => _port;

        /// <summary>The random state nonce that must appear in the browser callback.</summary>
        public string State => _state;

        /// <summary>
        /// Construct the listener. Reserves a free ephemeral port on 127.0.0.1
        /// but does NOT yet start receiving requests — call
        /// <see cref="WaitForTokenAsync"/> for that.
        /// </summary>
        public LoopbackAuthListener()
        {
            _state = GenerateStateNonce();
            _port = PickFreeLoopbackPort();

            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
        }

        /// <summary>
        /// Build the activation URL the user should open in their browser.
        /// Points at the Kaption web activate page, which handles provider
        /// selection and the OAuth dance, then redirects back to our loopback.
        /// </summary>
        /// <param name="appUrl">Base URL of the Kaption web frontend (e.g. https://kaption.one).</param>
        /// <param name="deviceName">Human-readable device identifier (hostname).</param>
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
        /// Start the listener and wait for a successful callback. Returns the
        /// received token (the <c>device_activation_jwt</c> the Worker minted
        /// for this activation).
        ///
        /// Throws:
        ///   * <see cref="TimeoutException"/> — no request arrived within <paramref name="timeout"/>.
        ///   * <see cref="OperationCanceledException"/> — external cancellation.
        ///   * <see cref="LoopbackAuthException"/> — the callback carried this sign-in's state
        ///     but an error or no token. A wrong state never throws, it keeps waiting.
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

                // Loop: accept requests, reject non-matching ones with 404/400,
                // only return once we see the right path + right state.
                while (true)
                {
                    HttpListenerContext ctx;
                    try
                    {
                        // Inside the try: a limit that runs out while a call is answered is "took too long" as well.
                        timeoutCts.Token.ThrowIfCancellationRequested();
                        ctx = await GetContextWithCancellationAsync(timeoutCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Distinguish timeout from external cancellation.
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
                        // Otherwise keep looping — we wrote a response already inside HandleRequest.
                    }
                    catch (LoopbackAuthException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // Never crash the listener on a malformed request — log and continue.
                        Logger.Log.Warn($"Loopback listener ignored a malformed request: {ex.Message}");
                    }
                }
            }
        }

        // ───────────────────────────────────────────────────────────────────
        //  Request handling
        // ───────────────────────────────────────────────────────────────────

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
                // Unrelated request (favicon probe, etc.) — 404 and keep waiting.
                _ = WriteTextResponseAsync(resp, 404, "Not found.");
                return HandleResult.Continue();
            }

            var query = ParseQueryString(req.Url?.Query ?? string.Empty);
            string receivedState = query["state"];
            string token = query["token"];
            string error = query["error"];

            if (!string.Equals(receivedState, _state, StringComparison.Ordinal))
            {
                // State mismatch — could be CSRF / stale callback. Reject and keep listening
                // in case the right callback arrives shortly after (unlikely but harmless).
                _ = WriteHtmlResponseAsync(resp, 400, _failedPage);
                // The first at once, the rest as a count: a page calling in a loop would roll the whole log over.
                if (++_wrongCalls == 1) Logger.Log.Warn("Loopback listener rejected callback with state mismatch.");
                return HandleResult.Continue();
            }

            // Our server sends its failures to the site's login page, so one general page is enough here.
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

        // ───────────────────────────────────────────────────────────────────
        //  HTTP I/O
        // ───────────────────────────────────────────────────────────────────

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

        // Replacement for HttpUtility.ParseQueryString — the System.Web dependency
        // was dropped in the net48 → net8 migration to avoid a NuGet-shim package.
        // Handles `?a=1&b=2&c=` and URL-decoding via System.Net.WebUtility.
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

        // ───────────────────────────────────────────────────────────────────
        //  Infrastructure
        // ───────────────────────────────────────────────────────────────────

        /// <summary>
        /// Wrap <see cref="HttpListener.GetContextAsync"/> so it actually respects
        /// cancellation. The built-in method ignores tokens; we close the listener
        /// on cancel which makes GetContextAsync throw, and we convert that into
        /// <see cref="OperationCanceledException"/>.
        /// </summary>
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
            // Bind a TcpListener to port 0, let the OS pick, read the port, release.
            // There's a tiny race window between release and HttpListener.Start() but
            // on a loopback ephemeral port it is effectively impossible for another
            // local process to grab that specific port in the gap.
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
            // 32 bytes = 256 bits of entropy, rendered as 64 hex chars.
            // Net8: RandomNumberGenerator.Fill replaces the obsolete
            // RNGCryptoServiceProvider (SYSLIB0023). Convert.ToHexString is
            // net5+, zero-alloc vs the manual StringBuilder loop.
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

    /// <summary>
    /// Thrown when the loopback flow fails in a way the user can understand
    /// (provider error, state mismatch with no recovery, etc.).
    /// </summary>
    public sealed class LoopbackAuthException : Exception
    {
        public LoopbackAuthException(string message) : base(message) { }
        public LoopbackAuthException(string message, Exception inner) : base(message, inner) { }
    }
}
