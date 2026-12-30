using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Animation;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Network;
using GI_Subtitles.Services.Security;

namespace GI_Subtitles.Views
{
    // Fetch the device secret from POST /api/app/file-protection-key after activation.
    // File consumers cannot start until the key is available.
    public partial class FileProtectionBootstrapWindow : Window
    {
        private readonly LicenseService _licenseService;
        private readonly string _deviceSessionJwt;
        private readonly bool _closeWhenRefused;
        private bool _allowClose;

        // A 401 clears the local session.
        // Close when requested so the caller can reopen sign-in.
        public bool SessionRefused { get; private set; }

        public FileProtectionBootstrapWindow(LicenseService licenseService, string deviceSessionJwt, bool closeWhenRefused = false)
        {
            InitializeComponent();
            _licenseService = licenseService ?? throw new ArgumentNullException(nameof(licenseService));
            _deviceSessionJwt = deviceSessionJwt ?? throw new ArgumentNullException(nameof(deviceSessionJwt));
            _closeWhenRefused = closeWhenRefused;

            Loaded += async (s, e) =>
            {
                StartSpinner();
                await RunFetchAsync().ConfigureAwait(true);
            };
        }

        private void StartSpinner()
        {
            try
            {
                var sb = (Storyboard)Resources["SpinnerStoryboard"];
                sb.Begin();
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"FileProtectionBootstrapWindow: spinner start failed: {ex.Message}");
            }
        }

        private async Task RunFetchAsync()
        {
            ShowWorking();
            var result = await Shell.DeviceKeyBootstrap.FetchAsync(_licenseService, _deviceSessionJwt, L).ConfigureAwait(true);
            SessionRefused |= result.SessionRefused;
            if (result.Error == null || (result.SessionRefused && _closeWhenRefused))
            {
                _allowClose = true;
                DialogResult = result.Error == null;
                return;
            }
            ShowError(result.Error);
        }

        private void ShowWorking()
        {
            WorkingPanel.Visibility = Visibility.Visible;
            ErrorPanel.Visibility = Visibility.Collapsed;
        }

        private void ShowError(string message)
        {
            WorkingPanel.Visibility = Visibility.Collapsed;
            ErrorPanel.Visibility = Visibility.Visible;
            ErrorDetail.Text = string.IsNullOrEmpty(message)
                ? L("shell_Protect_Err_Generic", "Check your internet connection and try again.")
                : message;
        }

        private static string L(string key, string fallback)
            => Application.Current?.TryFindResource(key) as string ?? fallback;

        private async void Retry_Click(object sender, RoutedEventArgs e)
        {
            await RunFetchAsync().ConfigureAwait(true);
        }

        private void Quit_Click(object sender, RoutedEventArgs e)
        {
            _allowClose = true;
            DialogResult = false;
            Close();
        }

        // Prevent closing mid-request so startup can distinguish
        // an explicit quit from a pending fetch.
        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (!_allowClose && DialogResult == null)
            {
                e.Cancel = true;
            }
        }
    }
}
