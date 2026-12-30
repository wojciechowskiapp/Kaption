using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using GI_Subtitles.Views;
using GI_Subtitles.Views.Shell;

namespace GI_Subtitles.Views
{
    internal static class AppRestartPrompt
    {
        private static string L(string key, string fallback)
            => System.Windows.Application.Current?.TryFindResource(key) as string ?? fallback;

        // A confirmed restart shuts down this process even if the new one fails to launch.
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

        // Defer dialogs until Kaption regains focus.
        // While playing, show the Start card and at most one tray notice.
        internal static RestartRouter Router { get; set; } = new(KaptionWindowInFront, ShowDialog, Restart);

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
                // A failed dialog gives no answer.
                // Keep the request pending without running deferral callbacks.
                TryLog($"AppRestartPrompt: Confirm threw — skipping: {ex.Message}");
                throw;
            }
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        // End-to-end windows never activate, so treat them as foreground.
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

        public static void Restart()
        {
            App.StopAnsweringOtherStarts();
            Relaunch(Services.Startup.StartupArguments.Restarted);

            try
            {
                System.Windows.Application.Current?.Shutdown();
            }
            catch (Exception ex)
            {
                TryLog($"AppRestartPrompt: Shutdown failed: {ex.Message}");
                Environment.Exit(0);
            }
        }

        internal static bool Relaunch(string arguments)
        {
            try
            {
                string exePath = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exePath)) return false;
                Process.Start(new ProcessStartInfo(exePath)
                {
                    UseShellExecute = true,
                    Arguments = arguments,
                    WorkingDirectory = System.IO.Path.GetDirectoryName(exePath),
                });
                return true;
            }
            catch (Exception ex)
            {
                TryLog($"AppRestartPrompt: relaunch failed: {ex.Message}");
                return false;
            }
        }

        private static void TryLog(string message)
        {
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
