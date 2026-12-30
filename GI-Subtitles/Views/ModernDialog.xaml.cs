using System;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace GI_Subtitles.Views
{
    public enum DialogSeverity
    {
        Info,
        Success,
        Warn,
        Error,
        Question,
    }

    // Static dialog helpers marshal worker calls to the WPF dispatcher.
    public partial class ModernDialog : Window
    {
        public bool PrimaryClicked { get; private set; }

        private ModernDialog()
        {
            InitializeComponent();
            // UI Automation handles dialogs without taking focus from the PC user.
            if (Common.E2EMode.IsActive) ShowActivated = false;
        }

        private static string L(string key, string fallback)
            => Application.Current?.TryFindResource(key) as string ?? fallback;

        public static void Info(Window owner, string title, string body, string details = null)
            => ShowOkDialog(owner, title, body, details, DialogSeverity.Info, L("Common_OK", "OK"));

        public static void Success(Window owner, string title, string body, string details = null)
            => ShowOkDialog(owner, title, body, details, DialogSeverity.Success, L("Common_OK", "OK"));

        public static void Warn(Window owner, string title, string body, string details = null)
            => ShowOkDialog(owner, title, body, details, DialogSeverity.Warn, L("Common_OK", "OK"));

        public static void Error(Window owner, string title, string body, string technicalDetails = null)
            => ShowOkDialog(owner, title, body, technicalDetails, DialogSeverity.Error, L("Common_OK", "OK"), technicalIsExpander: true);

        // Only the primary action returns true. For dangerous actions, Enter selects the safe secondary action.
        // Escape and Close always dismiss without confirming.
        public static bool Confirm(
            Window owner,
            string title,
            string body,
            string primaryText = null,
            string secondaryText = null,
            DialogSeverity severity = DialogSeverity.Question,
            string details = null,
            bool dangerousPrimary = false)
        {
            return RunOnUi(owner, () =>
            {
                var dlg = CreateDialog(
                    owner, title, body, details, severity,
                    primaryText ?? L("Common_Yes", "Yes"),
                    secondaryText ?? L("Common_No", "No"),
                    technicalIsExpander: false);

                if (dangerousPrimary)
                {
                    dlg.PrimaryButton.Style = (Style)dlg.FindResource("SecondaryButton");
                    dlg.PrimaryButton.IsDefault = false;
                    dlg.SecondaryButton.Style = (Style)dlg.FindResource("ModernButton");
                    dlg.SecondaryButton.IsDefault = true;
                }

                dlg.ShowDialog();
                return dlg.PrimaryClicked;
            });
        }

        private static void ShowOkDialog(
            Window owner, string title, string body, string details,
            DialogSeverity severity, string primaryText, bool technicalIsExpander = false)
        {
            RunOnUi(owner, () =>
            {
                var dlg = CreateDialog(owner, title, body, details, severity,
                                       primaryText, secondaryText: null,
                                       technicalIsExpander: technicalIsExpander);
                dlg.ShowDialog();
                return true;
            });
        }

        private static ModernDialog CreateDialog(
            Window owner,
            string title,
            string body,
            string details,
            DialogSeverity severity,
            string primaryText,
            string secondaryText,
            bool technicalIsExpander)
        {
            var dlg = new ModernDialog();

            if (owner != null && owner.IsLoaded)
            {
                dlg.Owner = owner;
                dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                // Place ownerless startup prompts high enough
                // to be noticed before the main window appears.
                dlg.SourceInitialized += (s, _) => NudgeToUpperThird(dlg);
            }

            dlg.Title = title ?? "Kaption";
            dlg.TitleText.Text = title ?? string.Empty;
            dlg.BodyText.Text = body ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(details))
            {
                if (technicalIsExpander)
                {
                    dlg.DetailsExpander.Visibility = Visibility.Visible;
                    dlg.DetailsBox.Text = details;
                }
                else
                {
                    dlg.DetailsText.Visibility = Visibility.Visible;
                    dlg.DetailsText.Text = details;
                }
            }

            dlg.PrimaryButton.Content = primaryText ?? L("Common_OK", "OK");
            if (!string.IsNullOrEmpty(secondaryText))
            {
                dlg.SecondaryButton.Visibility = Visibility.Visible;
                dlg.SecondaryButton.Content = secondaryText;
            }

            ApplySeverity(dlg, severity);
            return dlg;
        }

        private static T RunOnUi<T>(Window owner, Func<T> body)
        {
            var dispatcher = owner?.Dispatcher ?? Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
                return body();
            return dispatcher.Invoke(body);
        }

        // Wait for ActualHeight and clamp the offset so tall dialogs stay on screen.
        private static void NudgeToUpperThird(Window w)
        {
            try
            {
                var wa = SystemParameters.WorkArea;
                double desiredTop = wa.Top + Math.Max(24, wa.Height * 0.12);
                if (w.Height > 0 && desiredTop + w.Height < wa.Bottom - 24)
                    w.Top = desiredTop;
            }
            catch { /* non-fatal — fall back to CenterScreen */ }
        }

        private static void ApplySeverity(ModernDialog dlg, DialogSeverity severity)
        {
            string accent, bubbleBg;
            string pathData;

            switch (severity)
            {
                case DialogSeverity.Success:
                    accent   = "SuccessBrush";
                    bubbleBg = "SuccessLightBrush";
                    pathData = "M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20zm-1.2 14.2L6.6 12l1.4-1.4 2.8 2.8 5.2-5.2 1.4 1.4-6.6 6.6z";
                    break;
                case DialogSeverity.Warn:
                    accent   = "WarnBrush";
                    bubbleBg = "WarnLightBrush";
                    pathData = "M12 2L1 21h22L12 2zm1 14h-2v-2h2v2zm0-4h-2V8h2v4z";
                    break;
                case DialogSeverity.Error:
                    accent   = "ErrorBrush";
                    bubbleBg = "ErrorLightBrush";
                    pathData = "M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20zm4.24 13.41l-1.41 1.41L12 13.41l-2.83 2.83-1.41-1.41L10.59 12 7.76 9.17l1.41-1.41L12 10.59l2.83-2.83 1.41 1.41L13.41 12l2.83 2.83z";
                    break;
                case DialogSeverity.Question:
                    accent   = "InfoBrush";
                    bubbleBg = "InfoLightBrush";
                    pathData = "M20 2H4a2 2 0 0 0-2 2v18l4-4h14a2 2 0 0 0 2-2V4a2 2 0 0 0-2-2zm-7 14h-2v-2h2v2zm2.07-7.75l-.9.92C13.45 9.9 13 10.5 13 12h-2v-.5c0-1.1.45-2.1 1.17-2.83l1.24-1.26c.37-.36.59-.86.59-1.41 0-1.1-.9-2-2-2s-2 .9-2 2H8c0-2.21 1.79-4 4-4s4 1.79 4 4c0 .88-.36 1.68-.93 2.25z";
                    break;
                default:
                    accent   = "InfoBrush";
                    bubbleBg = "InfoLightBrush";
                    pathData = "M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20zm1 15h-2v-6h2v6zm0-8h-2V7h2v2z";
                    break;
            }

            // Palette keys, so an open dialog follows a theme switch too.
            dlg.AccentStrip.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, accent);
            dlg.IconBubble.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, bubbleBg);
            dlg.IconPath.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, accent);
            dlg.IconPath.Data          = Geometry.Parse(pathData);
        }

        private void PrimaryButton_Click(object sender, RoutedEventArgs e)
        {
            PrimaryClicked = true;
            Close();
        }

        private void SecondaryButton_Click(object sender, RoutedEventArgs e)
        {
            PrimaryClicked = false;
            Close();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            PrimaryClicked = false;
            Close();
        }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                PrimaryClicked = false;
                Close();
                e.Handled = true;
            }
        }

        // Frameless windows need explicit drag handling. Leave button clicks alone.
        private void Border_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
            {
                try { DragMove(); }
                catch (InvalidOperationException) { /* fires if mouse already up */ }
            }
        }
    }
}
