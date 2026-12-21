using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using GI_Subtitles.Core.Config;
using GI_Subtitles.Services.Data;
using GI_Subtitles.Services.Games;
using GI_Subtitles.Services.OCR;
using GI_Subtitles.Services.Translation;
using Microsoft.Win32;

namespace GI_Subtitles.Views
{
    public partial class SettingsWindow
    {
        // Only the applied stack can decide whether a displayed line belongs to a Kaption pack.
        internal LocalSubtitlePair ActiveLocalPair { get; private set; }
        internal bool LocalIndexUnavailable { get; private set; }
        internal bool LocalReaderMismatch => ActiveLocalPair is { } pair && ReaderMustRestart(engine?.ModelName, pair.Source);
        private readonly string _startedInput = Config.Get("Input", "EN");
        private string _localPickerScope;
        private string _localFeedback;
        private MapFailure _lastLocalFailure;
        private LocalSubtitlePair _failedLocalPair;
        private bool _changingLocal;

        private bool _refreshingLanguages;

        private static readonly string UnifiedReader = OcrModelProfiles.Resolve(OcrModelProfiles.RecommendedId, "EN").ModelName;
        private static readonly string JapaneseReader = OcrModelProfiles.Resolve(OcrModelProfiles.CompatibilityId, "JP").ModelName;
        private static readonly string LatinReader = OcrModelProfiles.Resolve(OcrModelProfiles.CompatibilityId, "EN").ModelName;

        internal static bool ReaderMustRestart(string modelName, string requestedSource)
        {
            if (string.IsNullOrEmpty(modelName)) return false;
            if (LocalSourceText.RequiresV6(requestedSource)) return modelName != UnifiedReader;
            return requestedSource == "JP" ? modelName == LatinReader : modelName == JapaneseReader;
        }

        internal string LocalV6Notice => L("LocalMap_V6", "This game language requires the recommended V6 reader. Subtitles pause on the compatibility model. Choose V6 and restart or switch game language.");

        private void RefreshLocalFiles()
        {
            if (LocalFiles == null || _refreshingLanguages) return;
            var selected = LocalSubtitlePair.Selected(Game, InputLanguage);
            PackInputLabel.Visibility = PackInputPills.Visibility = PackInputHint.Visibility =
                selected == null ? Visibility.Visible : Visibility.Collapsed;
            string[] sources = LocalTextMaps.Sources(Game);
            LocalFiles.Visibility = sources.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (sources.Length == 0)
            {
                _localPickerScope = null;
                return;
            }

            string source;
            string scope = Game + "/" + InputLanguage;
            _refreshingLanguages = true;
            try
            {
                bool reset = scope != _localPickerScope;
                if (reset)
                {
                    _localPickerScope = scope;
                    _localFeedback = null;
                    LocalSource.ItemsSource = sources.Select(lang => KeyValuePair.Create(lang, HumanLang(lang))).ToArray();
                    LocalSource.SelectedValue = selected?.Source ?? (sources.Contains(InputLanguage) ? InputLanguage : "EN");
                    LocalFiles.IsExpanded = selected != null;
                }
                source = LocalSource.SelectedValue as string;
                if (reset || LocalTarget.Tag as string != source)
                {
                    string keep = selected?.Source == source ? selected?.Target : LocalTarget.SelectedValue as string;
                    string[] targets = LocalTextMaps.Targets(Game, source);
                    LocalTarget.ItemsSource = targets.Select(lang => KeyValuePair.Create(lang, HumanLang(lang))).ToArray();
                    LocalTarget.Tag = source;
                    LocalTarget.SelectedValue = targets.Contains(keep) ? keep : targets.FirstOrDefault();
                }
            }
            finally { _refreshingLanguages = false; }

            if (LocalTarget.SelectedValue is not string code) return;
            LocalLanguages.IsEnabled = LocalControls.IsEnabled = !_changingLocal;
            var saved = LocalSubtitlePair.Registered(Game, source, code);
            bool onDisk = saved != null && File.Exists(saved.FilePath());
            LocalUse.Visibility = onDisk && saved != selected ? Visibility.Visible : Visibility.Collapsed;
            LocalDisable.Visibility = selected != null ? Visibility.Visible : Visibility.Collapsed;
            LocalDisable.SetResourceReference(ContentControl.ContentProperty,
                TranslationStackBuilder.FilesPresent(GameDataPaths.GameDir(Game), InputLanguage, OutputLanguage, OutputLanguage2)
                    ? "LocalMap_Disable" : "LocalMap_Stop");
            bool installedSource = File.Exists(GameDataPaths.TextMapJson(Game, source));
            bool installedTarget = !installedSource && code == "EN" && File.Exists(GameDataPaths.TextMapJson(Game, code));
            string files = installedSource ? $"TextMap{code}.json" : installedTarget ? $"TextMap{source}.json"
                : FormatL("LocalMap_Both", "TextMap{0}.json and TextMap{1}.json", source, code);
            LocalHint.Text = FormatL("LocalMap_Intro", "Choose a folder with {0} from the same game version. Use only files you have permission to use. The index stays on this PC.", files);
            if (installedSource || installedTarget)
                LocalHint.Text += " " + FormatL("LocalMap_Installed", "Kaption already has TextMap{0}.json. Add it to the folder to use a different version.", installedSource ? source : code);
            if (GameDataUpdateService.UpstreamMirrorOf(Game) == GameDesktop.MirrorGenshin)
                LocalHint.Text += " " + L("LocalMap_Medium", "Include TextMap_Medium files when available.");
            bool needsV6 = LocalSourceText.RequiresV6(source);
            if (needsV6) LocalHint.Text += " " + LocalV6Notice;
            LocalUse.IsEnabled = LocalImport.IsEnabled = !needsV6 || !ReaderMustRestart(engine?.ModelName, source);
            LocalExactHint.Visibility = LocalSourceText.NeedsExactMatch(source) ? Visibility.Visible : Visibility.Collapsed;

            string note = "";
            if (onDisk)
            {
                note = saved == ActiveLocalPair
                    ? FormatL("LocalMap_Saved", "{0} → {1} · {2:N0} matching entries", HumanLang(source), HumanLang(code), contentDict.Count)
                    : FormatL("LocalMap_Stored", "{0} → {1} · {2:N0} stored entries", HumanLang(source), HumanLang(code), saved.Count);
                if (saved == ActiveLocalPair && !LocalReaderMismatch) note = FormatL("LocalMap_Active", "In use · {0}", note);
            }
            bool failedHere = LocalIndexUnavailable && saved != null && saved == _failedLocalPair;
            if (failedHere && _lastLocalFailure == MapFailure.Reimport)
                note = LocalError(MapFailure.Reimport, source, code);
            else if (failedHere || (saved != null && !onDisk))
                note = L("LocalMap_Unavailable", "Open Game and subtitles and import the files again or return to a Kaption pack.");
            else if (_translationRestartPending && selected != null && saved == selected)
                note = L("Dash_Status_RestartRequired", "Selected, restart required");
            LocalStatus.Text = _localFeedback ?? note;
            LocalStatus.Visibility = LocalStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private void LocalTarget_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_refreshingLanguages) return;
            _localFeedback = null;
            RefreshLocalFiles();
        }

        private async void LocalImport_Click(object sender, RoutedEventArgs e)
        {
            if (_changingLocal) return;
            var picker = new OpenFolderDialog { Title = L("LocalMap_Title", "Subtitles from local files"), AddToRecent = false };
            if (picker.ShowDialog(this) == true)
                await ChangeLocalSubtitlesAsync(picker.FolderName);
        }

        private async void LocalUse_Click(object sender, RoutedEventArgs e) => await ChangeLocalSubtitlesAsync();
        private async void LocalDisable_Click(object sender, RoutedEventArgs e) => await ChangeLocalSubtitlesAsync(disable: true);

        internal async Task ChangeLocalSubtitlesAsync(string folder = null, bool disable = false)
        {
            if (_changingLocal || LocalSource.SelectedValue is not string source || LocalTarget.SelectedValue is not string code) return;
            string game = Game, input = InputLanguage;
            string choice = _pendingPackChoice = "local/" + Guid.NewGuid().ToString("N");
            var previous = LocalSubtitlePair.Selected(game, input);
            var priorIndex = LocalSubtitlePair.Registered(game, source, code);
            LocalSubtitlePair candidate = null;
            _changingLocal = true;
            _localFeedback = L("LocalMap_Working", "Matching text by ID…");
            RefreshLocalFiles();
            try
            {
                if (disable) LocalSubtitlePair.Disable(game, input);
                else
                {
                    var pair = folder == null ? LocalSubtitlePair.Registered(game, source, code)
                        : await Task.Run(() => LocalSubtitlePair.Import(game, source, code, folder));
                    if (pair == null) throw new LocalMapException(MapFailure.Storage);
                    // Select persists immediately. Even a live switch must be safe
                    // to reopen if the player quits halfway through building the matcher.
                    try
                    {
                        while (!Dispatcher.HasShutdownStarted && game == Game && input == InputLanguage && choice == _pendingPackChoice)
                        {
                            string name = Config.Get("PlayerName", ""), packName = PackPlayerName;
                            bool NamesChanged() => name != Config.Get("PlayerName", "") || packName != PackPlayerName;
                            try { await Task.Run(() => pair.VerifyForRestart(name, packName)); }
                            catch (LocalMapException error) when (error.Reason == MapFailure.NoMatches && NamesChanged())
                            {
                                // A template without a name may now resolve. Retry the same import.
                                continue;
                            }
                            if (!NamesChanged()) break;
                        }
                    }
                    catch (LocalMapException)
                    {
                        if (folder != null) pair.DiscardIfUnused();
                        throw;
                    }
                    if (Dispatcher.HasShutdownStarted || game != Game || input != InputLanguage || choice != _pendingPackChoice)
                    {
                        if (folder != null) pair.DiscardIfUnused();
                        return;
                    }
                    // A live rebuild can still fail after verification. Keep the
                    // previous revision until its replacement has actually loaded.
                    candidate = pair;
                    pair.Select(input, retainPrevious: true);
                }
                _localFeedback = null;
                LocalIndexUnavailable = false;
                SyncTranslationPickerState();
                if (GameSwitchAwaitsRestart?.Invoke() == true || input != _startedInput)
                {
                    MarkTranslationRestartPending();
                    return;
                }
                if (disable && !FileExists())
                {
                    // There may never have been a regular pack. Do not keep painting the imported one.
                    if (IsOcrRunning?.Invoke() == true) OnToggleOCR?.Invoke();
                    ApplyStack(new BuiltStack { Dictionary = new() }, Interlocked.Increment(ref _stackGeneration),
                        CreateStackRequest(false, false, null, null));
                    _localFeedback = L("LocalMap_MissingPack", "Choose a Kaption pack below or restart to download it.");
                    if (ReaderMustRestart(engine?.ModelName, input))
                        PromptRestartForTranslationChange(TranslationRestartTag);
                    UpdateDashboardStatus();
                    return;
                }
                _localFeedback = L("Status_UpdatingSubtitles", "Updating the subtitles…");
                await ReloadTranslationAsync(TranslationReloadScope.Pack, "local subtitle selection changed");
                _localFeedback = null;
                if (candidate != null && LocalIndexUnavailable && choice == _pendingPackChoice &&
                    Game == game && InputLanguage == input && LocalSubtitlePair.Selected(game, input) == candidate)
                {
                    candidate.RestoreRegistration(priorIndex);
                    if (previous == null || !File.Exists(previous.FilePath())) LocalSubtitlePair.Disable(game, input);
                    else previous.Select(input);
                    LocalIndexUnavailable = false;
                    SyncTranslationPickerState();
                    UpdateDashboardStatus();
                    throw new LocalMapException(_lastLocalFailure);
                }
            }
            catch (LocalMapException error)
            {
                if (choice == _pendingPackChoice)
                {
                    _localFeedback = LocalError(error.Reason, source, code);
                    if (ActiveLocalPair is { } still && still.Game == game)
                        _localFeedback += " " + FormatL("LocalMap_StillActive", "{0} subtitles are still on.", HumanLang(still.Target));
                }
            }
            finally
            {
                if (_pendingPackChoice == choice) _pendingPackChoice = null;
                else _localFeedback = null;
                _changingLocal = false;
                if (!Dispatcher.HasShutdownStarted) RefreshLocalFiles();
            }
        }

        private void ShowLocalFailure(MapFailure reason, LocalSubtitlePair failed)
        {
            _failedLocalPair = failed;
            _lastLocalFailure = reason;
            LocalIndexUnavailable = true;
            Status.Content = LocalError(reason, LocalSource.SelectedValue as string, LocalTarget.SelectedValue as string);
            LocalFiles.IsExpanded = true;
            RefreshLocalFiles();
            UpdateDashboardStatus();
        }

        private static string LocalError(MapFailure reason, string source, string code) => reason switch
        {
            MapFailure.MissingSource => FormatL("LocalMap_MissingSource", "Add TextMap{0}.json to the selected folder.", source),
            MapFailure.MissingTarget => FormatL("LocalMap_MissingTarget", "There is no TextMap{0}.json in this folder.", code),
            MapFailure.Reimport => L("LocalMap_Reimport", "This index is out of date. Import both language files again."),
            MapFailure.Incomplete => L("LocalMap_Incomplete", "Use one complete file or both parts ending in _0.json and _1.json."),
            MapFailure.TooLarge => L("LocalMap_TooLarge", "The limit is 256 MiB and one million entries per language."),
            MapFailure.NoMatches => L("LocalMap_NoMatches", "No usable pairs. Choose maps for the same game and version."),
            MapFailure.Storage => L("LocalMap_Storage", "Could not read the files or save the index. Check permissions and free space."),
            MapFailure.Memory => L("LocalMap_Memory", "Close other apps to free up memory and try again."),
            _ => L("LocalMap_Invalid", "Check the JSON files and make sure they belong to the selected game.")
        };
    }
}
