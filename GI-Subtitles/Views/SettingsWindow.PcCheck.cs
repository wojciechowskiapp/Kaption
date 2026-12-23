using System;
using System.Windows;
using System.Windows.Threading;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Diagnostics;
using GI_Subtitles.Services.OCR;
using GI_Subtitles.Services.Observability;
using GI_Subtitles.Views.Shell;
using Logger = GI_Subtitles.Common.Logger;

namespace GI_Subtitles.Views
{
    /// <summary>
    /// The PC check's line on Start (Services/Diagnostics/PcCheck.cs decides, MainWindow sends the tray notice) and the
    /// privacy question, asked once from this window when it is in front and subtitles are not running.
    /// </summary>
    public partial class SettingsWindow
    {
        private PcVerdict? _pcVerdict;
        private bool _privacyQuestionOpen;

        private void InitializePcCheck()
        {
            PcCheck.Default.Changed += OnPcCheckChanged;
            UiLanguage.Changed += OnPcCheckLanguageChanged;
            Closed += (_, __) =>
            {
                PcCheck.Default.Changed -= OnPcCheckChanged;
                UiLanguage.Changed -= OnPcCheckLanguageChanged;
            };
            Activated += OnActivatedOwedPrivacyQuestion;
            RefreshPcCheckLine();
        }

        // Raised on the read path's or the start-up task's thread.
        private void OnPcCheckChanged()
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(RefreshPcCheckLine));
        }

        // The line's words are set in code, so a language switch sets them again.
        private void OnPcCheckLanguageChanged(object sender, EventArgs e) => OnPcCheckChanged();

        /// <summary>Where the reader runs and what the player can switch, so the advice is true for this PC.</summary>
        internal PcReaderState CurrentReaderState() => new(
            OnGpu: engine?.IsUsingGpu == true,
            UsableGpu: PcSnapshot.Current?.HasUsableGpu == true,
            GpuSwitchedOff: !Config.Get("UseGpuOcr", true),
            GpuQuarantined: OcrGpuQuarantine.IsActive(Config.Get(OcrGpuQuarantine.FlagKey, false),
                Config.Get<string>(OcrGpuQuarantine.VersionKey, null), OcrGpuQuarantine.CurrentAppVersion));

        private void RefreshPcCheckLine()
        {
            if (PcCheckCard == null) return;
            _pcVerdict = PcCheck.Default.StartVerdict(PcSnapshot.Current);
            ApplyPcCheckLineTo(FindName, _pcVerdict, CurrentReaderState(), L);
        }

        /// <summary>Fills and shows the line, or hides it for null (the render tests call this).</summary>
        internal static void ApplyPcCheckLineTo(Func<string, object> find, PcVerdict? verdict, PcReaderState state, Func<string, string, string> L)
        {
            if (!(find("PcCheckCard") is UIElement card)) return;
            var (key, fallback) = verdict is { } v ? PcAdvice.LineFor(v.Reason, state) : (null, null);
            if (key == null)
            {
                card.Visibility = Visibility.Collapsed;
                return;
            }
            if (find("PcCheckLine") is System.Windows.Controls.TextBlock line) line.Text = L(key, fallback);
            card.Visibility = Visibility.Visible;
        }

        private void PcCheckDismiss_Click(object sender, RoutedEventArgs e)
        {
            if (_pcVerdict is { } v) PcCheck.Default.Dismiss(v.Reason);
        }

        /// <summary>
        /// The privacy question is owed: ask it once this window is in front, never in the end-to-end mode, never while
        /// a game or subtitles run. Not inside the activation: the question is modal.
        /// </summary>
        private void OnActivatedOwedPrivacyQuestion(object sender, EventArgs e) => AskOwedPrivacyQuestion();

        /// <summary>Also called by the game watcher when its probe finds no game, as no new activation may come.</summary>
        internal void AskOwedPrivacyQuestion()
        {
            if (Common.E2EMode.IsActive || _privacyQuestionOpen || !CrashConsent.Default.QuestionOwed) return;
            Dispatcher.BeginInvoke(new Action(AskPrivacyQuestion), DispatcherPriority.Background);
        }

        private void AskPrivacyQuestion()
        {
            // Unknown counts as running: the first probe lands about 1.5 s after start and asks again.
            bool gameMayRun = IsGameRunning != null && IsGameRunning() != false;
            if (_privacyQuestionOpen || !IsActive || !IsVisible || gameMayRun || IsOcrRunning?.Invoke() == true
                || !CrashConsent.Default.QuestionOwed) return;
            _privacyQuestionOpen = true;
            try
            {
                Logger.Log.Info("Privacy question: asking (crash reports, consent text v" + CrashConsent.CurrentTextVersion + ").");
                new PrivacyQuestionWindow(CrashConsent.Default) { Owner = this }.ShowDialog();
                SyncCrashCheckBox();
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Privacy question failed: {ex.Message}");
            }
            finally
            {
                _privacyQuestionOpen = false;
            }
        }
    }
}
