using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Update;

namespace GI_Subtitles.Views
{
    /// <summary>
    /// "Updating Kaption…" at the start, before any other window (the start's update step, App.OnStartup). Runs the
    /// download it is given with a progress bar; "Skip" shows after <see cref="StartupUpdateOptions.SkipAfter"/> and
    /// cancels the download (<see cref="StartupUpdateWindowLogic.RunAsync"/> waits for it within a grace).
    /// </summary>
    public partial class StartupUpdateWindow : Window
    {
        private readonly StartupDownload _download;
        private readonly StartupUpdateOptions _options;
        private readonly CancellationTokenSource _skip = new();
        private DispatcherTimer _skipTimer;
        private bool _allowClose;

        public DownloadUiResult Result { get; private set; } = DownloadUiResult.Failed;

        public StartupUpdateWindow(string version, StartupDownload download, StartupUpdateOptions options)
        {
            InitializeComponent();
            _download = download ?? throw new ArgumentNullException(nameof(download));
            _options = options ?? StartupUpdateOptions.Default;
            DetailText.Text = string.Format(L("Update_AtStart_Detail_Format",
                "Downloading version {0}. Kaption then starts again by itself."), version);
            Loaded += async (_, _) => await RunAsync().ConfigureAwait(true);
        }

        private async Task RunAsync()
        {
            _skipTimer = new DispatcherTimer { Interval = _options.SkipAfter > TimeSpan.Zero ? _options.SkipAfter : TimeSpan.FromMilliseconds(1) };
            _skipTimer.Tick += (_, _) => { _skipTimer.Stop(); SkipPanel.Visibility = Visibility.Visible; };
            _skipTimer.Start();

            var progress = new Progress<double>(p =>
            {
                Bar.Value = Math.Clamp(p, 0, 1) * 100;
                PercentText.Text = $"{Bar.Value:0}%";
                if (p >= 1.0)
                {
                    TitleText.Text = L("Update_AtStart_Installing", "Installing the new version…");
                    SkipPanel.Visibility = Visibility.Collapsed;
                }
            });

            Finish(await StartupUpdateWindowLogic.RunAsync(_download, progress, _skip.Token, _options).ConfigureAwait(true));
        }

        private void Skip_Click(object sender, RoutedEventArgs e)
        {
            BtnSkip.IsEnabled = false;
            // Final: RunAsync returns Skipped once the download stopped (or the grace ran out), even if it then succeeds.
            _skip.Cancel();
        }

        private void Finish(DownloadUiResult result)
        {
            if (_allowClose) return;
            _skipTimer?.Stop();
            // A Skip click handled while the answer travelled here still counts: nothing is installed.
            if (result == DownloadUiResult.Completed && _skip.IsCancellationRequested) result = DownloadUiResult.Skipped;
            Result = result;
            _allowClose = true;
            try { DialogResult = true; }
            catch (InvalidOperationException) { Close(); }
        }

        private static string L(string key, string fallback)
            => Application.Current?.TryFindResource(key) as string ?? fallback;

        /// <summary>Only the step itself closes the window; a Windows sign-out still may (the download is cancelled).</summary>
        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (_allowClose) return;
            if (Dispatcher.HasShutdownStarted)
            {
                _skip.Cancel();
                Result = DownloadUiResult.Skipped;
                _allowClose = true;
                return;
            }
            e.Cancel = true;
        }
    }

    /// <summary>The app's <see cref="IStartupUpdateUi"/>: the window, modal, before any other window exists.</summary>
    internal sealed class StartupUpdateWindowUi : IStartupUpdateUi
    {
        public DownloadUiResult Download(string version, StartupDownload download, StartupUpdateOptions options)
        {
            var window = new StartupUpdateWindow(version, download, options);
            window.ShowDialog();
            return window.Result;
        }
    }
}
