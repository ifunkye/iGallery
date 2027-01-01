using Android.App;
using Android.Content;
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.AppCompat.App;
using AndroidX.Core.Content;
using AndroidX.RecyclerView.Widget;
using Google.Android.Material.AppBar;
using Google.Android.Material.Button;
using Google.Android.Material.Chip;
using Google.Android.Material.Dialog;
using iGallery.Android.Adapters;
using iGallery.Android.Services;
using iGallery.Core.Models;
using iGallery.Core.Services;
using PopupMenu = AndroidX.AppCompat.Widget.PopupMenu;

namespace iGallery.Android.Activities;

[Activity(Label = "Medien", Theme = "@style/Theme.iGallery")]
public sealed class FolderMediaActivity : AppCompatActivity
{
    public const string ExtraFolderName = "folder_name";
    public const string ExtraFolderPath = "folder_path";
    public const string ExtraFavoritesOnly = "favorites_only";
    private const int RequestDeleteSelected = 2001;
    private const int AutoRefreshSubcategoryMaxItems = 3000;
    private const int InitialPageSize = 180;
    private const int PageStep = 180;
    private const int PrefetchThreshold = 18;

    private GalleryAppState _state = null!;
    private string _folderPath = string.Empty;
    private string _folderName = string.Empty;
    private MediaSourceFilter _localSourceFilter = MediaSourceFilter.LocalAndRemote;
    private bool _favoritesOnly;
    private MediaType? _mediaTypeFilter;
    private bool _suppressQuickFilterCallback;
    private bool _didInitialOpenRefresh;
    private int _bindVersion;
    private int _loadedDirectCount;
    private bool _isAppendingPage;
    private long _lastBackupStateUiMs;
    private GridLayoutManager _mediaLayoutManager = null!;

    private MaterialToolbar _toolbar = null!;
    private ChipGroup _sourceChips = null!;
    private Chip _chipBoth = null!;
    private Chip _chipLocal = null!;
    private Chip _chipRemote = null!;
    private Chip _chipFavorites = null!;
    private Chip _chipImages = null!;
    private Chip _chipVideos = null!;
    private TextView _txtSubfoldersHeader = null!;
    private RecyclerView _recyclerSubfolders = null!;
    private TextView _txtMediaHeader = null!;
    private RecyclerView _recycler = null!;
    private TextView _txtEmpty = null!;
    private View _selectionBar = null!;
    private LinearLayout _uploadStatusBar = null!;
    private ImageView _imgUploadAnim = null!;
    private TextView _txtUploadStatus = null!;
    private FolderAdapter _subfolderAdapter = null!;
    private MediaGridAdapter _adapter = null!;

    private List<MediaFolder> _subfolders = new();
    private List<MediaItem> _displayedItems = new();
    private List<MediaItem> _allRecursiveItems = new();
    private List<MediaItem> _pendingDeleteItems = new();

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(Resource.Layout.activity_folder_media);
        UiHelpers.ApplyRootSystemBarInsets(this);

        _state = GalleryAppState.Get(this);
        _folderPath = Intent?.GetStringExtra(ExtraFolderPath) ?? Intent?.GetStringExtra(ExtraFolderName) ?? string.Empty;
        _folderName = MediaFileHelper.GetLeafFolderName(_folderPath);
        _localSourceFilter = _state.Settings.SourceFilter;
        _favoritesOnly = Intent?.GetBooleanExtra(ExtraFavoritesOnly, false) ?? false;

        _toolbar = FindViewById<MaterialToolbar>(Resource.Id.toolbar)!;
        _sourceChips = FindViewById<ChipGroup>(Resource.Id.folderSourceChipGroup)!;
        _chipBoth = FindViewById<Chip>(Resource.Id.chipFolderBoth)!;
        _chipLocal = FindViewById<Chip>(Resource.Id.chipFolderLocal)!;
        _chipRemote = FindViewById<Chip>(Resource.Id.chipFolderRemote)!;
        _chipFavorites = FindViewById<Chip>(Resource.Id.chipFolderFavorites)!;
        _chipImages = FindViewById<Chip>(Resource.Id.chipFolderImages)!;
        _chipVideos = FindViewById<Chip>(Resource.Id.chipFolderVideos)!;
        _txtSubfoldersHeader = FindViewById<TextView>(Resource.Id.txtSubfoldersHeader)!;
        _recyclerSubfolders = FindViewById<RecyclerView>(Resource.Id.recyclerSubfolders)!;
        _txtMediaHeader = FindViewById<TextView>(Resource.Id.txtMediaHeader)!;
        _recycler = FindViewById<RecyclerView>(Resource.Id.recyclerMedia)!;
        _txtEmpty = FindViewById<TextView>(Resource.Id.txtEmptyMedia)!;
        _selectionBar = FindViewById<View>(Resource.Id.selectionBarScroll)!;
        _uploadStatusBar = FindViewById<LinearLayout>(Resource.Id.uploadStatusBar)!;
        _imgUploadAnim = FindViewById<ImageView>(Resource.Id.imgUploadAnim)!;
        _txtUploadStatus = FindViewById<TextView>(Resource.Id.txtUploadStatus)!;
        FindViewById<MaterialButton>(Resource.Id.btnCancelUpload)!.Click += (_, _) =>
            BackgroundBackupManager.Instance.CancelAll();

        _toolbar.Title = _folderName;
        SetSupportActionBar(_toolbar);
        _toolbar.NavigationClick += (_, _) => Finish();

        _subfolderAdapter = new FolderAdapter(_state.Thumbnails)
        {
            AllowMultiSelect = false,
            FolderClicked = sub =>
            {
                var intent = new Intent(this, typeof(FolderMediaActivity));
                intent.PutExtra(ExtraFolderPath, sub.FullPath);
                intent.PutExtra(ExtraFolderName, sub.Name);
                intent.PutExtra(ExtraFavoritesOnly, _favoritesOnly);
                StartActivity(intent);
            },
            FolderMoreClicked = ShowSubfolderMenu
        };
        _recyclerSubfolders.SetLayoutManager(new LinearLayoutManager(this));
        if (_recyclerSubfolders.GetItemAnimator() is SimpleItemAnimator subSa)
            subSa.SupportsChangeAnimations = false;
        _recyclerSubfolders.HasFixedSize = true;
        _recyclerSubfolders.SetItemViewCacheSize(12);
        _recyclerSubfolders.SetAdapter(_subfolderAdapter);

        var cols = Math.Clamp(_state.Settings.MediaGridColumns, 2, 5);
        _mediaLayoutManager = new GridLayoutManager(this, cols);
        _recycler.SetLayoutManager(_mediaLayoutManager);
        _recycler.HasFixedSize = true;
        _recycler.SetItemViewCacheSize(24);
        _recycler.GetRecycledViewPool()?.SetMaxRecycledViews(0, 32);

        _adapter = new MediaGridAdapter(_state.Thumbnails)
        {
            ItemClicked = OpenViewer,
            SelectionChanged = OnSelectionChanged
        };
        if (_recycler.GetItemAnimator() is SimpleItemAnimator sa)
            sa.SupportsChangeAnimations = false;
        _recycler.SetAdapter(_adapter);
        _recycler.AddOnScrollListener(new LazyScrollListener(TryLoadNextPage));

        switch (_localSourceFilter)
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

        _sourceChips.CheckedStateChange += (_, _) =>
        {
            _localSourceFilter = _chipLocal.Checked
                ? MediaSourceFilter.LocalOnly
                : _chipRemote.Checked
                    ? MediaSourceFilter.RemoteOnly
                    : MediaSourceFilter.LocalAndRemote;
            BindFolderItems();
        };

        _chipFavorites.Checked = _favoritesOnly;
        _chipFavorites.CheckedChange += (_, e) =>
        {
            if (_suppressQuickFilterCallback) return;
            _favoritesOnly = e.IsChecked;
            BindFolderItems();
        };
        _chipImages.CheckedChange += (_, e) =>
        {
            if (_suppressQuickFilterCallback) return;
            if (e.IsChecked)
            {
                _suppressQuickFilterCallback = true;
                _chipVideos.Checked = false;
                _suppressQuickFilterCallback = false;
                _mediaTypeFilter = MediaType.Image;
            }
            else if (_mediaTypeFilter == MediaType.Image)
            {
                _mediaTypeFilter = null;
            }
            BindFolderItems();
        };
        _chipVideos.CheckedChange += (_, e) =>
        {
            if (_suppressQuickFilterCallback) return;
            if (e.IsChecked)
            {
                _suppressQuickFilterCallback = true;
                _chipImages.Checked = false;
                _suppressQuickFilterCallback = false;
                _mediaTypeFilter = MediaType.Video;
            }
            else if (_mediaTypeFilter == MediaType.Video)
            {
                _mediaTypeFilter = null;
            }
            BindFolderItems();
        };

        FindViewById<MaterialButton>(Resource.Id.btnSelSelectAll)!.Click += (_, _) =>
        {
            if (_loadedDirectCount < _displayedItems.Count)
            {
                var slice = _displayedItems.GetRange(_loadedDirectCount, _displayedItems.Count - _loadedDirectCount);
                _loadedDirectCount = _displayedItems.Count;
                _adapter.AppendItems(slice);
                UpdateSubtitle();
            }

            if (_adapter.GetSelectedItems().Count >= _adapter.ItemCount && _adapter.ItemCount > 0)
                _adapter.ClearSelection();
            else
                _adapter.SelectAll();
        };

        FindViewById<MaterialButton>(Resource.Id.btnSelShare)!.Click += (_, _) =>
            _ = ShareSelectedItemsAsync(_adapter.GetSelectedItems());

        FindViewById<MaterialButton>(Resource.Id.btnSelBackup)!.Click += (_, _) =>
            _ = UploadItemsAsync(_adapter.GetSelectedItems(), UploadBehavior.KeepLocal);

        FindViewById<MaterialButton>(Resource.Id.btnSelDownload)!.Click += (_, _) =>
        {
            var remoteSel = _adapter.GetSelectedItems().Where(i => i.HasRemoteCopy).ToList();
            if (remoteSel.Count == 0) return;
            var folder = new MediaFolder { Name = _folderName, FullPath = _folderPath, Items = remoteSel };
            _adapter.ClearSelection();
            RemoteDownloadHelper.ShowDownloadFoldersDialog(this, _state, [folder], BindFolderItems);
        };

        FindViewById<MaterialButton>(Resource.Id.btnSelUploadDelete)!.Click += (_, _) =>
            _ = UploadItemsAsync(_adapter.GetSelectedItems(), UploadBehavior.DeleteLocalAfterUpload);

        FindViewById<MaterialButton>(Resource.Id.btnSelDelete)!.Click += (_, _) =>
            ConfirmDeleteItems(_adapter.GetSelectedItems());

        FindViewById<MaterialButton>(Resource.Id.btnSelCancel)!.Click += (_, _) =>
            _adapter.ClearSelection();

        OnBackPressedDispatcher.AddCallback(this, new SelectionBackCallback(this, () => _adapter.IsSelectionMode, () => _adapter.ClearSelection()));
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

    public override void OnTrimMemory(TrimMemory level)
    {
        base.OnTrimMemory(level);
        if (level >= TrimMemory.RunningLow)
            _state?.Thumbnails.TrimMemoryCaches();
    }

    protected override void OnResume()
    {
        base.OnResume();
        BackgroundBackupManager.Instance.StateChanged += OnBackupStateChanged;
        BackgroundBackupManager.Instance.ProgressChanged += OnBackupProgressChanged;
        BackgroundBackupManager.Instance.Completed += OnBackupCompleted;
        UpdateUploadBanner();
        _ = BindFolderItemsAndMaybeRefreshAsync();
    }

    protected override void OnPause()
    {
        base.OnPause();
        BackgroundBackupManager.Instance.StateChanged -= OnBackupStateChanged;
        BackgroundBackupManager.Instance.ProgressChanged -= OnBackupProgressChanged;
        BackgroundBackupManager.Instance.Completed -= OnBackupCompleted;
        UiHelpers.StopUploadPulseAnimation(_imgUploadAnim);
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
        var now = System.Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastBackupStateUiMs) < 150)
            return;
        Interlocked.Exchange(ref _lastBackupStateUiMs, now);

        RunOnUiThread(() =>
        {
            if (IsFinishing || IsDestroyed) return;
            UpdateUploadBanner();
            _adapter.NotifySyncStateChanged();
        });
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
                    StartIntentSenderForResult(sender, RequestDeleteSelected, null, 0, 0, 0);
                }
            }
            BindFolderItems();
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
        MenuInflater.Inflate(Resource.Menu.menu_folder_media, menu);
        return true;
    }

    public override bool OnPrepareOptionsMenu(IMenu? menu)
    {
        var items = _allRecursiveItems.Count > 0 ? _allRecursiveItems : _displayedItems;
        var serverOk = _state.Settings.Server.IsConfigured;
        var hasLocal = items.Any(i => i.HasLocalCopy);
        var hasRemote = items.Any(i => i.HasRemoteCopy);

        menu?.FindItem(Resource.Id.action_slideshow)?.SetVisible(items.Count > 1);
        menu?.FindItem(Resource.Id.action_backup_folder)?.SetVisible(serverOk && hasLocal);
        menu?.FindItem(Resource.Id.action_upload_delete_folder)?.SetVisible(serverOk && hasLocal);
        menu?.FindItem(Resource.Id.action_download_folder)?.SetVisible(serverOk && hasRemote);

        var flattenItem = menu?.FindItem(Resource.Id.action_flatten_folder);
        if (flattenItem is not null)
        {
            var isFlattened = _state.IsFolderFlattened(_folderPath);
            flattenItem.SetVisible(_subfolders.Count > 0 || isFlattened);
            flattenItem.SetTitle(isFlattened
                ? "Oberverzeichnis wieder anzeigen"
                : "Oberverzeichnis ignorieren (nur Unterordner)");
        }

        return base.OnPrepareOptionsMenu(menu);
    }

    public override bool OnOptionsItemSelected(IMenuItem item)
    {
        switch (item.ItemId)
        {
            case Resource.Id.action_search:
                var searchIntent = new Intent(this, typeof(SearchActivity));
                searchIntent.PutExtra(SearchActivity.ExtraInitialFolderPath, _folderPath);
                StartActivity(searchIntent);
                return true;
            case Resource.Id.action_slideshow:
                var slideItems = _displayedItems.Count > 0 ? _displayedItems : _allRecursiveItems;
                if (slideItems.Count > 0)
                {
                    var intent = new Intent(this, typeof(MediaViewerActivity));
                    intent.PutExtra(MediaViewerActivity.ExtraFolderPath, _folderPath);
                    intent.PutExtra(MediaViewerActivity.ExtraFolderName, _folderName);
                    intent.PutExtra(MediaViewerActivity.ExtraStartIndex, 0);
                    intent.PutExtra(MediaViewerActivity.ExtraSourceFilter, (int)_localSourceFilter);
                    intent.PutExtra(MediaViewerActivity.ExtraFavoritesOnly, _favoritesOnly);
                    if (_mediaTypeFilter.HasValue)
                        intent.PutExtra(MediaViewerActivity.ExtraMediaTypeFilter, (int)_mediaTypeFilter.Value);
                    intent.PutExtra(MediaViewerActivity.ExtraOpenSlideshowConfig, true);
                    intent.PutExtra(MediaViewerActivity.ExtraRecursive, _displayedItems.Count == 0);
                    StartActivity(intent);
                }
                return true;
            case Resource.Id.action_backup_folder:
                _ = UploadItemsAsync(_allRecursiveItems.Count > 0 ? _allRecursiveItems : _displayedItems, UploadBehavior.KeepLocal);
                return true;
            case Resource.Id.action_download_folder:
                var dlItems = _allRecursiveItems.Count > 0 ? _allRecursiveItems : _displayedItems;
                var dlFolder = new MediaFolder
                {
                    Name = _folderName,
                    FullPath = _folderPath,
                    Items = dlItems
                };
                RemoteDownloadHelper.ShowDownloadFoldersDialog(this, _state, [dlFolder], BindFolderItems);
                return true;
            case Resource.Id.action_flatten_folder:
                var wasFlat = _state.IsFolderFlattened(_folderPath);
                _state.ToggleFlattenedParentFolder(_folderPath);
                Toast.MakeText(
                    this,
                    wasFlat
                        ? $"Oberverzeichnis '{_folderName}' wird wieder angezeigt."
                        : $"Nur Unterordner von '{_folderName}' werden in der Übersicht angezeigt.",
                    ToastLength.Short)?.Show();
                InvalidateOptionsMenu();
                return true;
            case Resource.Id.action_upload_delete_folder:
                _ = UploadItemsAsync(_allRecursiveItems.Count > 0 ? _allRecursiveItems : _displayedItems, UploadBehavior.DeleteLocalAfterUpload);
                return true;
            case Resource.Id.action_sort:
                UiHelpers.ShowSortDialog(this, _state.Settings.MediaSortOrder, order =>
                {
                    _state.Settings.MediaSortOrder = order;
                    _state.SaveSettings();
                    _state.RebuildFolders();
                    BindFolderItems();
                });
                return true;
            case Resource.Id.action_refresh:
                _ = RefreshFolderAsync();
                return true;
        }
        return base.OnOptionsItemSelected(item);
    }

    private async Task RefreshFolderAsync()
    {
        await _state.RefreshCatalogAsync(includeRemote: true, forceRemoteRefresh: true);
        if (!IsFinishing && !IsDestroyed)
            await BindFolderItemsAsync();
    }

    private async Task BindFolderItemsAndMaybeRefreshAsync()
    {
        await BindFolderItemsAsync();

        if (_didInitialOpenRefresh)
            return;
        _didInitialOpenRefresh = true;

        var isSubcategoryView = _subfolders.Count > 0 || _folderPath.Contains('/');
        var shouldRefresh = !isSubcategoryView || _allRecursiveItems.Count < AutoRefreshSubcategoryMaxItems;
        if (!shouldRefresh)
            return;

        try
        {
            await _state.RefreshCatalogAsync(includeRemote: true, forceRemoteRefresh: false).ConfigureAwait(false);
            if (!IsFinishing && !IsDestroyed)
                await BindFolderItemsAsync().ConfigureAwait(false);
        }
        catch
        {
            // Keep displaying cached data if background open-refresh fails.
        }
    }

    private void BindFolderItems()
    {
        _ = BindFolderItemsAsync();
    }

    private async Task BindFolderItemsAsync()
    {
        var version = ++_bindVersion;
        var (subfolders, directItems, allRecursive) = await _state
            .GetFolderViewDataAsync(_folderPath, _localSourceFilter, _favoritesOnly, _mediaTypeFilter)
            .ConfigureAwait(false);

        if (IsFinishing || IsDestroyed || version != _bindVersion)
            return;

        RunOnUiThread(() =>
        {
            if (IsFinishing || IsDestroyed || version != _bindVersion)
                return;

            _subfolders = subfolders;
            _displayedItems = directItems;
            _allRecursiveItems = allRecursive;

            if (_subfolders.Count > 0)
            {
                _txtSubfoldersHeader.Visibility = ViewStates.Visible;
                _txtSubfoldersHeader.Text = $"Unterordner ({_subfolders.Count})";
                _recyclerSubfolders.Visibility = ViewStates.Visible;
                _subfolderAdapter.UpdateData(_subfolders, FolderViewMode.List);
            }
            else
            {
                _txtSubfoldersHeader.Visibility = ViewStates.Gone;
                _recyclerSubfolders.Visibility = ViewStates.Gone;
            }

            // Dynamic height allocation so both RecyclerViews keep full ViewHolder recycling enabled.
            var subLp = (LinearLayout.LayoutParams)_recyclerSubfolders.LayoutParameters!;
            var mediaLp = (LinearLayout.LayoutParams)_recycler.LayoutParameters!;
            if (_subfolders.Count > 0 && _displayedItems.Count == 0)
            {
                subLp.Height = 0;
                subLp.Weight = 1f;
                _recycler.Visibility = ViewStates.Gone;
            }
            else if (_subfolders.Count > 0)
            {
                subLp.Height = Math.Min(_subfolders.Count * UiHelpers.Dp(this, 78), UiHelpers.Dp(this, 220));
                subLp.Weight = 0f;
                _recycler.Visibility = ViewStates.Visible;
                mediaLp.Height = 0;
                mediaLp.Weight = 1f;
            }
            else
            {
                _recycler.Visibility = ViewStates.Visible;
                mediaLp.Height = 0;
                mediaLp.Weight = 1f;
            }
            _recyclerSubfolders.LayoutParameters = subLp;
            _recycler.LayoutParameters = mediaLp;

            // Lazy load: render only the first InitialPageSize items immediately so large folders open instantaneously.
            var initialCount = Math.Min(_displayedItems.Count, Math.Max(InitialPageSize, _loadedDirectCount));
            if (_loadedDirectCount == 0)
                initialCount = Math.Min(_displayedItems.Count, InitialPageSize);
            _loadedDirectCount = initialCount;
            var initialSlice = _displayedItems.Count == initialCount
                ? _displayedItems
                : _displayedItems.Take(initialCount).ToList();
            _adapter.UpdateData(initialSlice, _state.Settings.ShowFileNamesInGrid);

            _txtMediaHeader.Visibility = _subfolders.Count > 0 && _displayedItems.Count > 0
                ? ViewStates.Visible
                : ViewStates.Gone;
            _txtMediaHeader.Text = $"Direkte Medien ({_displayedItems.Count})";

            UpdateSubtitle();

            _txtEmpty.Visibility = _subfolders.Count == 0 && _displayedItems.Count == 0 ? ViewStates.Visible : ViewStates.Gone;
            InvalidateOptionsMenu();
        });
    }

    private void UpdateSubtitle()
    {
        var crumb = _folderPath.Replace("/", " › ");
        if (_subfolders.Count > 0)
        {
            _toolbar.Subtitle = $"{crumb} · {_subfolders.Count} Unterordner · {_allRecursiveItems.Count} Elemente (Lokal: {_allRecursiveItems.Count(i => i.HasLocalCopy)} · Server: {_allRecursiveItems.Count(i => i.HasRemoteCopy)})";
        }
        else
        {
            _toolbar.Subtitle = $"{crumb} · {_displayedItems.Count} Elemente · Lokal: {_displayedItems.Count(i => i.HasLocalCopy)} · Server: {_displayedItems.Count(i => i.HasRemoteCopy)}";
        }
    }

    private void TryLoadNextPage()
    {
        if (_isAppendingPage || _loadedDirectCount >= _displayedItems.Count)
            return;

        var lastVisible = _mediaLayoutManager.FindLastVisibleItemPosition();
        if (lastVisible < _adapter.ItemCount - PrefetchThreshold && _recycler.CanScrollVertically(1))
            return;

        _isAppendingPage = true;
        try
        {
            var remaining = _displayedItems.Count - _loadedDirectCount;
            var take = Math.Min(PageStep, remaining);
            if (take <= 0) return;

            var slice = _displayedItems.GetRange(_loadedDirectCount, take);
            _loadedDirectCount += take;
            _adapter.AppendItems(slice);
            UpdateSubtitle();
        }
        finally
        {
            _isAppendingPage = false;
        }
    }

    private sealed class LazyScrollListener : RecyclerView.OnScrollListener
    {
        private readonly Action _onScrollCheck;
        public LazyScrollListener(Action onScrollCheck) => _onScrollCheck = onScrollCheck;

        public override void OnScrolled(RecyclerView recyclerView, int dx, int dy)
        {
            if (dy > 0)
                _onScrollCheck();
        }
    }

    private void OnSelectionChanged(int count)
    {
        if (count > 0)
        {
            _selectionBar.Visibility = ViewStates.Visible;
            _toolbar.Title = $"{count} ausgewählt";

            var selected = _adapter.GetSelectedItems();
            var serverOk = _state.Settings.Server.IsConfigured;
            var hasLocal = selected.Any(i => i.HasLocalCopy);
            var hasRemoteOnly = selected.Any(i => i.LocationState == MediaLocationState.RemoteOnly);

            FindViewById<MaterialButton>(Resource.Id.btnSelBackup)!.Visibility = serverOk && hasLocal ? ViewStates.Visible : ViewStates.Gone;
            FindViewById<MaterialButton>(Resource.Id.btnSelUploadDelete)!.Visibility = serverOk && hasLocal ? ViewStates.Visible : ViewStates.Gone;
            FindViewById<MaterialButton>(Resource.Id.btnSelDownload)!.Visibility = serverOk && hasRemoteOnly ? ViewStates.Visible : ViewStates.Gone;
        }
        else
        {
            _selectionBar.Visibility = ViewStates.Gone;
            _toolbar.Title = _folderName;
        }
    }

    private void OpenViewer(int position, MediaItem item)
    {
        var intent = new Intent(this, typeof(MediaViewerActivity));
        intent.PutExtra(MediaViewerActivity.ExtraFolderPath, _folderPath);
        intent.PutExtra(MediaViewerActivity.ExtraFolderName, _folderName);
        intent.PutExtra(MediaViewerActivity.ExtraStartIndex, position);
        intent.PutExtra(MediaViewerActivity.ExtraSourceFilter, (int)_localSourceFilter);
        intent.PutExtra(MediaViewerActivity.ExtraFavoritesOnly, _favoritesOnly);
        if (_mediaTypeFilter.HasValue)
            intent.PutExtra(MediaViewerActivity.ExtraMediaTypeFilter, (int)_mediaTypeFilter.Value);
        StartActivity(intent);
    }

    private async Task ShareSelectedItemsAsync(List<MediaItem> items)
    {
        if (items.Count == 0) return;

        var hasRemoteOnly = items.Any(i => !i.HasLocalCopy && i.HasRemoteCopy);
        if (hasRemoteOnly)
            Toast.MakeText(this, "Bereite Dateien zum Teilen vor…", ToastLength.Short)?.Show();

        try
        {
            var uris = new List<global::Android.Net.Uri>();
            var hasImage = false;
            var hasVideo = false;
            string? singleMime = null;

            foreach (var item in items)
            {
                global::Android.Net.Uri? uri = null;
                if (item.HasLocalCopy && !string.IsNullOrWhiteSpace(item.ContentUri))
                {
                    uri = global::Android.Net.Uri.Parse(item.ContentUri);
                }
                else if (item.HasLocalCopy && !string.IsNullOrWhiteSpace(item.LocalPath) && File.Exists(item.LocalPath))
                {
                    uri = FileProvider.GetUriForFile(this, $"{PackageName}.fileprovider", new Java.IO.File(item.LocalPath));
                }
                else if (item.HasRemoteCopy)
                {
                    var path = await _state.Thumbnails.GetOrDownloadRemoteFullFileAsync(item);
                    if (!string.IsNullOrWhiteSpace(path))
                        uri = FileProvider.GetUriForFile(this, $"{PackageName}.fileprovider", new Java.IO.File(path));
                }

                if (uri is null) continue;
                uris.Add(uri);
                singleMime ??= item.MimeType;
                if (item.IsVideo) hasVideo = true;
                else hasImage = true;
            }

            if (uris.Count == 0)
            {
                Toast.MakeText(this, "Keine teilbaren Dateien gefunden.", ToastLength.Short)?.Show();
                return;
            }

            Intent shareIntent;
            if (uris.Count == 1)
            {
                shareIntent = new Intent(Intent.ActionSend);
                shareIntent.SetType(singleMime ?? "*/*");
                shareIntent.PutExtra(Intent.ExtraStream, uris[0]);
            }
            else
            {
                var mime = hasImage && hasVideo ? "*/*" : (hasVideo ? "video/*" : "image/*");
                shareIntent = new Intent(Intent.ActionSendMultiple);
                shareIntent.SetType(mime);
                shareIntent.PutParcelableArrayListExtra(Intent.ExtraStream, new List<IParcelable>(uris));
            }
            shareIntent.AddFlags(ActivityFlags.GrantReadUriPermission);
            StartActivity(Intent.CreateChooser(shareIntent, $"{uris.Count} Medien teilen"));
            _adapter.ClearSelection();
        }
        catch (Exception ex)
        {
            Toast.MakeText(this, $"Teilen fehlgeschlagen: {ex.Message}", ToastLength.Long)?.Show();
        }
    }

    private void ShowSubfolderMenu(MediaFolder folder, View anchor)
    {
        var serverOk = _state.Settings.Server.IsConfigured;
        var folderKey = string.IsNullOrWhiteSpace(folder.FullPath) ? folder.Name : folder.FullPath;
        var isAutoBackup = _state.Settings.AutoBackupFolders.Any(f =>
            f.Equals(folder.Name, StringComparison.OrdinalIgnoreCase) ||
            f.Equals(folderKey, StringComparison.OrdinalIgnoreCase));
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
                    RemoteDownloadHelper.ShowDownloadFoldersDialog(this, _state, [folder], BindFolderItems);
                    break;
                case 1:
                    _ = UploadItemsAsync(folder.Items, UploadBehavior.KeepLocal);
                    break;
                case 2:
                    _ = UploadItemsAsync(folder.Items, UploadBehavior.DeleteLocalAfterUpload);
                    break;
                case 4:
                    _state.Settings.AutoBackupFolders.RemoveAll(f =>
                        f.Equals(folder.Name, StringComparison.OrdinalIgnoreCase) ||
                        f.Equals(folderKey, StringComparison.OrdinalIgnoreCase));
                    if (!isAutoBackup)
                        _state.Settings.AutoBackupFolders.Add(folderKey);
                    _state.SaveSettings();
                    AutoBackupScheduler.ScheduleOrCancel(this, _state.Settings);
                    Toast.MakeText(
                        this,
                        !isAutoBackup
                            ? $"Auto-Sicherung für '{folder.Name}' aktiviert."
                            : $"Auto-Sicherung für '{folder.Name}' deaktiviert.",
                        ToastLength.Short)?.Show();
                    break;
                case 7:
                    _state.ToggleFlattenedParentFolder(folderKey);
                    BindFolderItems();
                    Toast.MakeText(
                        this,
                        isFlattened
                            ? $"Oberverzeichnis '{folder.Name}' wird wieder angezeigt."
                            : $"Nur Unterordner von '{folder.Name}' werden angezeigt.",
                        ToastLength.Short)?.Show();
                    break;
                case 5:
                    if (isPrivate)
                    {
                        _state.Settings.PrivateFolders.RemoveAll(f =>
                            f.Equals(folder.Name, StringComparison.OrdinalIgnoreCase) ||
                            f.Equals(folderKey, StringComparison.OrdinalIgnoreCase));
                        _state.SaveSettings();
                        _state.RebuildFolders();
                    }
                    else
                    {
                        _state.TogglePrivateFolder(folderKey);
                    }
                    BindFolderItems();
                    Toast.MakeText(
                        this,
                        isPrivate
                            ? $"'{folder.Name}' ist nicht mehr privat."
                            : $"'{folder.Name}' in Privat-Modus verschoben.",
                        ToastLength.Short)?.Show();
                    break;
                case 3:
                    new MaterialAlertDialogBuilder(this)
                        .SetTitle("Verzeichnis ausschließen?")
                        .SetMessage($"'{folder.Name}' wird in der Galerie ausgeblendet. Du kannst es jederzeit in den Einstellungen wieder einblenden.")
                        .SetPositiveButton("Ausschließen", (_, _) =>
                        {
                            _state.ExcludeFolder(folderKey);
                            BindFolderItems();
                            Toast.MakeText(this, $"'{folder.Name}' ausgeschlossen.", ToastLength.Short)?.Show();
                        })
                        .SetNegativeButton("Abbrechen", (_, _) => { })
                        .Show();
                    break;
            }
        };
        popup.Show();
    }

    private async Task UploadItemsAsync(IReadOnlyList<MediaItem> items, UploadBehavior behavior)
    {
        var started = await UiHelpers.StartBackgroundUploadAsync(this, items, behavior, _folderName);
        if (started)
        {
            _adapter.ClearSelection();
            UpdateUploadBanner();
            _adapter.NotifyDataSetChanged();
        }
    }

    private void ConfirmDeleteItems(List<MediaItem> items)
    {
        if (items.Count == 0) return;

        new MaterialAlertDialogBuilder(this)
            .SetTitle($"{items.Count} Element(e) löschen?")
            .SetMessage("Lokale Dateien werden vom Gerät entfernt. Dateien, die nur auf dem Server liegen, werden dort gelöscht.")
            .SetPositiveButton("Löschen", (s, e) => _ = DeleteItemsAsync(items))
            .SetNegativeButton("Abbrechen", (s, e) => { })
            .Show();
    }

    private async Task DeleteItemsAsync(List<MediaItem> items)
    {
        var localItems = items.Where(i => i.HasLocalCopy).ToList();
        var remoteOnlyItems = items.Where(i => i.LocationState == MediaLocationState.RemoteOnly).ToList();

        if (remoteOnlyItems.Count > 0 && _state.Settings.Server.IsConfigured)
        {
            try
            {
                await using var client = RemoteStorageClientFactory.Create(_state.Settings.Server);
                foreach (var r in remoteOnlyItems)
                {
                    if (!string.IsNullOrWhiteSpace(r.RemotePath))
                    {
                        await client.DeleteFileAsync(r.RemotePath);
                        _state.MarkRemoteDeleted(r);
                    }
                }
            }
            catch (Exception ex)
            {
                RunOnUiThread(() => Toast.MakeText(this, $"Server-Löschfehler: {ex.Message}", ToastLength.Long)?.Show());
            }
        }

        if (localItems.Count > 0)
        {
            var directlyDeleted = new List<MediaItem>();
            var needPrompt = new List<MediaItem>();

            foreach (var li in localItems)
            {
                if (await _state.LocalMedia.TryDeleteLocalDirectAsync(li))
                    directlyDeleted.Add(li);
                else
                    needPrompt.Add(li);
            }

            if (directlyDeleted.Count > 0)
                _state.MarkLocalDeleted(directlyDeleted);

            if (needPrompt.Count > 0)
            {
                var sender = _state.LocalMedia.CreateDeleteIntentSender(needPrompt);
                if (sender is not null)
                {
                    _pendingDeleteItems = needPrompt;
                    RunOnUiThread(() => StartIntentSenderForResult(sender, RequestDeleteSelected, null, 0, 0, 0));
                }
            }
        }

        RunOnUiThread(() =>
        {
            _adapter.ClearSelection();
            BindFolderItems();
        });
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == RequestDeleteSelected && resultCode == Result.Ok && _pendingDeleteItems.Count > 0)
        {
            _state.MarkLocalDeleted(_pendingDeleteItems);
            _pendingDeleteItems.Clear();
            _adapter.ClearSelection();
            BindFolderItems();
            Toast.MakeText(this, "Dateien gelöscht.", ToastLength.Short)?.Show();
        }
    }
}
