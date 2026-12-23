using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Security;

namespace GI_Subtitles.Services.Study;

/// <summary>
/// Hands a long link to the browser. Windows may cut an address after about 2,000 characters, so the browser gets a
/// short one on 127.0.0.1, and the page there moves on to the real one. This PC only, a 256-bit code, one visit, a
/// minute at most, nothing on disk.
/// </summary>
internal static class StudyHandoff
{
    private static readonly TimeSpan Life = TimeSpan.FromSeconds(60);

    /// <summary>The short address to open, or null when no local port could be opened.</summary>
    internal static string Serve(string link, TimeSpan? life = null)
    {
        var listener = new HttpListener();
        try
        {
            string origin = $"http://127.0.0.1:{LoopbackAuthListener.PickFreeLoopbackPort()}/";
            string code = LoopbackAuthListener.GenerateStateNonce();
            listener.Prefixes.Add(origin);
            listener.Start();
            _ = AnswerAsync(listener, "/" + code, link, life ?? Life);
            return origin + code;
        }
        catch (Exception ex) when (ex is HttpListenerException or SocketException)
        {
            listener.Close();
            Logger.Log.Warn($"Lesson: no local page for the browser ({ex.GetType().Name}), sending a short link.");
            return null;
        }
    }

    private static async Task AnswerAsync(HttpListener listener, string path, string link, TimeSpan life)
    {
        // The serializer escapes everything that could end the script.
        byte[] page = Encoding.UTF8.GetBytes(
            $"<!doctype html><meta charset=\"utf-8\"><title>Kaption</title><script>location.replace({JsonSerializer.Serialize(link)})</script>");
        using var timer = new CancellationTokenSource(life);
        using var close = timer.Token.Register(listener.Close);
        while (true)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; } // closed
            try
            {
                var response = context.Response;
                response.Headers["Cache-Control"] = "no-store";
                response.Headers["Referrer-Policy"] = "no-referrer";
                // After the one visit the lines are gone; the port only says 404 until its minute is over.
                byte[] body = page != null && context.Request.HttpMethod == "GET" && context.Request.RawUrl == path ? page : null;
                if (body == null)
                {
                    response.StatusCode = (int)HttpStatusCode.NotFound;
                    response.Close();
                    continue;
                }
                page = null;
                response.ContentType = "text/html; charset=utf-8";
                response.ContentLength64 = body.Length;
                await response.OutputStream.WriteAsync(body).ConfigureAwait(false);
                response.Close();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { } // the browser went away
        }
    }
}
