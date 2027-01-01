using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.AppCompat.App;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using AndroidX.RecyclerView.Widget;
using AndroidX.SwipeRefreshLayout.Widget;
using Google.Android.Material.AppBar;
using Google.Android.Material.Button;
using Google.Android.Material.Chip;
using Google.Android.Material.Dialog;
using iGallery.Android.Adapters;
using iGallery.Android.Services;
using iGallery.Core.Models;
using PopupMenu = AndroidX.AppCompat.Widget.PopupMenu;

namespace iGallery.Android.Activities;

[Activity(Label = "@string/app_name", MainLauncher = true, Exported = true, Theme = "@style/Theme.iGallery")]
public sealed class MainActivity : AppCompatActivity
{
    private const int RequestMediaPermissions = 1001;
    private const int RequestDeletePending = 1002;

    private GalleryAppState _state = null!;
    private MaterialToolbar _toolbar = null!;
    private ChipGroup _sourceChipGroup = null!;
    private Chip _chipBoth = null!;
    private Chip _chipLocal = null!;
    private Chip _chipRemote = null!;
    private Chip _chipFavoritesOnly = null!;
    private TextView _txtBanner = null!;
    private LinearLayout _uploadStatusBar = null!;
    private ImageView _imgUploadAnim = null!;
    private TextView _txtUploadStatus = null!;
    private SwipeRefreshLayout _swipeRefresh = null!;
    private RecyclerView _recyclerFolders = null!;
    private LinearLayout _emptyContainer = null!;
    private TextView _txtEmpty = null!;
    private MaterialButton _btnGrantPermission = null!;
    private View _folderSelectionBar = null!;
    private FolderAdapter _adapter = null!;

    private bool _suppressChipCallback;
    private bool _hadAllFilesAccess;
    private bool _bannerOpensAllFilesSettings;
    private bool _hasRequestedPermissionsThisSession;
    private int _refreshVersion;
    private FolderViewMode? _appliedViewMode;
    private List<MediaItem> _pendingDeleteItems = new();

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(Resource.Layout.activity_main);
        UiHelpers.ApplyRootSystemBarInsets(this);

        _state = GalleryAppState.Get(this);

        _toolbar = FindViewById<MaterialToolbar>(Resource.Id.toolbar)!;
        _sourceChipGroup = FindViewById<ChipGroup>(Resource.Id.sourceChipGroup)!;
        _chipBoth = FindViewById<Chip>(Resource.Id.chipSourceBoth)!;
        _chipLocal = FindViewById<Chip>(Resource.Id.chipSourceLocal)!;
        _chipRemote = FindViewById<Chip>(Resource.Id.chipSourceRemote)!;
        _chipFavoritesOnly = FindViewById<Chip>(Resource.Id.chipFavoritesOnly)!;
        _txtBanner = FindViewById<TextView>(Resource.Id.txtBanner)!;
        _uploadStatusBar = FindViewById<LinearLayout>(Resource.Id.uploadStatusBar)!;
        _imgUploadAnim = FindViewById<ImageView>(Resource.Id.imgUploadAnim)!;
        _txtUploadStatus = FindViewById<TextView>(Resource.Id.txtUploadStatus)!;
        FindViewById<MaterialButton>(Resource.Id.btnCancelUpload)!.Click += (_, _) =>
            BackgroundBackupManager.Instance.CancelAll();
        _swipeRefresh = FindViewById<SwipeRefreshLayout>(Resource.Id.swipeRefresh)!;
        _recyclerFolders = FindViewById<RecyclerView>(Resource.Id.recyclerFolders)!;
        _emptyContainer = FindViewById<LinearLayout>(Resource.Id.emptyContainer)!;
        _txtEmpty = FindViewById<TextView>(Resource.Id.txtEmpty)!;
        _btnGrantPermission = FindViewById<MaterialButton>(Resource.Id.btnGrantPermission)!;
        _folderSelectionBar = FindViewById<View>(Resource.Id.folderSelectionBar)!;

        SetSupportActionBar(_toolbar);

        _adapter = new FolderAdapter(_state.Thumbnails)
        {
            FolderClicked = OpenFolder,
            FolderMoreClicked = ShowFolderMenu,
            SelectionChanged = OnFolderSelectionChanged
        };
        if (_recyclerFolders.GetItemAnimator() is SimpleItemAnimator sa)
            sa.SupportsChangeAnimations = false;
        _recyclerFolders.HasFixedSize = true;
        _recyclerFolders.SetItemViewCacheSize(16);
        _recyclerFolders.SetAdapter(_adapter);

        FindViewById<MaterialButton>(Resource.Id.btnFolderSelBackup)!.Click += (_, _) =>
        {
            var items = _adapter.GetSelectedFolders().SelectMany(f => f.Items).ToList();
            _adapter.ClearSelection();
            _ = UiHelpers.StartBackgroundUploadAsync(this, items, UploadBehavior.KeepLocal);
        };
        FindViewById<MaterialButton>(Resource.Id.btnFolderSelDownload)!.Click += (_, _) =>
        {
            var folders = _adapter.GetSelectedFolders().Where(f => f.RemoteCount > 0).ToList();
            if (folders.Count == 0)
            {
                Toast.MakeText(this, "Keine Server-Dateien in den ausgewählten Ordnern.", ToastLength.Short)?.Show();
                return;
            }
            _adapter.ClearSelection();
            RemoteDownloadHelper.ShowDownloadFoldersDialog(this, _state, folders, ApplyFolderLayout);
        };
        FindViewById<MaterialButton>(Resource.Id.btnFolderSelUploadDel)!.Click += (_, _) =>
        {
            var items = _adapter.GetSelectedFolders().SelectMany(f => f.Items).ToList();
            _adapter.ClearSelection();
            _ = UiHelpers.StartBackgroundUploadAsync(this, items, UploadBehavior.DeleteLocalAfterUpload);
        };
        FindViewById<MaterialButton>(Resource.Id.btnFolderSelAutoSync)!.Click += (_, _) =>
        {
            var sel = _adapter.GetSelectedFolders().Select(f => f.FullPath).ToList();
            if (sel.Count == 0) return;
            var allEnabled = sel.All(p => _state.Settings.AutoBackupFolders.Any(a => a.Equals(p, StringComparison.OrdinalIgnoreCase)));
            _state.ApplyBatchAutoBackup(sel, !allEnabled);
            AutoBackupScheduler.ScheduleOrCancel(this, _state.Settings);
            _adapter.ClearSelection();
            Toast.MakeText(this, !allEnabled ? $"Auto-Sync für {sel.Count} Ordner aktiviert." : $"Auto-Sync für {sel.Count} Ordner deaktiviert.", ToastLength.Short)?.Show();
        };
        FindViewById<MaterialButton>(Resource.Id.btnFolderSelPrivate)!.Click += (_, _) =>
        {
            var sel = _adapter.GetSelectedFolders().Select(f => f.FullPath).ToList();
            if (sel.Count == 0) return;
            var makePrivate = !_state.IsPrivateMode;
            _state.ApplyBatchPrivate(sel, makePrivate);
            _adapter.ClearSelection();
            ApplyFolderLayout();
            Toast.MakeText(this, makePrivate ? $"{sel.Count} Ordner als privat markiert." : $"{sel.Count} Ordner aus Privat entfernt.", ToastLength.Short)?.Show();
        };
        FindViewById<MaterialButton>(Resource.Id.btnFolderSelExclude)!.Click += (_, _) =>
        {
            var sel = _adapter.GetSelectedFolders().Select(f => f.FullPath).ToList();
            if (sel.Count == 0) return;
            new MaterialAlertDialogBuilder(this)
                .SetTitle($"{sel.Count} Verzeichnisse ausblenden?")
                .SetMessage("Die ausgewählten Verzeichnisse werden ausgeblendet und können jederzeit in den Einstellungen wieder eingeblendet werden.")
                .SetPositiveButton("Ausblenden", (_, _) =>
                {
                    _state.ApplyBatchExclude(sel);
                    _adapter.ClearSelection();
                    ApplyFolderLayout();
                })
                .SetNegativeButton("Abbrechen", (_, _) => { })
                .Show();
        };
        FindViewById<MaterialButton>(Resource.Id.btnFolderSelDone)!.Click += (_, _) => _adapter.ClearSelection();

        _swipeRefresh.SetColorSchemeResources(Resource.Color.accent_primary, Resource.Color.accent_synced);
        _swipeRefresh.Refresh += (_, _) => _ = RefreshAsync(includeRemote: true, forceRemote: true);

        _sourceChipGroup.CheckedStateChange += (_, _) =>
        {
            if (_suppressChipCallback) return;
            var next = _chipLocal.Checked
                ? MediaSourceFilter.LocalOnly
                : _chipRemote.Checked
                    ? MediaSourceFilter.RemoteOnly
                    : MediaSourceFilter.LocalAndRemote;

            if (_state.Settings.SourceFilter != next)
            {
                _state.Settings.SourceFilter = next;
                _state.SaveSettings();
                if (next != MediaSourceFilter.LocalOnly && _state.RemoteFiles.Count == 0 && _state.Settings.Server.IsConfigured)
                {
                    _ = RefreshAsync(includeRemote: true);
                }
                else
                {
                    _state.RebuildFolders();
                    ApplyFolderLayout();
                }
            }
        };

        _btnGrantPermission.Click += (_, _) => RequestStoragePermissions();

        _txtBanner.Click += (_, _) =>
        {
            if (!_bannerOpensAllFilesSettings) return;
            try
            {
                if (Build.VERSION.SdkInt >= BuildVersionCodes.R)
                {
                    var intent = new Intent(global::Android.Provider.Settings.ActionManageAppAllFilesAccessPermission);
                    intent.SetData(global::Android.Net.Uri.Parse($"package:{PackageName}"));
                    StartActivity(intent);
                }
            }
            catch
            {
                try
                {
                    if (Build.VERSION.SdkInt >= BuildVersionCodes.R)
                        StartActivity(new Intent(global::Android.Provider.Settings.ActionManageAllFilesAccessPermission));
                }
                catch { }
            }
        };

        _chipFavoritesOnly.CheckedChange += (_, e) =>
        {
            if (_suppressChipCallback) return;
            _state.IsFavoritesOnly = e.IsChecked;
            _state.RebuildFolders();
            ApplyFolderLayout();
        };

        OnBackPressedDispatcher.AddCallback(this, new SelectionBackCallback(this, () => _adapter.IsSelectionMode, () => _adapter.ClearSelection()));

        SyncSourceChips();
        ApplyLayoutManager();
    }

    private sealed class SelectionBackCallback : AndroidX.Activity.OnBackPressedCallback
    {
        private readonly AppCompatActivity _activity;
        private readonly Func<bool> _hasSelection;
        private readonly Action _clearSelection;

        public SelectionBackCallback(AppCompatActivity activity, Func<bool> hasSelection, Action clearSelection) : base(true)
        {
            _activity = activity;
            _hasSelection = hasSelection;
            _clearSelection = clearSelection;
        }

        public override void HandleOnBackPressed()
        {
            if (_hasSelection())
            {
                _clearSelection();
                return;
            }
            Enabled = false;
            try
            {
                _activity.OnBackPressedDispatcher.OnBackPressed();
            }
            finally
            {
                Enabled = true;
            }
        }
    }

    protected override void OnResume()
    {
        base.OnResume();
        BackgroundBackupManager.Instance.StateChanged += OnBackupStateChanged;
        BackgroundBackupManager.Instance.ProgressChanged += OnBackupProgressChanged;
        BackgroundBackupManager.Instance.Completed += OnBackupCompleted;
        UpdateUploadBanner();
        AutoBackupScheduler.ScheduleOrCancel(this, _state.Settings);

        SyncSourceChips();
        ApplyLayoutManager();
        UpdatePrivateModeHeader();
        InvalidateOptionsMenu();

        if (HasMediaPermission())
        {
            _btnGrantPermission.Visibility = ViewStates.Gone;
            var hasAllFiles = LocalMediaRepository.HasAllFilesAccess();
            var allFilesChanged = hasAllFiles && !_hadAllFilesAccess;
            _hadAllFilesAccess = hasAllFiles;

            if (!hasAllFiles && Build.VERSION.SdkInt >= BuildVersionCodes.R)
            {
                _bannerOpensAllFilesSettings = true;
                _txtBanner.Visibility = ViewStates.Visible;
                _txtBanner.Text = "Für wirklich alle Ordner (inkl. .nomedia / Sent) hier tippen & Dateizugriff erlauben.";
            }
            else if (_bannerOpensAllFilesSettings)
            {
                _bannerOpensAllFilesSettings = false;
                _txtBanner.Visibility = ViewStates.Gone;
            }

            if (!_state.HasLoadedCatalogOnce || allFilesChanged)
                _ = RefreshAsync(includeRemote: true, forceRemote: false);
            else if (_state.NeedsFolderRebuild)
                _ = RebuildFoldersAndApplyAsync();
            else
                ApplyFolderLayout();
        }
        else
        {
            _emptyContainer.Visibility = ViewStates.Visible;
            _txtEmpty.Text = GetString(Resource.String.permission_needed_message);
            _btnGrantPermission.Visibility = ViewStates.Visible;
            if (!_hasRequestedPermissionsThisSession)
            {
                _hasRequestedPermissionsThisSession = true;
                RequestStoragePermissions();
            }
        }
    }

    protected override void OnPause()
    {
        base.OnPause();
        BackgroundBackupManager.Instance.StateChanged -= OnBackupStateChanged;
        BackgroundBackupManager.Instance.ProgressChanged -= OnBackupProgressChanged;
        BackgroundBackupManager.Instance.Completed -= OnBackupCompleted;
        UiHelpers.StopUploadPulseAnimation(_imgUploadAnim);
    }

    public override void OnTrimMemory(TrimMemory level)
    {
        base.OnTrimMemory(level);
        if (level >= TrimMemory.RunningLow)
        {
            _state?.Thumbnails.TrimMemoryCaches();
            _state?.AiAnalyzer.TrimMemory();
        }
    }

    private async Task RebuildFoldersAndApplyAsync()
    {
        try
        {
            await _state.RebuildFoldersAsync().ConfigureAwait(false);
            RunOnUiThread(() =>
            {
                if (IsFinishing || IsDestroyed) return;
                ApplyFolderLayout();
            });
        }
        catch { }
    }

    private void OnBackupProgressChanged()
    {
        RunOnUiThread(() =>
        {
            if (IsFinishing || IsDestroyed) return;
            UpdateUploadBanner();
        });
    }

    private void OnBackupStateChanged()
    {
        RunOnUiThread(() =>
        {
            if (IsFinishing || IsDestroyed) return;
            UpdateUploadBanner();
            _adapter.NotifySyncStateChanged();
        });
    }

    private void UpdatePrivateModeHeader()
    {
        _toolbar.Title = _state.IsPrivateMode ? "iGallery · Privat" : GetString(Resource.String.app_name);
    }

    private void OnBackupCompleted(BackupSummary summary)
    {
        RunOnUiThread(() =>
        {
            if (IsFinishing || IsDestroyed) return;
            UpdateUploadBanner();
            var pending = BackgroundBackupManager.Instance.ConsumePendingDeleteItems();
            if (pending.Count > 0)
            {
                var sender = _state.LocalMedia.CreateDeleteIntentSender(pending);
                if (sender is not null)
                {
                    _pendingDeleteItems = pending;
                    StartIntentSenderForResult(sender, RequestDeletePending, null, 0, 0, 0);
                }
            }
            ApplyFolderLayout();
        });
    }

    private void UpdateUploadBanner()
    {
        var mgr = BackgroundBackupManager.Instance;
        if (mgr.IsRunning)
        {
            _uploadStatusBar.Visibility = ViewStates.Visible;
            _txtUploadStatus.Text = string.IsNullOrWhiteSpace(mgr.StatusText)
                ? "Sichere im Hintergrund…"
                : mgr.StatusText;
            UiHelpers.StartUploadPulseAnimation(_imgUploadAnim);
        }
        else
        {
            UiHelpers.StopUploadPulseAnimation(_imgUploadAnim);
            _uploadStatusBar.Visibility = ViewStates.Gone;
        }
    }

    public override bool OnCreateOptionsMenu(IMenu? menu)
    {
        MenuInflater.Inflate(Resource.Menu.menu_main, menu);
        var toggleItem = menu?.FindItem(Resource.Id.action_toggle_view);
        if (toggleItem is not null)
        {
            toggleItem.SetIcon(_state.Settings.FolderViewMode == FolderViewMode.LargeGrid
                ? Resource.Drawable.ic_view_list
                : Resource.Drawable.ic_view_grid);
        }
        var privateItem = menu?.FindItem(Resource.Id.action_private_mode);
        if (privateItem is not null)
        {
            privateItem.SetIcon(_state.IsPrivateMode
                ? Resource.Drawable.ic_lock_open
                : Resource.Drawable.ic_lock);
        }
        return true;
    }

    public override bool OnOptionsItemSelected(IMenuItem item)
    {
        switch (item.ItemId)
        {
            case Resource.Id.action_search:
                StartActivity(new Intent(this, typeof(SearchActivity)));
                return true;

            case Resource.Id.action_private_mode:
                _state.IsPrivateMode = !_state.IsPrivateMode;
                _state.RebuildFolders();
                UpdatePrivateModeHeader();
                ApplyFolderLayout();
                InvalidateOptionsMenu();
                Toast.MakeText(this, _state.IsPrivateMode ? "Privat-Modus aktiv" : "Normale Ansicht", ToastLength.Short)?.Show();
                return true;

            case Resource.Id.action_video_playlists:
                StartActivity(new Intent(this, typeof(VideoPlaylistActivity)));
                return true;

            case Resource.Id.action_toggle_view:
                _state.Settings.FolderViewMode = _state.Settings.FolderViewMode == FolderViewMode.LargeGrid
                    ? FolderViewMode.List
                    : FolderViewMode.LargeGrid;
                _state.SaveSettings();
                ApplyLayoutManager();
                ApplyFolderLayout();
                InvalidateOptionsMenu();
                return true;

            case Resource.Id.action_sort:
                UiHelpers.ShowSortDialog(this, _state.Settings.FolderSortOrder, order =>
                {
                    _state.Settings.FolderSortOrder = order;
                    _state.SaveSettings();
                    _state.RebuildFolders();
                    ApplyFolderLayout();
                });
                return true;

            case Resource.Id.action_settings:
                StartActivity(new Intent(this, typeof(SettingsActivity)));
                return true;

            case Resource.Id.action_refresh:
                _ = RefreshAsync(includeRemote: true, forceRemote: true);
                return true;
        }
        return base.OnOptionsItemSelected(item);
    }

    private void SyncSourceChips()
    {
        _suppressChipCallback = true;
        switch (_state.Settings.SourceFilter)
        {
            case MediaSourceFilter.LocalOnly:
                _chipLocal.Checked = true;
                break;
            case MediaSourceFilter.RemoteOnly:
                _chipRemote.Checked = true;
                break;
            default:
                _chipBoth.Checked = true;
                break;
        }
        _chipFavoritesOnly.Checked = _state.IsFavoritesOnly;
        _suppressChipCallback = false;
    }

    private void ApplyLayoutManager()
    {
        var mode = _state.Settings.FolderViewMode;
        if (_appliedViewMode == mode)
            return;

        _appliedViewMode = mode;
        if (mode == FolderViewMode.List)
        {
            _recyclerFolders.SetLayoutManager(new LinearLayoutManager(this));
        }
        else
        {
            var dm = Resources?.DisplayMetrics;
            var widthDp = dm is not null && dm.Density > 0 ? dm.WidthPixels / dm.Density : 360f;
            var spanCount = Math.Clamp((int)(widthDp / 180f), 2, 4);
            _recyclerFolders.SetLayoutManager(new GridLayoutManager(this, spanCount));
        }
    }

    private async Task RefreshAsync(bool includeRemote, bool forceRemote = false)
    {
        if (!HasMediaPermission())
        {
            _swipeRefresh.Refreshing = false;
            return;
        }

        var version = Interlocked.Increment(ref _refreshVersion);
        _swipeRefresh.Refreshing = true;
        try
        {
            var (_, warning) = await _state.RefreshCatalogAsync(includeRemote, forceRemoteRefresh: forceRemote).ConfigureAwait(false);
            RunOnUiThread(() =>
            {
                if (IsFinishing || IsDestroyed || version != Volatile.Read(ref _refreshVersion)) return;
                if (!string.IsNullOrWhiteSpace(warning))
                {
                    _bannerOpensAllFilesSettings = false;
                    _txtBanner.Visibility = ViewStates.Visible;
                    _txtBanner.Text = warning;
                }
                else if (!LocalMediaRepository.HasAllFilesAccess() && Build.VERSION.SdkInt >= BuildVersionCodes.R)
                {
                    _bannerOpensAllFilesSettings = true;
                    _txtBanner.Visibility = ViewStates.Visible;
                    _txtBanner.Text = "Für wirklich alle Ordner (inkl. .nomedia / Sent) hier tippen & Dateizugriff erlauben.";
                }
                else
                {
                    _bannerOpensAllFilesSettings = false;
                    _txtBanner.Visibility = ViewStates.Gone;
                }

                ApplyFolderLayout();
            });
        }
        catch (Exception ex)
        {
            RunOnUiThread(() =>
            {
                if (IsFinishing || IsDestroyed) return;
                _txtBanner.Visibility = ViewStates.Visible;
                _txtBanner.Text = $"Fehler beim Laden: {ex.Message}";
            });
        }
        finally
        {
            RunOnUiThread(() =>
            {
                if (!IsFinishing && !IsDestroyed && version == Volatile.Read(ref _refreshVersion))
                    _swipeRefresh.Refreshing = false;
            });
        }
    }

    private void ApplyFolderLayout()
    {
        var folders = _state.Folders;
        _adapter.UpdateData(folders, _state.Settings.FolderViewMode, _state.Settings.AutoBackupFolders);

        var totalItems = folders.Sum(f => f.TotalCount);
        _toolbar.Subtitle = folders.Count == 0
            ? string.Empty
            : $"{folders.Count} Verzeichnisse · {totalItems} Medien";

        if (folders.Count == 0)
        {
            _emptyContainer.Visibility = ViewStates.Visible;
            _btnGrantPermission.Visibility = ViewStates.Gone;
            _txtEmpty.Text = _state.IsFavoritesOnly
                ? "Keine Favoriten gefunden.\nMarkiere Bilder oder Videos mit ★."
                : _state.Settings.SourceFilter == MediaSourceFilter.RemoteOnly
                    ? "Keine Server-Medien gefunden.\nPrüfe die Server-Einstellungen."
                    : GetString(Resource.String.empty_folders);
        }
        else
        {
            _emptyContainer.Visibility = ViewStates.Gone;
        }
    }

    private void OnFolderSelectionChanged(int count)
    {
        if (count > 0)
        {
            _folderSelectionBar.Visibility = ViewStates.Visible;
            _toolbar.Title = $"{count} ausgewählt";

            var selected = _adapter.GetSelectedFolders();
            var serverOk = _state.Settings.Server.IsConfigured;
            var hasLocal = selected.Any(f => f.LocalCount > 0);
            var hasRemote = selected.Any(f => f.RemoteCount > 0);

            FindViewById<MaterialButton>(Resource.Id.btnFolderSelBackup)!.Visibility = serverOk && hasLocal ? ViewStates.Visible : ViewStates.Gone;
            FindViewById<MaterialButton>(Resource.Id.btnFolderSelUploadDel)!.Visibility = serverOk && hasLocal ? ViewStates.Visible : ViewStates.Gone;
            FindViewById<MaterialButton>(Resource.Id.btnFolderSelAutoSync)!.Visibility = serverOk && hasLocal ? ViewStates.Visible : ViewStates.Gone;
            FindViewById<MaterialButton>(Resource.Id.btnFolderSelDownload)!.Visibility = serverOk && hasRemote ? ViewStates.Visible : ViewStates.Gone;
            FindViewById<MaterialButton>(Resource.Id.btnFolderSelPrivate)!.Text = _state.IsPrivateMode ? "Entfernen" : "Privat";
        }
        else
        {
            _folderSelectionBar.Visibility = ViewStates.Gone;
            UpdatePrivateModeHeader();
        }
    }

    private void OpenFolder(MediaFolder folder)
    {
        var intent = new Intent(this, typeof(FolderMediaActivity));
        intent.PutExtra(FolderMediaActivity.ExtraFolderPath, string.IsNullOrWhiteSpace(folder.FullPath) ? folder.Name : folder.FullPath);
        intent.PutExtra(FolderMediaActivity.ExtraFolderName, folder.Name);
        intent.PutExtra(FolderMediaActivity.ExtraFavoritesOnly, _state.IsFavoritesOnly);
        StartActivity(intent);
    }

    private void ShowFolderMenu(MediaFolder folder, View anchor)
    {
        var serverOk = _state.Settings.Server.IsConfigured;
        var folderKey = string.IsNullOrWhiteSpace(folder.FullPath) ? folder.Name : folder.FullPath;
        var isAutoBackup = _state.Settings.AutoBackupFolders.Any(f => f.Equals(folder.Name, StringComparison.OrdinalIgnoreCase) || f.Equals(folderKey, StringComparison.OrdinalIgnoreCase));
        var isPrivate = _state.IsFolderPrivate(folder.Name) || _state.IsFolderPrivate(folderKey);
        var isFlattened = _state.IsFolderFlattened(folderKey);

        var popup = new PopupMenu(this, anchor);
        var order = 0;

        if (folder.IsRemoteOnly)
        {
            if (serverOk && folder.RemoteCount > 0)
                popup.Menu!.Add(0, 6, order++, "Vom Server lokal speichern…");
        }
        else
        {
            if (serverOk && folder.LocalCount > 0)
            {
                popup.Menu!.Add(0, 1, order++, "Im Hintergrund sichern (lokal behalten)");
                popup.Menu.Add(0, 2, order++, "Im Hintergrund hochladen & lokal löschen");
            }
            if (serverOk && folder.RemoteCount > 0)
                popup.Menu!.Add(0, 6, order++, "Vom Server lokal speichern…");
            if (serverOk && folder.LocalCount > 0)
                popup.Menu!.Add(0, 4, order++, isAutoBackup ? "Auto-Sicherung deaktivieren" : "Auto-Sicherung aktivieren");
        }

        if (folder.SubfolderCount > 0 || isFlattened)
            popup.Menu!.Add(0, 7, order++, isFlattened ? "Oberverzeichnis wieder anzeigen" : "Oberverzeichnis ignorieren (nur Unterordner)");

        popup.Menu!.Add(0, 5, order++, isPrivate ? "Aus Privat-Modus entfernen" : "Als privat markieren");
        popup.Menu.Add(0, 3, order++, "Verzeichnis ausschließen (Exkludieren)");

        popup.MenuItemClick += (_, e) =>
        {
            switch (e.Item!.ItemId)
            {
                case 6:
                    RemoteDownloadHelper.ShowDownloadFoldersDialog(this, _state, [folder], ApplyFolderLayout);
                    break;
                case 1:
                    _ = UiHelpers.StartBackgroundUploadAsync(this, folder.Items, UploadBehavior.KeepLocal, folder.Name);
                    break;
                case 2:
                    _ = UiHelpers.StartBackgroundUploadAsync(this, folder.Items, UploadBehavior.DeleteLocalAfterUpload, folder.Name);
                    break;
                case 4:
                    ToggleAutoBackupFolder(folderKey, folder.Name, !isAutoBackup);
                    break;
                case 7:
                    _state.ToggleFlattenedParentFolder(folderKey);
                    ApplyFolderLayout();
                    Toast.MakeText(
                        this,
                        isFlattened
                            ? $"Oberverzeichnis '{folder.Name}' wird wieder angezeigt."
                            : $"Nur Unterordner von '{folder.Name}' werden angezeigt.",
                        ToastLength.Short)?.Show();
                    break;
                case 5:
                    _state.TogglePrivateFolder(folderKey);
                    ApplyFolderLayout();
                    Toast.MakeText(this, isPrivate ? $"'{folder.Name}' ist nicht mehr privat." : $"'{folder.Name}' in Privat-Modus verschoben.", ToastLength.Short)?.Show();
                    break;
                case 3:
                    ConfirmExcludeFolder(folder);
                    break;
            }
        };
        popup.Show();
    }

    private void ToggleAutoBackupFolder(string folderKey, string displayName, bool enable)
    {
        _state.Settings.AutoBackupFolders.RemoveAll(f =>
            f.Equals(folderKey, StringComparison.OrdinalIgnoreCase) ||
            f.Equals(displayName, StringComparison.OrdinalIgnoreCase));
        if (enable)
            _state.Settings.AutoBackupFolders.Add(folderKey);
        _state.SaveSettings();
        AutoBackupScheduler.ScheduleOrCancel(this, _state.Settings);
        _adapter.SetAutoBackupFolders(_state.Settings.AutoBackupFolders);
        _adapter.NotifyItemRangeChanged(0, _adapter.ItemCount, AdapterHelpers.PayloadSyncState);

        var msg = enable
            ? $"Auto-Sicherung für '{displayName}' aktiviert."
            : $"Auto-Sicherung für '{displayName}' deaktiviert.";
        Toast.MakeText(this, msg, ToastLength.Short)?.Show();
    }

    private void ConfirmExcludeFolder(MediaFolder folder)
    {
        new MaterialAlertDialogBuilder(this)
            .SetTitle("Verzeichnis ausschließen?")
            .SetMessage($"'{folder.Name}' wird in der Galerie ausgeblendet. Du kannst es jederzeit in den Einstellungen wieder einblenden.")
            .SetPositiveButton("Ausschließen", (s, e) =>
            {
                _state.ExcludeFolder(folder.Name);
                ApplyFolderLayout();
                Toast.MakeText(this, $"'{folder.Name}' ausgeschlossen.", ToastLength.Short)?.Show();
            })
            .SetNegativeButton("Abbrechen", (s, e) => { })
            .Show();
    }

    private bool HasMediaPermission()
    {
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu)
        {
            return ContextCompat.CheckSelfPermission(this, Manifest.Permission.ReadMediaImages) == Permission.Granted
                || ContextCompat.CheckSelfPermission(this, Manifest.Permission.ReadMediaVideo) == Permission.Granted;
        }
        return ContextCompat.CheckSelfPermission(this, Manifest.Permission.ReadExternalStorage) == Permission.Granted;
    }

    private void RequestStoragePermissions()
    {
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu)
        {
            ActivityCompat.RequestPermissions(
                this,
                [
                    Manifest.Permission.ReadMediaImages,
                    Manifest.Permission.ReadMediaVideo,
                    Manifest.Permission.AccessMediaLocation,
                    Manifest.Permission.PostNotifications
                ],
                RequestMediaPermissions);
        }
        else
        {
            var perms = Build.VERSION.SdkInt <= BuildVersionCodes.P
                ? new[] { Manifest.Permission.ReadExternalStorage, Manifest.Permission.WriteExternalStorage }
                : new[] { Manifest.Permission.ReadExternalStorage };
            ActivityCompat.RequestPermissions(this, perms, RequestMediaPermissions);
        }
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == RequestMediaPermissions && HasMediaPermission())
        {
            _btnGrantPermission.Visibility = ViewStates.Gone;
            _ = RefreshAsync(includeRemote: true);
        }
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == RequestDeletePending && resultCode == Result.Ok && _pendingDeleteItems.Count > 0)
        {
            _state.MarkLocalDeleted(_pendingDeleteItems);
            _pendingDeleteItems.Clear();
            ApplyFolderLayout();
            Toast.MakeText(this, "Lokale Kopien nach Upload gelöscht.", ToastLength.Short)?.Show();
        }
    }
}
