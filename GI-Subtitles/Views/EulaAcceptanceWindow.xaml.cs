using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Navigation;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Config;

namespace GI_Subtitles.Views
{
    // Velopack also runs Setup.exe for updates.
    // Asking in-app avoids repeating consent on every update.
    public partial class EulaAcceptanceWindow : Window
    {
        // Increment only when the EULA or privacy policy changes players' rights.
        // Newer acceptance covers earlier versions.
        public const int CurrentEulaVersion = 1;

        private const string ConfigKeyVersion = "EulaAcceptedVersion";
        private const string ConfigKeyAcceptedAt = "EulaAcceptedAtUnix";

        public bool Accepted { get; private set; }

        private bool _explicitQuit;

        public EulaAcceptanceWindow()
        {
            InitializeComponent();
            ApplyLocalizedInlineText();
            Loaded += async (_, __) => Backdrop.Source = await Shell.AmbienceArt.LoadAsync(Shell.AmbienceArt.Dots);
        }

        // Resolve inline link text at construction
        // because WPF handles DynamicResource inconsistently in mixed runs.
        private void ApplyLocalizedInlineText()
        {
            try
            {
                ApplyInlineText(FindName, (key, fallback) => Application.Current?.TryFindResource(key) as string ?? fallback);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"EulaAcceptanceWindow: localized inline text setup failed: {ex.Message}");
            }
        }

        internal static void ApplyLegalLinks(Func<string, object> find, string eulaLink, string privacyLink, Func<string, string, string> L)
        {
            if (find(eulaLink) is System.Windows.Documents.Hyperlink eula)
                eula.NavigateUri = new Uri(L("shell_Url_Eula", "https://kaption.one/legal/eula/"));
            if (find(privacyLink) is System.Windows.Documents.Hyperlink privacy)
                privacy.NavigateUri = new Uri(L("shell_Url_Privacy", "https://kaption.one/privacy/"));
        }

        private const string LegalFormatFallback = "By clicking {0}, you agree to the End-User License Agreement and Privacy Policy linked above.";

        // Use one sentence with {0} for the button name.
        // XAML trims spaces between separate strings.
        internal static void ApplyInlineText(Func<string, object> find, Func<string, string, string> L)
        {
            if (find("RunLinkEula") is System.Windows.Documents.Run eula) eula.Text = L("Eula_LinkEula", "EULA");
            if (find("RunLinkPrivacy") is System.Windows.Documents.Run privacy) privacy.Text = L("Eula_LinkPrivacy", "Privacy Policy");
            ApplyLegalLinks(find, "LinkEula", "LinkPrivacy", L);
            string format = L("Eula_LegalMicrocopy_Format", LegalFormatFallback);
            int at = format?.IndexOf("{0}", StringComparison.Ordinal) ?? -1;
            if (at < 0) { format = LegalFormatFallback; at = format.IndexOf("{0}", StringComparison.Ordinal); }
            if (find("RunLegalPrefix") is System.Windows.Documents.Run prefix) prefix.Text = format.Substring(0, at);
            if (find("RunLegalAction") is System.Windows.Documents.Run action) action.Text = L("Eula_LegalMicrocopyAction", "Accept & continue");
            if (find("RunLegalSuffix") is System.Windows.Documents.Run suffix) suffix.Text = format.Substring(at + 3);
        }

        public static bool IsAcceptanceCurrent()
        {
            try
            {
                int accepted = Config.Get<int>(ConfigKeyVersion, 0);
                return accepted >= CurrentEulaVersion;
            }
            catch
            {
                // If Config is broken, refuse to assume consent.
                return false;
            }
        }

        private void Continue_Click(object sender, RoutedEventArgs e)
        {
            // Clicking Accept records consent to the EULA and privacy policy.
            try
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                Config.Set(ConfigKeyVersion, CurrentEulaVersion);
                Config.Set(ConfigKeyAcceptedAt, now);

                // The crash answer is recorded here too,
                // so the privacy question is not asked again.
                bool crashOptIn = CbCrashReports.IsChecked == true;
                // Record the displayed consent version and apply it immediately.
                GI_Subtitles.Services.Observability.CrashConsent.Default.Answer(crashOptIn, "licence window");

                Logger.Log.Info(
                    $"EULA accepted (version={CurrentEulaVersion}, crash_opt_in={crashOptIn}).");
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"EULA acceptance persist failed: {ex.Message}");
                // Acceptance applies to this session.
                // A failed save means asking again next launch.
            }

            Accepted = true;
            DialogResult = true;
            Close();
        }

        private void Quit_Click(object sender, RoutedEventArgs e)
        {
            _explicitQuit = true;
            Accepted = false;
            DialogResult = false;
            Close();
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            // Closing without accepting counts as declining.
            if (!Accepted && !_explicitQuit)
            {
                Accepted = false;
                DialogResult = false;
            }
        }

        private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
        {
            try
            {
                Shell.SiteUrl.Open(e.Uri.AbsoluteUri);
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"Could not open legal link: {ex.GetType().Name}");
                try
                {
                    ModernDialog.Error(
                        owner: this,
                        title: Application.Current?.TryFindResource("Eula_LinkError_Title") as string
                               ?? "Couldn't open the link",
                        body: Application.Current?.TryFindResource("Eula_LinkError_Body") as string
                               ?? "We couldn't launch your browser. You can read the documents at:\nhttps://kaption.one/legal/eula/\nhttps://kaption.one/privacy/",
                        technicalDetails: ex.ToString());
                }
                catch { }
            }
            e.Handled = true;
        }
    }
}
