using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using GI_Subtitles.Common;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Diagnostics;
using GI_Subtitles.Services.Network;

namespace GI_Subtitles.Views
{
    /// <summary>
    /// Small modal that ships a single "drop the developer a note" message to
    /// <c>POST /api/feedback</c>. There is no survey and no rating. The user
    /// types a line, clicks Send, sees a checkmark, closes. Start asks for a
    /// note now and then (Services/Notices/AfterPlay.cs), until told not to.
    ///
    /// Auth: uses the current activation's device session JWT from
    /// <see cref="App.LicenseService"/>. The dialog refuses to open (and the
    /// entry point that launched it is hidden) when the user is not signed
    /// in — that's a consequence of the whole app gating on activation.
    ///
    /// With the note goes the player's report (<see cref="PlayerReport"/>), then, one by one, the diagnostic file (ticked
    /// by default) and up to four files of the player's own. The note is sent first and counts as sent whatever happens to
    /// the files; the thanks panel says when some did not go.
    /// </summary>
    public partial class SendFeedbackWindow : Window
    {
        private const int MaxChars = 2000;

        private const double CounterAmberRatio = 0.80;

        // The server allows five attachments. Reserve one slot for diagnostics.
        private const int MaxOwnFiles = 4;
        private const long MaxFileBytes = 10L * 1024 * 1024;
        // Match the server's allowed attachment formats.
        internal const string FileFilter = "*.png;*.jpg;*.jpeg;*.webp;*.txt;*.log;*.json;*.zip";

        /// <summary>A file on a network drive that is gone can keep Windows waiting for a minute.</summary>
        private static readonly TimeSpan ReadFileWait = TimeSpan.FromSeconds(15);

        // Upload the file as selected, even if its contents change on disk later.
        public sealed record AddedFile(string Path, byte[] Content)
        {
            public string Name => System.IO.Path.GetFileName(Path);
            public string Label => $"{Name} ({Math.Max(1, Content.Length / 1024):N0} KB)";
        }

        private readonly ObservableCollection<AddedFile> _files = new();
        private readonly KaptionApiClient _api;
        // Closing cancels pending uploads after the note has been sent.
        private readonly CancellationTokenSource _closed = new();
        private bool _sending, _addingFiles;

        private string _category;

        public SendFeedbackWindow()
        {
            InitializeComponent();
            _api = new KaptionApiClient();
            FileList.ItemsSource = _files;
            // Shrink the text area on small screens so the buttons stay reachable.
            MaxHeight = SystemParameters.WorkArea.Height;

            Loaded += (_, __) =>
            {
                Keyboard.Focus(MessageBox);
            };
        }

        private void CategoryChip_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is Button clicked)) return;
            string tag = clicked.Tag as string;

            if (_category == tag)
            {
                _category = null;
            }
            else
            {
                _category = tag;
            }

            RefreshCategorySelection();
        }

        private void RefreshCategorySelection()
        {
            foreach (var chip in new[] { CatBug, CatIdea, CatLove, CatOther })
            {
                bool selected = _category != null && (chip.Tag as string) == _category;
                if (selected)
                {
                    chip.SetResourceReference(BackgroundProperty, "AccentFillBrush");
                    chip.SetResourceReference(BorderBrushProperty, "AccentFillBrush");
                    chip.SetResourceReference(ForegroundProperty, "TextOnAccentBrush");
                }
                else
                {
                    chip.SetResourceReference(BackgroundProperty, "SurfaceBrush");
                    chip.SetResourceReference(BorderBrushProperty, "BorderBrush");
                    chip.SetResourceReference(ForegroundProperty, "TextBrush");
                }
                System.Windows.Automation.AutomationProperties.SetItemStatus(chip, selected ? "selected" : string.Empty);
            }
        }

        private static string L(string key, string fallback)
            => Application.Current?.TryFindResource(key) as string ?? fallback;

        private bool CanSend => !_sending && !_addingFiles && (MessageBox.Text ?? string.Empty).Trim().Length > 0;

        private void MessageBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            string raw = MessageBox.Text ?? string.Empty;
            int length = raw.Length;
            CharCount.Text = $"{length} / {MaxChars}";

            if (length >= MaxChars)
                CharCount.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "ErrorBrush");
            else if (length >= MaxChars * CounterAmberRatio)
                CharCount.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "WarnBrush");
            else
                CharCount.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextTertiaryBrush");

            // Whitespace alone must not enable Send.
            BtnSend.IsEnabled = CanSend;

            if (ErrorText.Visibility == Visibility.Visible)
            {
                ErrorText.Visibility = Visibility.Collapsed;
                ErrorText.Text = string.Empty;
            }
        }

        private async void Send_Click(object sender, RoutedEventArgs e)
        {
            if (_sending) return;

            string message = (MessageBox.Text ?? string.Empty).Trim();
            if (message.Length == 0)
                return;
            if (message.Length > MaxChars)
            {
                string tooLongTemplate = L("Feedback_Error_TooLong", "Please keep it under {0} characters.");
                ShowError(string.Format(tooLongTemplate, MaxChars));
                return;
            }

            message = WithCategory(_category, message);

            string sessionJwt = App.LicenseService?.CurrentActivation?.DeviceSessionJwt;
            if (string.IsNullOrEmpty(sessionJwt))
            {
                ShowError(L("Feedback_Error_NotSignedIn",
                    "You need to be signed in to send feedback. Open Kaption and sign in, then try again."));
                return;
            }

            SetSendingState(true);

            string clientVersion;
            try
            {
                clientVersion = Assembly.GetExecutingAssembly()?.GetName()?.Version?.ToString() ?? "unknown";
            }
            catch (Exception ex)
            {
                Logger.Log.Warn($"SendFeedback: failed to read assembly version: {ex.Message}");
                clientVersion = "unknown";
            }

            try
            {
                string game = PlayerReport.LoadedGame ?? Config.Get<string>("Game", null);
                string report = await Task.Run(BuildReport).ConfigureAwait(true);
                FeedbackResponse resp;
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                {
                    resp = await _api.SendFeedbackAsync(sessionJwt, message, clientVersion, cts.Token, game, report)
                        .ConfigureAwait(true);

                    if (resp == null || !resp.Ok)
                    {
                        ShowError(L("Feedback_Error_NotStored",
                            "The server accepted the request but didn't confirm storage. Please try again."));
                        SetSendingState(false);
                        return;
                    }
                }

                ShowThanks(await SendFilesAsync(sessionJwt, resp, message).ConfigureAwait(true));
            }
            catch (ApiValidationException ex)
            {
                int code = (int)ex.StatusCode;
                string msg;
                if (code == 429)
                {
                    msg = L("Feedback_Error_RateLimited",
                        "You've already sent a few notes today — thanks! Try again tomorrow.");
                }
                else if (code == 401)
                {
                    msg = L("Feedback_Error_Expired",
                        "Your session has expired. Close this window, sign in again, and retry.");
                }
                else if (code >= 400 && code < 500)
                {
                    msg = L("Feedback_Error_Rejected", "The server rejected the request.");
                    Logger.Log.Info($"SendFeedback: refused with {code}: {ex.Error?.Describe()}");
                }
                else
                {
                    msg = L("Feedback_Error_ServerGeneric",
                        "The server couldn't record your note. Please try again in a moment.");
                }
                ShowError(msg);
                SetSendingState(false);
            }
            catch (UnauthorizedException)
            {
                ShowError(L("Feedback_Error_Expired",
                    "Your session has expired. Close this window, sign in again, and retry."));
                SetSendingState(false);
            }
            catch (ForbiddenException ex)
            {
                Logger.Log.Info($"SendFeedback: refused: {ex.Message}");
                ShowError(L("Feedback_Error_Rejected", "The server rejected the request."));
                SetSendingState(false);
            }
            catch (ApiUnavailableException)
            {
                ShowError(L("Feedback_Error_Unreachable",
                    "We couldn't reach Kaption's servers. Check your connection and try again."));
                SetSendingState(false);
            }
            catch (OperationCanceledException)
            {
                ShowError(L("Feedback_Error_Timeout",
                    "The request took too long. Please try again."));
                SetSendingState(false);
            }
            catch (Exception ex)
            {
                Logger.Log.Error($"SendFeedback failed: {ex}");
                ShowError(L("Feedback_Error_Generic", "Something went wrong. Please try again."));
                SetSendingState(false);
            }
        }

        // The server counts the category prefix toward the limit.
        // Drop the prefix before cutting the player's words.
        internal static string WithCategory(string category, string message)
        {
            if (string.IsNullOrEmpty(category)) return message;
            string tagged = $"[{category}] {message}";
            return tagged.Length <= MaxChars ? tagged : message;
        }

        /// <summary>The report must never keep a note from being sent.</summary>
        private static string BuildReport()
        {
            try { return PlayerReport.Build(ReportFor.Note); }
            catch (Exception ex)
            {
                Logger.Log.Warn($"SendFeedback: the note goes without the report ({ex.GetType().Name}: {ex.Message}).");
                return null;
            }
        }

        private async Task<string[]> SendFilesAsync(string sessionJwt, FeedbackResponse note, string message)
        {
            // The note has gone: the player may close the window now,
            // and the files stop with it.
            BtnCancel.IsEnabled = true;
            Mouse.OverrideCursor = null;
            // Report missing attachments even when the server accepted the report.
            var missed = new System.Collections.Generic.List<string>();
            AddedFile diagnosticFile = null;
            if (AddDiagnostics.IsChecked == true)
            {
                if (note.Files != null)
                {
                    try { diagnosticFile = await Task.Run(() => TakeDiagnosticsAsync(message, _closed.Token)).ConfigureAwait(true); }
                    catch (OperationCanceledException) { return Array.Empty<string>(); }
                    catch (Exception ex)
                    {
                        Logger.Log.Warn($"SendFeedback: no diagnostic file ({ex.GetType().Name}: {ex.Message}).");
                    }
                }
                if (diagnosticFile == null) missed.Add(L("Feedback_DiagnosticFile", "Kaption's log"));
            }

            foreach (AddedFile file in new[] { diagnosticFile }.Concat(_files).Where(f => f != null))
            {
                try
                {
                    if (note.Files == null) throw new InvalidOperationException("this server takes no files");
                    if (file.Content.Length > note.Files.MaxBytes) throw new InvalidOperationException("over the server's limit");
                    BtnSend.Content = L("Feedback_SendingFiles", "Sending files…");
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
                    limit.CancelAfter(TimeSpan.FromMinutes(3));
                    await _api.AddFeedbackFileAsync(sessionJwt, note.Id, file.Name, file.Content, limit.Token).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    if (_closed.IsCancellationRequested) break;
                    Logger.Log.Info($"SendFeedback: a file was not added ({ex.GetType().Name}: {ex.Message}).");
                    missed.Add(file == diagnosticFile ? L("Feedback_DiagnosticFile", "Kaption's log") : file.Name);
                }
            }
            return missed.ToArray();
        }

        // Delete this note's temporary diagnostic file even if the upload fails.
        private static async Task<AddedFile> TakeDiagnosticsAsync(string message, CancellationToken ct)
        {
            string path = (await DiagnosticBundle.CreateAsync(message, ct: ct).ConfigureAwait(false)).FilePath;
            try { return new AddedFile(path, await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false)); }
            finally
            {
                try { File.Delete(path); }
                catch (Exception ex) { Logger.Log.Info($"SendFeedback: the diagnostic file stays on disk: {ex.Message}"); }
            }
        }

        private async void AddFile_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Multiselect = true,
                Filter = $"{L("Feedback_FileKinds", "Pictures, text and zip files")}|{FileFilter}",
            };
            if (dialog.ShowDialog(this) != true) return;
            ErrorText.Visibility = Visibility.Collapsed;
            _addingFiles = true;
            BtnSend.IsEnabled = CanSend;
            RefreshAddFile();
            try
            {
                foreach (string path in dialog.FileNames)
                {
                    if (_files.Any(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase))) continue;
                    var (file, refusal) = await TakeFileAsync(path, _files.Count).ConfigureAwait(true);
                    if (_closed.IsCancellationRequested) return;
                    if (refusal != null) { ShowError(refusal); break; }
                    _files.Add(file);
                }
            }
            finally
            {
                _addingFiles = false;
                BtnSend.IsEnabled = CanSend;
                RefreshAddFile();
            }
        }

        private void RefreshAddFile() => BtnAddFile.IsEnabled = !_sending && !_addingFiles && _files.Count < MaxOwnFiles;

        // Read on a worker because a network drive can block the UI.
        internal static async Task<(AddedFile File, string Refusal)> TakeFileAsync(string path, int added)
        {
            if (RefuseFile(path, added) is { } refusal) return (null, refusal);
            long size = 0;
            byte[] content = null;
            try
            {
                (size, content) = await Task.Run(() => ReadFile(path)).WaitAsync(ReadFileWait).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException) { } // as an empty file
            string name = Path.GetFileName(path);
            if (size == 0) return (null, string.Format(L("Feedback_Error_FileEmpty", "{0} is empty or can't be read."), name));
            return content == null
                ? (null, string.Format(L("Feedback_Error_FileTooBig", "{0} is too big. A file can have up to {1} MB."), name, MaxFileBytes >> 20))
                : (new AddedFile(path, content), null);
        }

        private static (long Size, byte[] Content) ReadFile(string path)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length > MaxFileBytes) return (file.Length, null);
            var content = new byte[file.Length];
            file.ReadExactly(content);
            return (content.Length, content);
        }

        private static string RefuseFile(string path, int added)
        {
            if (added >= MaxOwnFiles)
                return string.Format(L("Feedback_Error_TooManyFiles", "You can add up to {0} files."), MaxOwnFiles);
            return FileFilter.Split(';').Contains("*" + Path.GetExtension(path).ToLowerInvariant()) ? null
                : string.Format(L("Feedback_Error_FileKind", "{0} can't be added. You can add pictures, text files and zip files."),
                    Path.GetFileName(path));
        }

        private void RemoveFile_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is AddedFile file) _files.Remove(file);
            RefreshAddFile();
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            this.Close();
        }

        private void SetSendingState(bool sending)
        {
            _sending = sending;
            BtnSend.IsEnabled = CanSend;
            BtnSend.Content = sending
                ? L("Feedback_Sending", "Sending…")
                : L("Feedback_Send", "Send");
            MessageBox.IsReadOnly = sending;
            AttachPanel.IsEnabled = !sending;
            RefreshAddFile();
            BtnCancel.IsEnabled = !sending;
            Mouse.OverrideCursor = sending ? Cursors.Wait : null;
        }

        private void ShowError(string message)
        {
            ErrorText.Text = message;
            ErrorText.Visibility = Visibility.Visible;
        }

        private void ShowThanks(string[] filesNotSent)
        {
            if (!IsLoaded) return; // closed while the files were going
            Mouse.OverrideCursor = null;
            _sending = false;
            ComposePanel.Visibility = Visibility.Collapsed;
            CategoryPanel.Visibility = Visibility.Collapsed;
            ErrorText.Visibility = Visibility.Collapsed;
            CharCount.Visibility = Visibility.Collapsed;
            BtnSend.Visibility = Visibility.Collapsed;
            BtnCancel.Visibility = Visibility.Collapsed;
            AttachPanel.Visibility = BtnAddFile.Visibility = Visibility.Collapsed;
            ThanksPanel.Visibility = Visibility.Visible;
            if (filesNotSent.Length > 0)
            {
                // Keep the window open so the player can read which files failed.
                FilesNotSent.Text = string.Format(
                    L("Feedback_FilesNotSent", "Your note was sent, but without: {0}. You can send files to contact@kaption.one."),
                    string.Join(", ", filesNotSent));
                FilesNotSent.Visibility = Visibility.Visible;
                return;
            }

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            timer.Tick += (_, __) =>
            {
                timer.Stop();
                if (this.IsLoaded)
                    this.Close();
            };
            timer.Start();
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (_sending)
            {
                // Cancelling closes the dialog immediately.
                // The HTTP request has its own 20 s limit.
                Mouse.OverrideCursor = null;
            }
            _closed.Cancel();
            base.OnClosing(e);
        }
    }
}
