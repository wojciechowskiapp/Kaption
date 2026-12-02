// ─────────────────────────────────────────────────────────────────────────────
//  AppRestartPrompt.cs
//  ---------------------------------------------------------------------------
//  One reusable "restart Kaption to apply this change" prompt. Wraps
//  ModernDialog.Confirm with the actual process-relaunch sequence so every
//  caller — language switch, game switch, translation-pack update, any
//  future restart trigger — shares the same UX, the same logging, and the
//  same fallback behaviour when the relaunch call itself fails.
//
//  Usage:
//    AppRestartPrompt.PromptAndRestart(
//        owner: this,
//        title: "Translations updated",
//        body:  "Kaption pulled new translation data — restart to apply it.");
//
//  Optional arguments:
//    - details:              extra context shown under the body
//    - restartButtonText:    override "Restart" default
//    - laterButtonText:      override "Later" default
//    - severity:             Info (default) / Question / Warn as appropriate
//    - onDeferred:           callback if the user chose "Later" — lets
//                            callers set a "restart pending" flag
//
//  Return: true if the user accepted the restart (note: by the time this
//  returns, the new process has been launched and Application.Shutdown was
//  called, so callers should treat true as "this method is about to end the
//  process" and not do work after).
//
//  Routing (Views/Shell/RestartRouting.cs): the dialog opens only while one of
//  Kaption's windows is in front. Raised from anywhere else (a download that
//  finished after the player went back to the game) it opens nothing: the Start
//  card shows "restart to apply", one tray notice may follow through NoticeGate,
//  and the dialog opens once when a Kaption window is in front again. A new pack
//  does not need this at all: it reloads in the running process
//  (SettingsWindow.ReloadTranslationAsync).
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using GI_Subtitles.Views;
using GI_Subtitles.Views.Shell;

namespace GI_Subtitles.Views
{
    internal static class AppRestartPrompt
    {
        /// <summary>
        /// Localisation lookup helper — same pattern as ModernDialog.L so the
        /// helper falls back to English when a key is missing at runtime.
        /// </summary>
        private static string L(string key, string fallback)
            => System.Windows.Application.Current?.TryFindResource(key) as string ?? fallback;

        /// <summary>
        /// Show a "Restart now / Later" confirm. On "Restart now" try to
        /// launch a new instance and call Application.Shutdown. On failure
        /// to relaunch we still shut down — the user asked us to restart;
        /// exiting without relaunch is less surprising than staying open
        /// after clicking Restart.
        /// </summary>
        /// <returns>True when the user chose to restart (process is about to
        /// exit). False if they chose "Later" or dismissed the dialog.</returns>
        public static bool PromptAndRestart(
            Window owner,
            string title,
            string body,
            string details = null,
            string restartButtonText = null,
            string laterButtonText = null,
            DialogSeverity severity = DialogSeverity.Info,
            Action onDeferred = null,
            Func<bool> stillApplies = null,
            string tag = null)
        {
            return Router.Request(new RestartRequest
            {
                Title = title ?? L("Restart_Prompt_Title", "Restart to apply"),
                Body = body ?? L("Restart_Prompt_Body", "Kaption needs to restart to apply this change."),
                Details = details,
                RestartText = restartButtonText ?? L("Restart_Prompt_Primary", "Restart now"),
                LaterText = laterButtonText ?? L("Restart_Prompt_Secondary", "Later"),
                Severity = severity,
                OnDeferred = onDeferred,
                StillApplies = stillApplies,
                Tag = tag,
                Owner = owner,
            });
        }

        /// <summary>
        /// The one place restart prompts are routed (see <see cref="RestartRouter"/>): a dialog only while a Kaption
        /// window is in front, else the Start card and at most one tray notice.
        /// </summary>
        internal static RestartRouter Router { get; set; } = new(KaptionWindowInFront, ShowDialog, Restart);   // set only by tests

        private static bool ShowDialog(RestartRequest request)
        {
            try
            {
                return ModernDialog.Confirm(
                    owner: request.Owner,
                    title: request.Title,
                    body: request.Body,
                    details: request.Details,
                    primaryText: request.RestartText,
                    secondaryText: request.LaterText,
                    severity: request.Severity);
            }
            catch (Exception ex)
            {
                // ModernDialog itself threw: no answer was given. The router keeps the request on the Start card and
                // does not run "Later"'s side effects.
                TryLog($"AppRestartPrompt: Confirm threw — skipping: {ex.Message}");
                throw;
            }
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        /// <summary>
        /// True when the window in front is one of ours. The end-to-end mode opens windows without activating them, so
        /// there Kaption counts as in front.
        /// </summary>
        private static bool KaptionWindowInFront()
        {
            if (Common.E2EMode.IsActive) return true;
            try
            {
                IntPtr front = GetForegroundWindow();
                if (front == IntPtr.Zero) return false;
                GetWindowThreadProcessId(front, out uint pid);
                return pid == (uint)Environment.ProcessId;
            }
            catch (Exception ex)
            {
                // Unknown counts as "not ours": never open a modal dialog on a guess.
                TryLog($"AppRestartPrompt: could not read the window in front: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Relaunch Kaption and exit the current process. Does NOT prompt —
        /// use when the caller has already decided to restart (e.g., auto-
        /// update flow that pre-confirmed).
        /// </summary>
        public static void Restart()
        {
            try
            {
                string exePath = ResolveExePath();
                if (!string.IsNullOrEmpty(exePath))
                {
                    var psi = new ProcessStartInfo(exePath)
                    {
                        UseShellExecute = true,
                        WorkingDirectory = System.IO.Path.GetDirectoryName(exePath),
                    };
                    Process.Start(psi);
                }
            }
            catch (Exception ex)
            {
                TryLog($"AppRestartPrompt: relaunch failed: {ex.Message}");
            }

            try
            {
                System.Windows.Application.Current?.Shutdown();
            }
            catch (Exception ex)
            {
                TryLog($"AppRestartPrompt: Shutdown failed: {ex.Message}");
                // Last-resort if Application.Current is already gone.
                Environment.Exit(0);
            }
        }

        /// <summary>
        /// Prefer MainModule.FileName (the full exe path including extension)
        /// over Assembly.Location (which under single-file publish may point
        /// at a bundled .dll that Windows refuses to ShellExecute). Falls
        /// back to the assembly location when MainModule is unavailable.
        /// </summary>
        private static string ResolveExePath()
        {
            try
            {
                var mainModule = Process.GetCurrentProcess().MainModule;
                if (mainModule != null && !string.IsNullOrEmpty(mainModule.FileName))
                    return mainModule.FileName;
            }
            catch { /* some sandboxed hosts throw on MainModule — fall through */ }

            try
            {
                return Assembly.GetEntryAssembly()?.Location ?? Assembly.GetExecutingAssembly().Location;
            }
            catch
            {
                return null;
            }
        }

        private static void TryLog(string message)
        {
            // Reach into MainWindow's log4net instance without adding a new
            // project reference — the logger is a well-known static.
            try
            {
                var logger = log4net.LogManager.GetLogger("LogFileAppender");
                logger?.Warn(message);
            }
            catch
            {
                // Logging must never take down the restart path.
            }
        }
    }
}
