using System;
using System.ComponentModel;
using System.Threading;
using System.Windows;
using System.Windows.Media.Animation;
using GI_Subtitles.Common;
using GI_Subtitles.Services.Security;

namespace GI_Subtitles.Views
{
    /// <summary>
    /// Modal sign-in window: before <see cref="MainWindow"/> when this PC has no sign-in or the server refused it, and
    /// from Start while the app runs. There closing it changes nothing, so its buttons do not say "quit".
    ///
    /// States (driven by Visibility swaps on three sibling panels):
    ///   Initial — "Sign in with browser" call-to-action + quit.
    ///   Loading — spinner + "Waiting for sign-in..." + cancel.
    ///   Error   — descriptive error + retry + quit.
    ///
    /// DialogResult:
    ///   true  — activation succeeded, app should proceed.
    ///   false — user closed it. Before the main window App.xaml.cs ends the start.
    ///   null  — window was closed some other way (treat as quit).
    /// </summary>
    public partial class LoginWindow : Window
    {
        private readonly LicenseService _licenseService;
        private CancellationTokenSource _cts;
        private bool _isActivating;
        private bool _succeeded;

        public LoginWindow(LicenseService licenseService, bool appRunning = false)
        {
            _licenseService = licenseService ?? throw new ArgumentNullException(nameof(licenseService));
            InitializeComponent();
            if (appRunning) BtnQuit.Content = BtnQuitError.Content = L("WhatsNew_NotNow", "Not now");
            ShowInitialState();
            Loaded += async (_, __) => Backdrop.Source = await Shell.AmbienceArt.LoadAsync(Shell.AmbienceArt.Welcome);
        }

        // ───────────────────────────────────────────────────────────────────
        //  State transitions
        // ───────────────────────────────────────────────────────────────────

        private void ShowInitialState()
        {
            InitialPanel.Visibility = Visibility.Visible;
            LoadingPanel.Visibility = Visibility.Collapsed;
            ErrorPanel.Visibility = Visibility.Collapsed;
            StopSpinner();
        }

        private void ShowLoadingState()
        {
            ManualLinkPanel.Visibility = Visibility.Collapsed;
            InitialPanel.Visibility = Visibility.Collapsed;
            LoadingPanel.Visibility = Visibility.Visible;
            ErrorPanel.Visibility = Visibility.Collapsed;
            StartSpinner();
        }

        private void ShowErrorState(string title, string message)
        {
            InitialPanel.Visibility = Visibility.Collapsed;
            LoadingPanel.Visibility = Visibility.Collapsed;
            ErrorPanel.Visibility = Visibility.Visible;
            ErrorTitle.Text = title;
            ErrorMessage.Text = message ?? (Application.Current?.TryFindResource("Login_Error_Generic") as string ?? "Please try again.");
            StopSpinner();
        }

        /// <summary>
        /// Lookup helper for resource-backed strings with a sensible English
        /// fallback. Keeps the switch below terse.
        /// </summary>
        private static string L(string key, string fallback)
            => Application.Current?.TryFindResource(key) as string ?? fallback;

        private void StartSpinner()
        {
            try
            {
                if (Resources["SpinnerStoryboard"] is Storyboard sb)
                    sb.Begin(this, true);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"LoginWindow: could not start spinner: {ex.Message}");
            }
        }

        private void StopSpinner()
        {
            try
            {
                if (Resources["SpinnerStoryboard"] is Storyboard sb)
                    sb.Stop(this);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"LoginWindow: could not stop spinner: {ex.Message}");
            }
        }

        // ───────────────────────────────────────────────────────────────────
        //  Button handlers
        // ───────────────────────────────────────────────────────────────────

        private async void SignIn_Click(object sender, RoutedEventArgs e)
        {
            if (_isActivating) return;
            _isActivating = true;

            ShowLoadingState();

            // Fresh CTS per attempt so a cancelled retry doesn't inherit a dead token.
            _cts?.Dispose();
            _cts = new CancellationTokenSource();

            ActivationResult result;
            try
            {
                result = await _licenseService.ActivateAsync(_cts.Token, ShowManualLink).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                // LicenseService is supposed to translate to typed result. This catch
                // handles programmer-error paths only.
                Logger.Log.Error($"LoginWindow: unexpected activation exception: {ex}");
                _isActivating = false;
                ShowErrorState(
                    L("Login_Error_Title_Generic", "Sign-in didn't go through"),
                    L("Login_Error_Generic", "Something went wrong on our end. Please try again in a moment."));
                return;
            }

            _isActivating = false;

            if (result.Success)
            {
                _succeeded = true;
                // A new sign-in has no file key yet, and the next pack would say "check your connection". Still loading
                // on screen; without the key the sign-in counts all the same, and it is asked for again later.
                await Shell.DeviceKeyBootstrap.EnsureAsync(_licenseService, TimeSpan.FromSeconds(15));
                if (!IsLoaded) return;   // closed meanwhile, and that already answered
                DialogResult = true;
                Close();
                return;
            }

            if (result.FailureReason == ActivationFailureReason.UserCancelled)
            {
                // User hit Cancel. Drop back to initial so they can retry or quit.
                ShowInitialState();
                return;
            }
            // Always the UI language: the service's own sentences are English and stay in the log.
            Logger.Log.Info($"LoginWindow: sign-in failed ({result.FailureReason}).");
            var (title, message) = FailureText(result.FailureReason);
            ShowErrorState(L(title.Key, title.Fallback), L(message.Key, message.Fallback));
        }

        /// <summary>The title and sentence for a failed sign-in, as string keys with English fallbacks.</summary>
        internal static ((string Key, string Fallback) Title, (string Key, string Fallback) Message) FailureText(ActivationFailureReason reason) => reason switch
        {
            ActivationFailureReason.Timeout => (("Login_Error_Title_Timeout", "Sign-in timed out"),
                ("Login_Error_Timeout", "We didn't hear back from your browser in time. Please try again.")),
            ActivationFailureReason.NetworkError => (("Login_Error_Title_Network", "Can't reach Kaption"),
                ("Login_Error_Network", "We couldn't reach Kaption's servers. Check your internet and try again.")),
            ActivationFailureReason.WrongClock => (("shell_Card_Clock", "Check the date on this PC"),
                ("Login_Error_Clock", "The date or time on this PC looks wrong, so Kaption can't connect safely. Set them right and try again.")),
            ActivationFailureReason.MaxDevicesReached => (("Login_Error_Title_MaxDevices", "Device limit reached"),
                ("Login_Error_MaxDevices", "You've reached the maximum number of devices for your account. Sign out on another device and try again.")),
            ActivationFailureReason.ServerRejected => (("Login_Error_Title_ServerRejected", "Sign-in was rejected"),
                ("Login_Error_ServerRejected", "Kaption's servers rejected this sign-in. Please try again.")),
            ActivationFailureReason.ProviderError => (("Login_Error_Title_Provider", "Sign-in didn't complete"),
                ("Login_Error_Provider", "The sign-in flow reported an error. Please try again.")),
            _ => (("Login_Error_Title_Unknown", "Something went wrong"),
                ("Login_Error_Generic", "Something went wrong on our end. Please try again in a moment.")),
        };

        /// <summary>The browser did not open: the link to paste by hand, while the sign-in keeps waiting for it.</summary>
        private void ShowManualLink(string url)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => ShowManualLink(url)));
                return;
            }
            ManualLinkBox.Text = url;
            CopyLinkButton.Content = L("Login_CopyLink", "Copy");
            ManualLinkPanel.Visibility = Visibility.Visible;
        }

        private void CopyLink_Click(object sender, RoutedEventArgs e) => CopyLink(ManualLinkBox, CopyLinkButton);

        /// <summary>Puts the link on the clipboard and says so on the button; a busy clipboard leaves the box to select by hand.</summary>
        internal static void CopyLink(System.Windows.Controls.TextBox box, System.Windows.Controls.Button button)
        {
            try
            {
                Clipboard.SetText(box.Text ?? string.Empty);
                button.Content = L("Login_LinkCopied", "Copied");
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Sign-in link: the clipboard is busy ({ex.Message}).");
                box.Focus();
                box.SelectAll();
            }
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            if (_succeeded)
            {
                // Signed in already, only the file key is on its way: close now, it is stored when it comes.
                DialogResult = true;
                return;
            }
            try { _cts?.Cancel(); }
            catch (Exception ex) { Logger.Log.Warn($"LoginWindow: cancel cts failed: {ex.Message}"); }
            // The awaiting SignIn_Click will observe cancellation, hit the
            // UserCancelled branch, and restore the initial state.
        }

        private void Quit_Click(object sender, RoutedEventArgs e)
        {
            // Cancel any in-flight activation before closing so we don't leave
            // a dangling HttpListener on the port.
            try { _cts?.Cancel(); }
            catch (Exception ex) { Logger.Log.Warn($"LoginWindow: quit cancel failed: {ex.Message}"); }

            DialogResult = false;
            Close();
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            // Ensure we cancel outstanding work. If the user hit the X before
            // success, this is equivalent to Quit.
            try { _cts?.Cancel(); }
            catch (Exception ex) { Logger.Log.Warn($"LoginWindow: closing cancel failed: {ex.Message}"); }
            StopSpinner();

            if (DialogResult == null)
                DialogResult = _succeeded;
        }
    }
}
