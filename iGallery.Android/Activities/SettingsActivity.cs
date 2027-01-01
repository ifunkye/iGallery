using Android.App;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.AppCompat.App;
using Google.Android.Material.AppBar;
using Google.Android.Material.Button;
using Google.Android.Material.Dialog;
using Google.Android.Material.MaterialSwitch;
using Google.Android.Material.TextField;
using iGallery.Android.Services;
using iGallery.Core.Models;
using iGallery.Core.Services;

namespace iGallery.Android.Activities;

[Activity(Label = "@string/settings_title", Theme = "@style/Theme.iGallery")]
public sealed class SettingsActivity : AppCompatActivity
{
    private GalleryAppState _state = null!;
    private AppSettings _draft = null!;

    private Spinner _spinnerViewMode = null!;
    private Spinner _spinnerSourceFilter = null!;
    private Spinner _spinnerSortOrder = null!;
    private Spinner _spinnerGridColumns = null!;
    private MaterialSwitch _switchShowVideos = null!;
    private MaterialSwitch _switchShowFileNames = null!;
    private MaterialSwitch _switchShowHidden = null!;

    private Spinner _spinnerFolderFilterMode = null!;
    private TextView _txtFolderFilterSummary = null!;
    private TextView _txtPrivateFoldersSummary = null!;
    private TextView _txtFlattenedFoldersSummary = null!;
    private Spinner _spinnerSlideshowInterval = null!;
    private MaterialSwitch _switchSlideshowShuffle = null!;
    private MaterialSwitch _switchSlideshowLoop = null!;
    private readonly int[] _slideshowIntervals = [2, 3, 5, 8, 10, 15];

    private MaterialSwitch _switchServerEnabled = null!;
    private Spinner _spinnerProtocol = null!;
    private TextInputEditText _editHost = null!;
    private TextInputEditText _editPort = null!;
    private TextInputEditText _editFallbackHost = null!;
    private TextInputEditText _editFallbackPort = null!;
    private MaterialSwitch _switchPreferPrimaryHostWifiOnly = null!;
    private TextInputEditText _editRemotePath = null!;
    private TextInputEditText _editUsername = null!;
    private TextInputEditText _editPassword = null!;
    private MaterialSwitch _switchAcceptUntrusted = null!;
    private MaterialButton _btnTest = null!;
    private MaterialButton _btnBrowseRemoteDir = null!;
    private TextView _txtTestResult = null!;

    private Spinner _spinnerUploadBehavior = null!;
    private MaterialSwitch _switchWifiOnly = null!;
    private MaterialSwitch _switchVerifyBeforeDelete = null!;
    private MaterialSwitch _switchConfirmDelete = null!;
    private MaterialSwitch _switchAutoBackupEnabled = null!;
    private Spinner _spinnerAutoBackupInterval = null!;
    private TextView _txtAutoBackupFoldersSummary = null!;
    private TextView _txtCacheSize = null!;
    private readonly int[] _autoBackupIntervals = [15, 30, 60, 180, 360];

    private TextView _txtAiStatus = null!;
    private ProgressBar _progressAiAnalysis = null!;
    private TextView _txtAiProgress = null!;
    private MaterialSwitch _switchAiEnabled = null!;
    private MaterialSwitch _switchAiAutoAnalyze = null!;
    private MaterialSwitch _switchAiIncludeVideos = null!;
    private MaterialSwitch _switchAiIncludeRemote = null!;
    private Spinner _spinnerAiConfidence = null!;
    private Spinner _spinnerAiMaxTags = null!;
    private MaterialButton _btnAiAnalyzeNow = null!;
    private readonly float[] _aiConfidences = [0.05f, 0.10f, 0.12f, 0.20f, 0.30f, 0.40f];
    private readonly int[] _aiMaxTagsOptions = [3, 5, 6, 8, 10];

    private ServerProtocol _currentProtocol;
    private int _cachedTotalMediaCount;
    private long _lastAiUiTickMs;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(Resource.Layout.activity_settings);
        UiHelpers.ApplyRootSystemBarInsets(this);

        _state = GalleryAppState.Get(this);
        _draft = _state.Settings.Clone();

        var toolbar = FindViewById<MaterialToolbar>(Resource.Id.toolbar)!;
        toolbar.NavigationClick += (_, _) => Finish();

        BindViews();
        SetupSpinners();
        PopulateFromDraft();

        FindViewById<MaterialButton>(Resource.Id.btnPickFolders)!.Click += (_, _) => ShowFolderPickerDialog();
        FindViewById<MaterialButton>(Resource.Id.btnPickPrivateFolders)!.Click += (_, _) => ShowPrivateFolderPickerDialog();
        FindViewById<MaterialButton>(Resource.Id.btnPickFlattenedFolders)!.Click += (_, _) => ShowFlattenedFolderPickerDialog();
        FindViewById<MaterialButton>(Resource.Id.btnPickAutoBackupFolders)!.Click += (_, _) => ShowAutoBackupFolderPickerDialog();
        FindViewById<MaterialButton>(Resource.Id.btnTestConnection)!.Click += (_, _) => _ = TestConnectionAsync();
        _btnBrowseRemoteDir.Click += (_, _) => _ = OpenRemoteDirectoryBrowserAsync();
        FindViewById<MaterialButton>(Resource.Id.btnClearCache)!.Click += (_, _) => ClearCache();
        FindViewById<MaterialButton>(Resource.Id.btnSaveSettings)!.Click += (_, _) => SaveAndClose();

        _btnAiAnalyzeNow.Click += (_, _) => TriggerAiAnalysis(reanalyzeAll: false);
        FindViewById<MaterialButton>(Resource.Id.btnAiReanalyzeAll)!.Click += (_, _) => TriggerAiAnalysis(reanalyzeAll: true);
        FindViewById<MaterialButton>(Resource.Id.btnAiClearIndex)!.Click += (_, _) => ConfirmClearAiIndex();

        // Compute exact accessible media count off the UI thread so Settings opens instantaneously.
        _ = Task.Run(() =>
        {
            var count = _state.GetAllAccessibleMedia(includePrivate: true).Count;
            RunOnUiThread(() =>
            {
                if (IsFinishing || IsDestroyed) return;
                _cachedTotalMediaCount = count;
                UpdateAiStatusUi(_state.AiAnalyzer.LastProgress);
            });
        });
    }

    protected override void OnResume()
    {
        base.OnResume();
        _state.AiAnalyzer.ProgressChanged += OnAiProgressChanged;
        _state.AiAnalyzer.IndexLoaded += OnAiIndexLoaded;
        UpdateAiStatusUi(_state.AiAnalyzer.LastProgress);
    }

    protected override void OnPause()
    {
        base.OnPause();
        _state.AiAnalyzer.ProgressChanged -= OnAiProgressChanged;
        _state.AiAnalyzer.IndexLoaded -= OnAiIndexLoaded;
    }

    private void OnAiIndexLoaded()
    {
        RunOnUiThread(() =>
        {
            if (!IsFinishing && !IsDestroyed)
                UpdateAiStatusUi(_state.AiAnalyzer.LastProgress);
        });
    }

    private void BindViews()
    {
        _spinnerViewMode = FindViewById<Spinner>(Resource.Id.spinnerViewMode)!;
        _spinnerSourceFilter = FindViewById<Spinner>(Resource.Id.spinnerSourceFilter)!;
        _spinnerSortOrder = FindViewById<Spinner>(Resource.Id.spinnerSortOrder)!;
        _spinnerGridColumns = FindViewById<Spinner>(Resource.Id.spinnerGridColumns)!;
        _switchShowVideos = FindViewById<MaterialSwitch>(Resource.Id.switchShowVideos)!;
        _switchShowFileNames = FindViewById<MaterialSwitch>(Resource.Id.switchShowFileNames)!;
        _switchShowHidden = FindViewById<MaterialSwitch>(Resource.Id.switchShowHidden)!;

        _spinnerFolderFilterMode = FindViewById<Spinner>(Resource.Id.spinnerFolderFilterMode)!;
        _txtFolderFilterSummary = FindViewById<TextView>(Resource.Id.txtFolderFilterSummary)!;
        _txtPrivateFoldersSummary = FindViewById<TextView>(Resource.Id.txtPrivateFoldersSummary)!;
        _txtFlattenedFoldersSummary = FindViewById<TextView>(Resource.Id.txtFlattenedFoldersSummary)!;
        _spinnerSlideshowInterval = FindViewById<Spinner>(Resource.Id.spinnerSlideshowInterval)!;
        _switchSlideshowShuffle = FindViewById<MaterialSwitch>(Resource.Id.switchSlideshowShuffle)!;
        _switchSlideshowLoop = FindViewById<MaterialSwitch>(Resource.Id.switchSlideshowLoop)!;

        _switchServerEnabled = FindViewById<MaterialSwitch>(Resource.Id.switchServerEnabled)!;
        _spinnerProtocol = FindViewById<Spinner>(Resource.Id.spinnerProtocol)!;
        _editHost = FindViewById<TextInputEditText>(Resource.Id.editHost)!;
        _editPort = FindViewById<TextInputEditText>(Resource.Id.editPort)!;
        _editFallbackHost = FindViewById<TextInputEditText>(Resource.Id.editFallbackHost)!;
        _editFallbackPort = FindViewById<TextInputEditText>(Resource.Id.editFallbackPort)!;
        _switchPreferPrimaryHostWifiOnly = FindViewById<MaterialSwitch>(Resource.Id.switchPreferPrimaryHostWifiOnly)!;
        _editRemotePath = FindViewById<TextInputEditText>(Resource.Id.editRemotePath)!;
        _editUsername = FindViewById<TextInputEditText>(Resource.Id.editUsername)!;
        _editPassword = FindViewById<TextInputEditText>(Resource.Id.editPassword)!;
        _switchAcceptUntrusted = FindViewById<MaterialSwitch>(Resource.Id.switchAcceptUntrusted)!;
        _btnTest = FindViewById<MaterialButton>(Resource.Id.btnTestConnection)!;
        _btnBrowseRemoteDir = FindViewById<MaterialButton>(Resource.Id.btnBrowseRemoteDir)!;
        _txtTestResult = FindViewById<TextView>(Resource.Id.txtTestResult)!;

        _spinnerUploadBehavior = FindViewById<Spinner>(Resource.Id.spinnerUploadBehavior)!;
        _switchWifiOnly = FindViewById<MaterialSwitch>(Resource.Id.switchWifiOnly)!;
        _switchVerifyBeforeDelete = FindViewById<MaterialSwitch>(Resource.Id.switchVerifyBeforeDelete)!;
        _switchConfirmDelete = FindViewById<MaterialSwitch>(Resource.Id.switchConfirmDelete)!;
        _switchAutoBackupEnabled = FindViewById<MaterialSwitch>(Resource.Id.switchAutoBackupEnabled)!;
        _spinnerAutoBackupInterval = FindViewById<Spinner>(Resource.Id.spinnerAutoBackupInterval)!;
        _txtAutoBackupFoldersSummary = FindViewById<TextView>(Resource.Id.txtAutoBackupFoldersSummary)!;
        _txtCacheSize = FindViewById<TextView>(Resource.Id.txtCacheSize)!;

        _txtAiStatus = FindViewById<TextView>(Resource.Id.txtAiStatus)!;
        _progressAiAnalysis = FindViewById<ProgressBar>(Resource.Id.progressAiAnalysis)!;
        _txtAiProgress = FindViewById<TextView>(Resource.Id.txtAiProgress)!;
        _switchAiEnabled = FindViewById<MaterialSwitch>(Resource.Id.switchAiEnabled)!;
        _switchAiAutoAnalyze = FindViewById<MaterialSwitch>(Resource.Id.switchAiAutoAnalyze)!;
        _switchAiIncludeVideos = FindViewById<MaterialSwitch>(Resource.Id.switchAiIncludeVideos)!;
        _switchAiIncludeRemote = FindViewById<MaterialSwitch>(Resource.Id.switchAiIncludeRemote)!;
        _spinnerAiConfidence = FindViewById<Spinner>(Resource.Id.spinnerAiConfidence)!;
        _spinnerAiMaxTags = FindViewById<Spinner>(Resource.Id.spinnerAiMaxTags)!;
        _btnAiAnalyzeNow = FindViewById<MaterialButton>(Resource.Id.btnAiAnalyzeNow)!;
    }

    private void SetupSpinners()
    {
        SetSpinnerItems(_spinnerViewMode, ["Großansicht (Karten)", "Listenansicht"]);
        SetSpinnerItems(_spinnerSourceFilter, ["Lokal & Server", "Nur Lokal", "Nur Server"]);
        SetSpinnerItems(_spinnerSortOrder, [
            "Datum (Neueste zuerst)",
            "Datum (Älteste zuerst)",
            "Name (A–Z)",
            "Name (Z–A)",
            "Größe (Größte zuerst)"
        ]);
        SetSpinnerItems(_spinnerGridColumns, ["3 Spalten", "4 Spalten", "5 Spalten"]);
        SetSpinnerItems(_spinnerFolderFilterMode, [
            "Ausgewählte Verzeichnisse ausschließen (Exkludieren)",
            "Nur ausgewählte Verzeichnisse anzeigen (Inkludieren)"
        ]);
        SetSpinnerItems(_spinnerProtocol, [
            ServerConfig.GetDisplayName(ServerProtocol.Sftp),
            ServerConfig.GetDisplayName(ServerProtocol.Ftp),
            ServerConfig.GetDisplayName(ServerProtocol.FtpsExplicit),
            ServerConfig.GetDisplayName(ServerProtocol.FtpsImplicit)
        ]);
        SetSpinnerItems(_spinnerUploadBehavior, [
            "Auf Server sichern (lokal behalten)",
            "Hochladen & lokal löschen"
        ]);
        SetSpinnerItems(_spinnerAutoBackupInterval, [
            "Alle 15 Minuten",
            "Alle 30 Minuten",
            "Jede Stunde",
            "Alle 3 Stunden",
            "Alle 6 Stunden"
        ]);
        SetSpinnerItems(_spinnerSlideshowInterval, _slideshowIntervals.Select(s => $"{s} Sekunden").ToArray());
        SetSpinnerItems(_spinnerAiConfidence, ["5%", "10%", "12% (Empfohlen)", "20%", "30%", "40%"]);
        SetSpinnerItems(_spinnerAiMaxTags, ["3 Tags", "5 Tags", "6 Tags (Empfohlen)", "8 Tags", "10 Tags"]);

        _spinnerFolderFilterMode.ItemSelected += (_, _) =>
        {
            _draft.FolderFilterMode = _spinnerFolderFilterMode.SelectedItemPosition == 1
                ? FolderFilterMode.IncludeOnlySelected
                : FolderFilterMode.ExcludeSelected;
            UpdateFolderFilterSummary();
        };

        _spinnerProtocol.ItemSelected += (_, e) =>
        {
            var selected = (ServerProtocol)e.Position;
            if (selected == _currentProtocol)
                return;
            _currentProtocol = selected;
            _editPort.Text = ServerConfig.GetDefaultPort(selected).ToString();
        };
    }

    private void SetSpinnerItems(Spinner spinner, string[] items)
    {
        var adapter = new ArrayAdapter<string>(this, global::Android.Resource.Layout.SimpleSpinnerItem, items);
        adapter.SetDropDownViewResource(global::Android.Resource.Layout.SimpleSpinnerDropDownItem);
        spinner.Adapter = adapter;
    }

    private void PopulateFromDraft()
    {
        _spinnerViewMode.SetSelection(_draft.FolderViewMode == FolderViewMode.List ? 1 : 0);
        _spinnerSourceFilter.SetSelection((int)_draft.SourceFilter);
        _spinnerSortOrder.SetSelection((int)_draft.FolderSortOrder);
        _spinnerGridColumns.SetSelection(Math.Clamp(_draft.MediaGridColumns - 3, 0, 2));
        _switchShowVideos.Checked = _draft.ShowVideos;
        _switchShowFileNames.Checked = _draft.ShowFileNamesInGrid;
        _switchShowHidden.Checked = _draft.ShowHiddenFolders;

        _spinnerFolderFilterMode.SetSelection(_draft.FolderFilterMode == FolderFilterMode.IncludeOnlySelected ? 1 : 0);
        UpdateFolderFilterSummary();
        UpdatePrivateFolderSummary();
        UpdateFlattenedFolderSummary();

        var ssIdx = Array.IndexOf(_slideshowIntervals, _draft.SlideshowIntervalSeconds);
        _spinnerSlideshowInterval.SetSelection(ssIdx >= 0 ? ssIdx : 2);
        _switchSlideshowShuffle.Checked = _draft.SlideshowShuffle;
        _switchSlideshowLoop.Checked = _draft.SlideshowLoop;

        _switchServerEnabled.Checked = _draft.Server.Enabled;
        _currentProtocol = _draft.Server.Protocol;
        _spinnerProtocol.SetSelection((int)_draft.Server.Protocol);
        _editHost.Text = _draft.Server.Host;
        _editPort.Text = _draft.Server.Port.ToString();
        _editFallbackHost.Text = _draft.Server.FallbackHost;
        _editFallbackPort.Text = _draft.Server.FallbackPort > 0 ? _draft.Server.FallbackPort.ToString() : string.Empty;
        _switchPreferPrimaryHostWifiOnly.Checked = _draft.Server.PreferPrimaryHostOnWifiOnly;
        _editRemotePath.Text = _draft.Server.RemoteBasePath;
        _editUsername.Text = _draft.Server.Username;
        _editPassword.Text = _draft.Server.Password;
        _switchAcceptUntrusted.Checked = _draft.Server.AcceptUntrustedCertificates;

        _spinnerUploadBehavior.SetSelection(_draft.DefaultUploadBehavior == UploadBehavior.DeleteLocalAfterUpload ? 1 : 0);
        _switchWifiOnly.Checked = _draft.WifiOnlyUpload;
        _switchVerifyBeforeDelete.Checked = _draft.VerifyUploadBeforeLocalDelete;
        _switchConfirmDelete.Checked = _draft.ConfirmBeforeLocalDelete;
        _switchAutoBackupEnabled.Checked = _draft.AutoBackupEnabled;
        var intervalIdx = Array.IndexOf(_autoBackupIntervals, _draft.AutoBackupIntervalMinutes);
        _spinnerAutoBackupInterval.SetSelection(intervalIdx >= 0 ? intervalIdx : 1);
        UpdateAutoBackupSummary();

        _switchAiEnabled.Checked = _draft.AiAnalysisEnabled;
        _switchAiAutoAnalyze.Checked = _draft.AiAutoAnalyzeNewMedia;
        _switchAiIncludeVideos.Checked = _draft.AiIncludeVideos;
        _switchAiIncludeRemote.Checked = _draft.AiIncludeRemoteMedia;
        var confIdx = FindClosestIndex(_aiConfidences, _draft.AiMinConfidence);
        _spinnerAiConfidence.SetSelection(confIdx);
        var maxIdx = Array.IndexOf(_aiMaxTagsOptions, _draft.AiMaxTagsPerMedia);
        _spinnerAiMaxTags.SetSelection(maxIdx >= 0 ? maxIdx : 2);
        _cachedTotalMediaCount = _state.GetCachedTotalMediaCount();
        UpdateAiStatusUi(_state.AiAnalyzer.LastProgress);

        UpdateCacheLabel();
    }

    private void ReadFormIntoDraft()
    {
        _draft.FolderViewMode = _spinnerViewMode.SelectedItemPosition == 1
            ? FolderViewMode.List
            : FolderViewMode.LargeGrid;
        _draft.SourceFilter = (MediaSourceFilter)_spinnerSourceFilter.SelectedItemPosition;
        _draft.FolderSortOrder = (SortOrder)_spinnerSortOrder.SelectedItemPosition;
        _draft.MediaGridColumns = _spinnerGridColumns.SelectedItemPosition + 3;
        _draft.ShowVideos = _switchShowVideos.Checked;
        _draft.ShowFileNamesInGrid = _switchShowFileNames.Checked;
        _draft.ShowHiddenFolders = _switchShowHidden.Checked;
        _draft.FolderFilterMode = _spinnerFolderFilterMode.SelectedItemPosition == 1
            ? FolderFilterMode.IncludeOnlySelected
            : FolderFilterMode.ExcludeSelected;
        var ssPos = _spinnerSlideshowInterval.SelectedItemPosition;
        _draft.SlideshowIntervalSeconds = ssPos >= 0 && ssPos < _slideshowIntervals.Length ? _slideshowIntervals[ssPos] : 5;
        _draft.SlideshowShuffle = _switchSlideshowShuffle.Checked;
        _draft.SlideshowLoop = _switchSlideshowLoop.Checked;

        _draft.Server.Enabled = _switchServerEnabled.Checked;
        _draft.Server.Protocol = (ServerProtocol)_spinnerProtocol.SelectedItemPosition;
        _draft.Server.Host = _editHost.Text?.Trim() ?? string.Empty;
        _draft.Server.Port = int.TryParse(_editPort.Text?.Trim(), out var port) && port is > 0 and <= 65535
            ? port
            : ServerConfig.GetDefaultPort(_draft.Server.Protocol);
        _draft.Server.FallbackHost = _editFallbackHost.Text?.Trim() ?? string.Empty;
        _draft.Server.FallbackPort = int.TryParse(_editFallbackPort.Text?.Trim(), out var fbPort) && fbPort is > 0 and <= 65535
            ? fbPort
            : 0;
        _draft.Server.PreferPrimaryHostOnWifiOnly = _switchPreferPrimaryHostWifiOnly.Checked;
        _draft.Server.RemoteBasePath = MediaFileHelper.NormalizeRemoteBasePath(_editRemotePath.Text);
        _draft.Server.Username = _editUsername.Text?.Trim() ?? string.Empty;
        _draft.Server.Password = _editPassword.Text ?? string.Empty;
        _draft.Server.AcceptUntrustedCertificates = _switchAcceptUntrusted.Checked;

        _draft.DefaultUploadBehavior = _spinnerUploadBehavior.SelectedItemPosition == 1
            ? UploadBehavior.DeleteLocalAfterUpload
            : UploadBehavior.KeepLocal;
        _draft.WifiOnlyUpload = _switchWifiOnly.Checked;
        _draft.VerifyUploadBeforeLocalDelete = _switchVerifyBeforeDelete.Checked;
        _draft.ConfirmBeforeLocalDelete = _switchConfirmDelete.Checked;
        _draft.AutoBackupEnabled = _switchAutoBackupEnabled.Checked;
        var idx = _spinnerAutoBackupInterval.SelectedItemPosition;
        _draft.AutoBackupIntervalMinutes = idx >= 0 && idx < _autoBackupIntervals.Length
            ? _autoBackupIntervals[idx]
            : 30;

        _draft.AiAnalysisEnabled = _switchAiEnabled.Checked;
        _draft.AiAutoAnalyzeNewMedia = _switchAiAutoAnalyze.Checked;
        _draft.AiIncludeVideos = _switchAiIncludeVideos.Checked;
        _draft.AiIncludeRemoteMedia = _switchAiIncludeRemote.Checked;
        var cIdx = _spinnerAiConfidence.SelectedItemPosition;
        _draft.AiMinConfidence = cIdx >= 0 && cIdx < _aiConfidences.Length ? _aiConfidences[cIdx] : 0.12f;
        var mIdx = _spinnerAiMaxTags.SelectedItemPosition;
        _draft.AiMaxTagsPerMedia = mIdx >= 0 && mIdx < _aiMaxTagsOptions.Length ? _aiMaxTagsOptions[mIdx] : 6;
    }

    private void UpdateFolderFilterSummary()
    {
        var list = _draft.FolderFilterMode == FolderFilterMode.IncludeOnlySelected
            ? _draft.IncludedFolders
            : _draft.ExcludedFolders;

        if (list.Count == 0)
        {
            _txtFolderFilterSummary.Text = _draft.FolderFilterMode == FolderFilterMode.IncludeOnlySelected
                ? "Keine Einschränkung aktiv (alle Verzeichnisse sichtbar)"
                : "Keine Verzeichnisse ausgeschlossen";
        }
        else
        {
            var verb = _draft.FolderFilterMode == FolderFilterMode.IncludeOnlySelected
                ? "Nur sichtbar"
                : "Ausgeschlossen";
            _txtFolderFilterSummary.Text = $"{verb} ({list.Count}): {string.Join(", ", list)}";
        }
    }

    private void ShowFolderPickerDialog()
    {
        var activeList = _draft.FolderFilterMode == FolderFilterMode.IncludeOnlySelected
            ? _draft.IncludedFolders
            : _draft.ExcludedFolders;
        var title = _draft.FolderFilterMode == FolderFilterMode.IncludeOnlySelected
            ? "Sichtbare Verzeichnisse wählen"
            : "Auszuschließende Verzeichnisse wählen";

        ShowAsyncMultiChoiceFolderDialog(
            title,
            "Noch keine Verzeichnisse gefunden.",
            () => _state.GetAllDiscoveredFolderNames(),
            activeList,
            UpdateFolderFilterSummary);
    }

    private void ShowAsyncMultiChoiceFolderDialog(
        string title,
        string emptyMessage,
        Func<List<string>> discoverFolders,
        List<string> targetList,
        Action onUpdated)
    {
        var savedCopy = targetList.ToList();
        _ = Task.Run(() =>
        {
            var allFolders = discoverFolders();
            foreach (var saved in savedCopy)
            {
                if (!allFolders.Any(f => f.Equals(saved, StringComparison.OrdinalIgnoreCase)))
                    allFolders.Add(saved);
            }
            allFolders.Sort(StringComparer.OrdinalIgnoreCase);

            var checkedFlags = allFolders
                .Select(f => savedCopy.Any(a => a.Equals(f, StringComparison.OrdinalIgnoreCase)))
                .ToArray();

            RunOnUiThread(() =>
            {
                if (IsFinishing || IsDestroyed) return;
                if (allFolders.Count == 0)
                {
                    Toast.MakeText(this, emptyMessage, ToastLength.Short)?.Show();
                    return;
                }

                new MaterialAlertDialogBuilder(this)
                    .SetTitle(title)
                    .SetMultiChoiceItems(allFolders.ToArray(), checkedFlags, (_, e) =>
                    {
                        checkedFlags[e.Which] = e.IsChecked;
                    })
                    .SetPositiveButton("Übernehmen", (_, _) =>
                    {
                        targetList.Clear();
                        for (var i = 0; i < allFolders.Count; i++)
                        {
                            if (checkedFlags[i])
                                targetList.Add(allFolders[i]);
                        }
                        onUpdated();
                    })
                    .SetNegativeButton("Abbrechen", (_, _) => { })
                    .Show();
            });
        });
    }

    private async Task TestConnectionAsync()
    {
        ReadFormIntoDraft();
        if ((string.IsNullOrWhiteSpace(_draft.Server.Host) && string.IsNullOrWhiteSpace(_draft.Server.FallbackHost)) || string.IsNullOrWhiteSpace(_draft.Server.Username))
        {
            ShowTestResult(false, "Bitte Host und Benutzername angeben.");
            return;
        }

        _btnTest.Enabled = false;
        _btnTest.Text = "Teste Verbindung…";
        _txtTestResult.Visibility = ViewStates.Gone;

        try
        {
            await using var client = RemoteStorageClientFactory.Create(_draft.Server);
            var (ok, msg) = await client.TestConnectionAsync();
            RunOnUiThread(() =>
            {
                ShowTestResult(ok, ok ? $"{msg}\nTippe darunter auf „Hauptverzeichnis auf Server wählen…“, um deinen Zielordner festzulegen." : msg);
            });
        }
        catch (Exception ex)
        {
            RunOnUiThread(() => ShowTestResult(false, $"Fehler: {ex.Message}"));
        }
        finally
        {
            RunOnUiThread(() =>
            {
                _btnTest.Enabled = true;
                _btnTest.Text = "Verbindung testen";
            });
        }
    }

    private async Task OpenRemoteDirectoryBrowserAsync()
    {
        ReadFormIntoDraft();
        if ((string.IsNullOrWhiteSpace(_draft.Server.Host) && string.IsNullOrWhiteSpace(_draft.Server.FallbackHost)) || string.IsNullOrWhiteSpace(_draft.Server.Username))
        {
            ShowTestResult(false, "Bitte gib zuerst Host und Benutzername ein.");
            return;
        }

        _btnBrowseRemoteDir.Enabled = false;
        _btnBrowseRemoteDir.Text = "Verbinde mit Server…";

        IRemoteStorageClient? client = null;
        try
        {
            client = RemoteStorageClientFactory.Create(_draft.Server);
            var startPath = MediaFileHelper.NormalizeRemoteBasePath(_draft.Server.RemoteBasePath);
            IReadOnlyList<RemoteDirectoryInfo> initialDirs;
            try
            {
                initialDirs = await client.ListDirectoriesAtPathAsync(startPath);
                if (initialDirs.Count == 0 && startPath != "/")
                {
                    var rootDirs = await client.ListDirectoriesAtPathAsync("/");
                    if (rootDirs.Count > 0)
                    {
                        startPath = "/";
                        initialDirs = rootDirs;
                    }
                }
            }
            catch
            {
                startPath = "/";
                initialDirs = await client.ListDirectoriesAtPathAsync("/");
            }

            var browserClient = client;
            client = null; // Ownership transferred to dialog dismiss handler.
            RunOnUiThread(() => ShowRemoteDirectoryDialog(browserClient, startPath, initialDirs));
        }
        catch (Exception ex)
        {
            if (client is not null)
                await client.DisposeAsync();
            RunOnUiThread(() => ShowTestResult(false, $"Verzeichnisse konnten nicht geladen werden: {ex.Message}"));
        }
        finally
        {
            RunOnUiThread(() =>
            {
                _btnBrowseRemoteDir.Enabled = true;
                _btnBrowseRemoteDir.Text = "Hauptverzeichnis auf Server wählen…";
            });
        }
    }

    private void ShowRemoteDirectoryDialog(
        IRemoteStorageClient client,
        string initialPath,
        IReadOnlyList<RemoteDirectoryInfo> initialDirs)
    {
        var currentPath = initialPath;
        var rowPaths = new List<string>();
        var rowLabels = new List<string>();

        var container = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical
        };
        var pad = UiHelpers.Dp(this, 16);
        container.SetPadding(pad, UiHelpers.Dp(this, 12), pad, 0);

        var txtPath = new TextView(this)
        {
            Text = $"Aktueller Pfad: {currentPath}",
            TextSize = 13f
        };
        txtPath.SetTextColor(Color.ParseColor("#4FD1C5"));

        var txtHint = new TextView(this)
        {
            Text = "Unterverzeichnisse (z. B. Camera, Screenshots) werden automatisch darin angelegt.",
            TextSize = 11f
        };
        txtHint.SetTextColor(Color.ParseColor("#94A3B8"));
        txtHint.SetPadding(0, UiHelpers.Dp(this, 2), 0, UiHelpers.Dp(this, 8));

        var progressBar = new ProgressBar(this)
        {
            Indeterminate = true,
            Visibility = ViewStates.Gone
        };

        var listView = new ListView(this);
        var listParams = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            UiHelpers.Dp(this, 280));

        var adapter = new ArrayAdapter<string>(this, global::Android.Resource.Layout.SimpleListItem1, rowLabels);
        listView.Adapter = adapter;

        container.AddView(txtPath);
        container.AddView(txtHint);
        container.AddView(progressBar);
        container.AddView(listView, listParams);

        void BindRows(string path, IReadOnlyList<RemoteDirectoryInfo> dirs)
        {
            currentPath = path;
            txtPath.Text = $"Aktueller Pfad: {currentPath}";
            rowPaths.Clear();
            rowLabels.Clear();

            if (currentPath != "/")
            {
                rowPaths.Add(MediaFileHelper.GetParentRemotePath(currentPath));
                rowLabels.Add("⬆  .. (Übergeordneter Ordner)");
            }

            foreach (var dir in dirs)
            {
                rowPaths.Add(dir.RemotePath);
                rowLabels.Add($"📁  {dir.Name}");
            }

            adapter.NotifyDataSetChanged();
        }

        async Task NavigateToAsync(string targetPath)
        {
            RunOnUiThread(() =>
            {
                progressBar.Visibility = ViewStates.Visible;
                listView.Enabled = false;
            });

            try
            {
                var dirs = await client.ListDirectoriesAtPathAsync(targetPath);
                RunOnUiThread(() => BindRows(targetPath, dirs));
            }
            catch (Exception ex)
            {
                RunOnUiThread(() =>
                    Toast.MakeText(this, $"Fehler beim Öffnen: {ex.Message}", ToastLength.Long)?.Show());
            }
            finally
            {
                RunOnUiThread(() =>
                {
                    progressBar.Visibility = ViewStates.Gone;
                    listView.Enabled = true;
                });
            }
        }

        listView.ItemClick += (_, e) =>
        {
            if (e.Position >= 0 && e.Position < rowPaths.Count)
                _ = NavigateToAsync(rowPaths[e.Position]);
        };

        BindRows(initialPath, initialDirs);

        var dialog = new MaterialAlertDialogBuilder(this)
            .SetTitle("Hauptverzeichnis wählen")
            .SetView(container)
            .SetPositiveButton("Diesen Ordner wählen", (s, e) =>
            {
                _draft.Server.RemoteBasePath = currentPath;
                _editRemotePath.Text = currentPath;
                ShowTestResult(true, $"Hauptverzeichnis ausgewählt: '{currentPath}'. Bilder werden darin in Unterverzeichnissen abgelegt.");
            })
            .SetNeutralButton("Neuer Ordner", (s, e) => { })
            .SetNegativeButton("Abbrechen", (s, e) => { })
            .Create()!;

        var keepClientAlive = false;
        dialog.DismissEvent += (_, _) =>
        {
            if (!keepClientAlive)
                _ = client.DisposeAsync();
        };

        dialog.Show();

        // Override neutral button so creating a folder re-opens the browser seamlessly at the new path.
        var neutralBtn = dialog.GetButton((int)global::Android.Content.DialogButtonType.Neutral);
        if (neutralBtn is not null)
        {
            neutralBtn.Click += (_, _) =>
            {
                keepClientAlive = true;
                dialog.Dismiss();

                var input = new EditText(this)
                {
                    Hint = "Ordnername (z. B. iGallery)"
                };
                input.SetTextColor(Color.ParseColor("#F1F5F9"));
                input.SetHintTextColor(Color.ParseColor("#94A3B8"));
                var inputWrap = new FrameLayout(this);
                inputWrap.SetPadding(UiHelpers.Dp(this, 20), UiHelpers.Dp(this, 8), UiHelpers.Dp(this, 20), 0);
                inputWrap.AddView(input);

                new MaterialAlertDialogBuilder(this)
                    .SetTitle($"Neuer Ordner in {currentPath}")
                    .SetView(inputWrap)
                    .SetPositiveButton("Erstellen", async (_, _) =>
                    {
                        var folderName = input.Text?.Trim();
                        try
                        {
                            if (!string.IsNullOrWhiteSpace(folderName))
                            {
                                var newPath = MediaFileHelper.CombineRemotePath(currentPath, folderName);
                                await client.CreateDirectoryAtPathAsync(newPath);
                                var nextDirs = await client.ListDirectoriesAtPathAsync(newPath);
                                RunOnUiThread(() =>
                                {
                                    if (!IsFinishing && !IsDestroyed)
                                        ShowRemoteDirectoryDialog(client, newPath, nextDirs);
                                });
                                return;
                            }

                            var dirsNow = await client.ListDirectoriesAtPathAsync(currentPath);
                            RunOnUiThread(() =>
                            {
                                if (!IsFinishing && !IsDestroyed)
                                    ShowRemoteDirectoryDialog(client, currentPath, dirsNow);
                            });
                        }
                        catch (Exception ex)
                        {
                            try
                            {
                                var dirsNow = await client.ListDirectoriesAtPathAsync(currentPath);
                                RunOnUiThread(() =>
                                {
                                    if (IsFinishing || IsDestroyed) return;
                                    Toast.MakeText(this, $"Ordner-Fehler: {ex.Message}", ToastLength.Long)?.Show();
                                    ShowRemoteDirectoryDialog(client, currentPath, dirsNow);
                                });
                            }
                            catch
                            {
                                RunOnUiThread(() =>
                                {
                                    if (!IsFinishing && !IsDestroyed)
                                        Toast.MakeText(this, $"Ordner-Fehler: {ex.Message}", ToastLength.Long)?.Show();
                                });
                                try { await client.DisposeAsync(); } catch { }
                            }
                        }
                    })
                    .SetNegativeButton("Abbrechen", async (_, _) =>
                    {
                        try
                        {
                            var dirsNow = await client.ListDirectoriesAtPathAsync(currentPath);
                            RunOnUiThread(() =>
                            {
                                if (!IsFinishing && !IsDestroyed)
                                    ShowRemoteDirectoryDialog(client, currentPath, dirsNow);
                            });
                        }
                        catch
                        {
                            try { await client.DisposeAsync(); } catch { }
                        }
                    })
                    .Show();
            };
        }
    }

    private void ShowTestResult(bool success, string message)
    {
        _txtTestResult.Visibility = ViewStates.Visible;
        _txtTestResult.Text = message;
        if (success)
        {
            _txtTestResult.SetBackgroundColor(Color.ParseColor("#123432"));
            _txtTestResult.SetTextColor(Color.ParseColor("#4FD1C5"));
        }
        else
        {
            _txtTestResult.SetBackgroundColor(Color.ParseColor("#3B171A"));
            _txtTestResult.SetTextColor(Color.ParseColor("#F87171"));
        }
    }

    private void UpdateCacheLabel()
    {
        _txtCacheSize.Text = "Cache: wird berechnet…";
        _ = Task.Run(() =>
        {
            var bytes = _state.Thumbnails.GetCacheSizeBytes();
            RunOnUiThread(() =>
            {
                if (!IsFinishing && !IsDestroyed)
                    _txtCacheSize.Text = $"Cache: {MediaFileHelper.FormatBytes(bytes)}";
            });
        });
    }

    private void ClearCache()
    {
        _txtCacheSize.Text = "Cache: wird geleert…";
        _ = Task.Run(() =>
        {
            _state.Thumbnails.ClearCache();
            RunOnUiThread(() =>
            {
                if (IsFinishing || IsDestroyed) return;
                UpdateCacheLabel();
                Toast.MakeText(this, "Cache geleert.", ToastLength.Short)?.Show();
            });
        });
    }

    private void UpdatePrivateFolderSummary()
    {
        if (_draft.PrivateFolders.Count == 0)
            _txtPrivateFoldersSummary.Text = "Keine privaten Verzeichnisse";
        else
            _txtPrivateFoldersSummary.Text = $"Privat ({_draft.PrivateFolders.Count}): {string.Join(", ", _draft.PrivateFolders)}";
    }

    private void UpdateFlattenedFolderSummary()
    {
        if (_draft.FlattenedParentFolders.Count == 0)
            _txtFlattenedFoldersSummary.Text = "Keine ignorierten Oberverzeichnisse";
        else
            _txtFlattenedFoldersSummary.Text = $"Nur Unterordner anzeigen für ({_draft.FlattenedParentFolders.Count}): {string.Join(", ", _draft.FlattenedParentFolders)}";
    }

    private void ShowFlattenedFolderPickerDialog() =>
        ShowAsyncMultiChoiceFolderDialog(
            "Oberverzeichnisse ignorieren",
            "Keine Verzeichnisse mit Unterordnern gefunden.",
            () => _state.GetAllParentFoldersWithSubfolders(),
            _draft.FlattenedParentFolders,
            UpdateFlattenedFolderSummary);

    private void ShowPrivateFolderPickerDialog() =>
        ShowAsyncMultiChoiceFolderDialog(
            "Private Verzeichnisse wählen",
            "Noch keine Verzeichnisse gefunden.",
            () => _state.GetAllDiscoveredFolderNames(),
            _draft.PrivateFolders,
            UpdatePrivateFolderSummary);

    private void UpdateAutoBackupSummary()
    {
        if (_draft.AutoBackupFolders.Count == 0)
        {
            _txtAutoBackupFoldersSummary.Text = "Keine Verzeichnisse für Auto-Sicherung gewählt";
        }
        else
        {
            _txtAutoBackupFoldersSummary.Text = $"Auto-Sicherung ({_draft.AutoBackupFolders.Count}): {string.Join(", ", _draft.AutoBackupFolders)}";
        }
    }

    private void ShowAutoBackupFolderPickerDialog() =>
        ShowAsyncMultiChoiceFolderDialog(
            "Verzeichnisse für Auto-Sicherung",
            "Noch keine Verzeichnisse gefunden.",
            () => _state.GetAllDiscoveredFolderNames(),
            _draft.AutoBackupFolders,
            UpdateAutoBackupSummary);

    private static int FindClosestIndex(float[] values, float target)
    {
        var best = 0;
        var bestDiff = float.MaxValue;
        for (var i = 0; i < values.Length; i++)
        {
            var diff = MathF.Abs(values[i] - target);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = i;
            }
        }
        return best;
    }

    private void OnAiProgressChanged(AiAnalysisProgress progress)
    {
        var now = System.Environment.TickCount64;
        if (progress.IsRunning && now - Interlocked.Read(ref _lastAiUiTickMs) < 150)
            return;
        Interlocked.Exchange(ref _lastAiUiTickMs, now);
        RunOnUiThread(() =>
        {
            if (!IsFinishing && !IsDestroyed)
                UpdateAiStatusUi(progress);
        });
    }

    private void UpdateAiStatusUi(AiAnalysisProgress progress)
    {
        var totalMedia = _cachedTotalMediaCount > 0 ? _cachedTotalMediaCount : _state.GetCachedTotalMediaCount();
        var analyzed = _state.AiAnalyzer.AnalyzedCount;
        var last = _state.AiAnalyzer.LastAnalyzedUtc;
        var lastText = last.HasValue ? UiHelpers.FormatDateTime(last.Value) : "noch nie";

        _txtAiStatus.Text = $"Modell: {LocalAiAnalyzerService.ModelDisplayName}\nIndex: {analyzed} / {totalMedia} Medien · Zuletzt: {lastText}";

        if (progress.IsRunning)
        {
            _progressAiAnalysis.Visibility = ViewStates.Visible;
            _progressAiAnalysis.Max = Math.Max(1, progress.Total);
            _progressAiAnalysis.Progress = progress.Processed;
            _txtAiProgress.Visibility = ViewStates.Visible;
            _txtAiProgress.Text = $"Analysiere {progress.Processed}/{progress.Total}: {progress.CurrentFileName} (OK: {progress.AnalyzedCount}, Fehler: {progress.FailedCount})";
            _btnAiAnalyzeNow.Text = "Analyse stoppen";
        }
        else
        {
            _progressAiAnalysis.Visibility = ViewStates.Gone;
            if (progress.Total > 0)
            {
                _txtAiProgress.Visibility = ViewStates.Visible;
                _txtAiProgress.Text = $"Abgeschlossen: {progress.AnalyzedCount} analysiert, {progress.FailedCount} übersprungen/Fehler.";
            }
            else
            {
                _txtAiProgress.Visibility = ViewStates.Gone;
            }
            _btnAiAnalyzeNow.Text = "Neue Medien analysieren";
        }
    }

    private void TriggerAiAnalysis(bool reanalyzeAll)
    {
        if (_state.AiAnalyzer.IsBatchRunning)
        {
            _state.AiAnalyzer.CancelBatchAnalysis();
            return;
        }

        ReadFormIntoDraft();
        _state.Settings = _draft.Clone();
        _state.SaveSettings();

        if (!_state.Settings.AiAnalysisEnabled)
        {
            Toast.MakeText(this, "Bitte zuerst „Lokale KI-Analyse aktivieren“ einschalten.", ToastLength.Short)?.Show();
            return;
        }

        _btnAiAnalyzeNow.Enabled = false;
        _ = Task.Run(() =>
        {
            var media = _state.GetAllAccessibleMedia(includePrivate: true);
            var started = _state.AiAnalyzer.StartBatchAnalysis(media, reanalyzeAll);
            RunOnUiThread(() =>
            {
                if (IsFinishing || IsDestroyed) return;
                _btnAiAnalyzeNow.Enabled = true;
                _cachedTotalMediaCount = media.Count;
                if (!started)
                    Toast.MakeText(this, "Keine passenden Medien zur Analyse gefunden.", ToastLength.Short)?.Show();
                else
                    UpdateAiStatusUi(_state.AiAnalyzer.LastProgress);
            });
        });
    }

    private void ConfirmClearAiIndex()
    {
        new MaterialAlertDialogBuilder(this)
            .SetTitle("KI-Index leeren?")
            .SetMessage("Alle lokal erkannten KI-Tags werden gelöscht. Deine Fotos und Videos bleiben unverändert.")
            .SetPositiveButton("Leeren", (_, _) =>
            {
                _state.AiAnalyzer.ClearAllAnalyses();
                UpdateAiStatusUi(new AiAnalysisProgress());
                Toast.MakeText(this, "KI-Index geleert.", ToastLength.Short)?.Show();
            })
            .SetNegativeButton("Abbrechen", (_, _) => { })
            .Show();
    }

    private void SaveAndClose()
    {
        ReadFormIntoDraft();
        _state.Settings = _draft.Clone();
        _state.SaveSettings(allowClearPassword: true);
        _state.InvalidateMergedSnapshot();
        AutoBackupScheduler.ScheduleOrCancel(this, _state.Settings);
        Toast.MakeText(this, "Einstellungen gespeichert.", ToastLength.Short)?.Show();
        Finish();
    }
}
