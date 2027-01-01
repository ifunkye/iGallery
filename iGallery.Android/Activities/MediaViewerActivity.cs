using System.Text;
using Android.App;
using Android.Content;
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.AppCompat.App;
using AndroidX.Core.Content;
using AndroidX.ViewPager2.Widget;
using Google.Android.Material.AppBar;
using Google.Android.Material.BottomSheet;
using Google.Android.Material.Button;
using Google.Android.Material.Dialog;
using iGallery.Android.Adapters;
using iGallery.Android.Services;
using iGallery.Core.Models;
using iGallery.Core.Services;
using AndroidExif = AndroidX.ExifInterface.Media.ExifInterface;
using AndroidUri = Android.Net.Uri;

namespace iGallery.Android.Activities;

[Activity(Label = "Ansicht", Theme = "@style/Theme.iGallery.Viewer")]
public sealed class MediaViewerActivity : AppCompatActivity
{
    public const string ExtraFolderName = "folder_name";
    public const string ExtraFolderPath = "folder_path";
    public const string ExtraStartIndex = "start_index";
    public const string ExtraSourceFilter = "source_filter";
    public const string ExtraStartSlideshow = "start_slideshow";
    public const string ExtraOpenSlideshowConfig = "open_slideshow_config";
    public const string ExtraRecursive = "recursive";
    public const string ExtraMediaKeys = "media_keys";
    public const string ExtraFavoritesOnly = "favorites_only";
    public const string ExtraMediaTypeFilter = "media_type_filter";
    private const int RequestDeleteCurrent = 3001;

    private GalleryAppState _state = null!;
    private string _folderPath = string.Empty;
    private string _folderName = string.Empty;
    private bool _recursive;
    private bool _favoritesOnly;
    private MediaType? _mediaTypeFilter;
    private string[]? _explicitMediaKeys;
    private MediaSourceFilter _sourceFilter = MediaSourceFilter.LocalAndRemote;
    private List<MediaItem> _items = new();
    private int _currentIndex;
    private bool _hudVisible = true;
    private bool _isSlideshowRunning;
    private bool _isSlideshowPaused;
    private Handler _slideshowHandler = null!;
    private Java.Lang.Runnable? _slideshowRunnable;
    private readonly Random _rng = new();
    private MediaItem? _pendingDeleteItem;

    private ViewPager2 _viewPager = null!;
    private MaterialToolbar _toolbar = null!;
    private LinearLayout _slideshowControlBar = null!;
    private TextView _txtSlideshowBadge = null!;
    public const string ExtraViewerSessionToken = "viewer_session_token";
    private string? _editedItemKey;
    private View _viewerRoot = null!;

    private TextView _btnSlideshowToggle = null!;
    private LinearLayout _bottomBar = null!;
    private MediaPagerAdapter _adapter = null!;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(Resource.Layout.activity_media_viewer);

        _state = GalleryAppState.Get(this);
        _folderPath = Intent?.GetStringExtra(ExtraFolderPath) ?? Intent?.GetStringExtra(ExtraFolderName) ?? string.Empty;
        _folderName = MediaFileHelper.GetLeafFolderName(_folderPath);
        _recursive = Intent?.GetBooleanExtra(ExtraRecursive, false) ?? false;
        var sessionToken = Intent?.GetStringExtra(ExtraViewerSessionToken);
        _explicitMediaKeys = !string.IsNullOrWhiteSpace(sessionToken)
            ? _state.GetViewerSession(sessionToken)?.ToArray()
            : Intent?.GetStringArrayExtra(ExtraMediaKeys);
        _currentIndex = Intent?.GetIntExtra(ExtraStartIndex, 0) ?? 0;
        _sourceFilter = (MediaSourceFilter)(Intent?.GetIntExtra(ExtraSourceFilter, 0) ?? 0);
        _favoritesOnly = Intent?.GetBooleanExtra(ExtraFavoritesOnly, false) ?? false;
        if (Intent?.HasExtra(ExtraMediaTypeFilter) == true)
            _mediaTypeFilter = (MediaType)Intent.GetIntExtra(ExtraMediaTypeFilter, 0);

        _viewerRoot = FindViewById(Resource.Id.viewerRoot)!;
        _toolbar = FindViewById<MaterialToolbar>(Resource.Id.toolbar)!;
        _slideshowControlBar = FindViewById<LinearLayout>(Resource.Id.slideshowControlBar)!;
        _txtSlideshowBadge = FindViewById<TextView>(Resource.Id.txtSlideshowBadge)!;
        _btnSlideshowToggle = FindViewById<TextView>(Resource.Id.btnSlideshowToggle)!;
        _bottomBar = FindViewById<LinearLayout>(Resource.Id.bottomBar)!;
        _viewPager = FindViewById<ViewPager2>(Resource.Id.viewPager)!;
        _slideshowHandler = new Handler(Looper.MainLooper!);

        UiHelpers.ApplySystemBarInsets(_toolbar, applyTop: true, applyBottom: false);
        UiHelpers.ApplySystemBarInsets(_bottomBar, applyTop: false, applyBottom: true);

        // Position slideshow pill cleanly below toolbar without padding the pill background itself.
        _toolbar.Post(() =>
        {
            if (IsFinishing || IsDestroyed) return;
            if (_slideshowControlBar.LayoutParameters is FrameLayout.LayoutParams slp)
            {
                slp.TopMargin = _toolbar.Height + UiHelpers.Dp(this, 8);
                _slideshowControlBar.LayoutParameters = slp;
            }
        });
        _bottomBar.Post(() =>
        {
            if (IsFinishing || IsDestroyed) return;
            _adapter?.SyncHudVisibility(_hudVisible, _bottomBar.Height);
        });

        _btnSlideshowToggle.Click += (_, _) =>
        {
            if (_isSlideshowRunning)
                PauseSlideshow();
            else if (_isSlideshowPaused)
                ResumeSlideshow();
        };
        FindViewById<ImageButton>(Resource.Id.btnSlideshowConfig)!.Click += (_, _) =>
        {
            PauseSlideshow();
            ShowSlideshowConfigDialog();
        };
        FindViewById<TextView>(Resource.Id.btnSlideshowStop)!.Click += (_, _) => StopSlideshow();

        SetSupportActionBar(_toolbar);
        _toolbar.NavigationClick += (_, _) => Finish();

        _adapter = new MediaPagerAdapter(_state.Thumbnails)
        {
            OverlayToggleRequested = ToggleHud,
            SwipeDismissProgress = dy =>
            {
                var clamped = Math.Max(0f, dy);
                var ratio = Math.Clamp(clamped / 500f, 0f, 1f);
                _viewPager.TranslationY = clamped;
                _viewPager.ScaleX = 1f - ratio * 0.14f;
                _viewPager.ScaleY = 1f - ratio * 0.14f;
                _viewerRoot.Alpha = 1f - ratio * 0.45f;
            },
            SwipeDismissFinished = dismiss =>
            {
                if (dismiss)
                {
                    Finish();
                    return;
                }
                _viewPager.Animate()?.TranslationY(0f).ScaleX(1f).ScaleY(1f).SetDuration(160).Start();
                _viewerRoot.Animate()?.Alpha(1f).SetDuration(160).Start();
            }
        };
        _viewPager.Adapter = _adapter;
        _viewPager.RegisterOnPageChangeCallback(new PageCallback(pos =>
        {
            _currentIndex = pos;
            _adapter.PauseAllVideosExcept(pos);
            UpdateToolbarMeta();
            PrefetchNeighbors(pos);
            if (_state.Cast.IsConnected)
            {
                var cur = GetCurrentItem();
                if (cur is not null)
                    _ = CastCurrentSafeAsync(cur);
            }
        }));

        FindViewById<MaterialButton>(Resource.Id.btnActionEdit)!.Click += (_, _) => _ = EditCurrentAsync();
        FindViewById<MaterialButton>(Resource.Id.btnActionInfo)!.Click += (_, _) => ShowInfoSheet();
        FindViewById<MaterialButton>(Resource.Id.btnActionServer)!.Click += (_, _) => ShowServerSheet();
        FindViewById<MaterialButton>(Resource.Id.btnActionShare)!.Click += (_, _) => _ = ShareCurrentAsync();
        FindViewById<MaterialButton>(Resource.Id.btnActionDelete)!.Click += (_, _) => ConfirmDeleteCurrent();

        ReloadItems(keepIndex: true);

        if (Intent?.GetBooleanExtra(ExtraOpenSlideshowConfig, false) == true)
            ShowSlideshowConfigDialog();
        else if (Intent?.GetBooleanExtra(ExtraStartSlideshow, false) == true)
            StartSlideshow();
    }

    protected override void OnResume()
    {
        base.OnResume();
        _state.Cast.StateChanged += OnCastStateChanged;
        if (!string.IsNullOrWhiteSpace(_editedItemKey))
        {
            var edited = _items.FirstOrDefault(i => i.Key.Equals(_editedItemKey, StringComparison.OrdinalIgnoreCase));
            if (edited is not null)
                _state.Thumbnails.Invalidate(edited);
            _editedItemKey = null;
            ReloadItems(keepIndex: true);
        }
        InvalidateOptionsMenu();
    }

    protected override void OnPause()
    {
        base.OnPause();
        _state.Cast.StateChanged -= OnCastStateChanged;
        _adapter.PauseAllVideos();
        if (_isSlideshowRunning)
            PauseSlideshow();
    }

    protected override void OnDestroy()
    {
        base.OnDestroy();
        StopSlideshowTimerOnly();
        _adapter.ReleaseAll();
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

    private async Task CastCurrentSafeAsync(MediaItem item)
    {
        try
        {
            await _state.Cast.CastMediaAsync(item).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            RunOnUiThread(() =>
            {
                if (!IsFinishing && !IsDestroyed)
                    Toast.MakeText(this, $"Cast-Fehler: {ex.Message}", ToastLength.Short)?.Show();
            });
        }
    }

    private void OnCastStateChanged()
    {
        RunOnUiThread(() =>
        {
            if (!IsFinishing && !IsDestroyed)
                InvalidateOptionsMenu();
        });
    }

    public override bool OnCreateOptionsMenu(IMenu? menu)
    {
        MenuInflater.Inflate(Resource.Menu.menu_viewer, menu);
        UpdateFavoriteIcon(menu?.FindItem(Resource.Id.action_favorite));
        var castItem = menu?.FindItem(Resource.Id.action_cast);
        castItem?.SetIcon(_state.Cast.IsConnected ? Resource.Drawable.ic_cast_connected : Resource.Drawable.ic_cast);
        var slideshowItem = menu?.FindItem(Resource.Id.action_slideshow);
        slideshowItem?.SetVisible(_items.Count > 1);
        var plItem = menu?.FindItem(Resource.Id.action_add_playlist);
        if (plItem is not null)
            plItem.SetVisible(GetCurrentItem()?.IsVideo == true);
        return true;
    }

    public override bool OnOptionsItemSelected(IMenuItem item)
    {
        switch (item.ItemId)
        {
            case Resource.Id.action_cast:
                _state.Cast.ShowCastDialog(this, GetCurrentItem());
                return true;

            case Resource.Id.action_slideshow:
                if (_isSlideshowRunning)
                    StopSlideshow();
                else
                    ShowSlideshowConfigDialog();
                return true;

            case Resource.Id.action_add_playlist:
                ShowAddToPlaylistDialog();
                return true;

            case Resource.Id.action_favorite:
                var current = GetCurrentItem();
                if (current is not null)
                {
                    _state.ToggleFavorite(current);
                    InvalidateOptionsMenu();
                }
                return true;

            case Resource.Id.action_info:
                ShowInfoSheet();
                return true;
        }
        return base.OnOptionsItemSelected(item);
    }

    private void ShowSlideshowConfigDialog()
    {
        var intervals = new[] { 1, 2, 3, 5, 8, 10, 15, 30 };
        var container = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var pad = UiHelpers.Dp(this, 20);
        container.SetPadding(pad, UiHelpers.Dp(this, 12), pad, 0);

        var lbl = new TextView(this) { Text = "Anzeigedauer pro Medium", TextSize = 14f };
        lbl.SetTextColor(global::Android.Graphics.Color.ParseColor("#F1F5F9"));
        var spinner = new Spinner(this);
        var adp = new ArrayAdapter<string>(this, global::Android.Resource.Layout.SimpleSpinnerItem, intervals.Select(s => $"{s} Sekunden").ToArray());
        adp.SetDropDownViewResource(global::Android.Resource.Layout.SimpleSpinnerDropDownItem);
        spinner.Adapter = adp;
        var curIdx = Array.IndexOf(intervals, _state.Settings.SlideshowIntervalSeconds);
        spinner.SetSelection(curIdx >= 0 ? curIdx : 3);

        var swShuffle = new CheckBox(this) { Text = "Zufallsmodus", Checked = _state.Settings.SlideshowShuffle };
        swShuffle.SetTextColor(global::Android.Graphics.Color.ParseColor("#F1F5F9"));
        var swLoop = new CheckBox(this) { Text = "Endlosschleife (Loop)", Checked = _state.Settings.SlideshowLoop };
        swLoop.SetTextColor(global::Android.Graphics.Color.ParseColor("#F1F5F9"));
        var swVideos = new CheckBox(this) { Text = "Videos einbeziehen", Checked = _state.Settings.SlideshowIncludeVideos };
        swVideos.SetTextColor(global::Android.Graphics.Color.ParseColor("#F1F5F9"));

        container.AddView(lbl);
        container.AddView(spinner);
        container.AddView(swShuffle);
        container.AddView(swLoop);
        container.AddView(swVideos);

        new MaterialAlertDialogBuilder(this)
            .SetTitle("Diashow-Einstellungen")
            .SetView(container)
            .SetPositiveButton("Starten", (_, _) =>
            {
                _state.Settings.SlideshowIntervalSeconds = intervals[spinner.SelectedItemPosition];
                _state.Settings.SlideshowShuffle = swShuffle.Checked;
                _state.Settings.SlideshowLoop = swLoop.Checked;
                _state.Settings.SlideshowIncludeVideos = swVideos.Checked;
                _state.SaveSettings();
                StartSlideshow();
            })
            .SetNegativeButton("Abbrechen", (_, _) => { })
            .Show();
    }

    private void StartSlideshow()
    {
        if (_items.Count <= 1) return;
        _isSlideshowRunning = true;
        _isSlideshowPaused = false;
        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
        _hudVisible = false;
        _toolbar.Visibility = ViewStates.Gone;
        _bottomBar.Visibility = ViewStates.Gone;
        UpdateSlideshowBar();
        ScheduleNextSlide();
    }

    private void PauseSlideshow()
    {
        if (!_isSlideshowRunning) return;
        _isSlideshowRunning = false;
        _isSlideshowPaused = true;
        StopSlideshowTimerOnly();
        Window?.ClearFlags(WindowManagerFlags.KeepScreenOn);
        UpdateSlideshowBar();
    }

    private void ResumeSlideshow()
    {
        if (_items.Count <= 1) return;
        _isSlideshowRunning = true;
        _isSlideshowPaused = false;
        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
        _hudVisible = false;
        _toolbar.Visibility = ViewStates.Gone;
        _bottomBar.Visibility = ViewStates.Gone;
        UpdateSlideshowBar();
        ScheduleNextSlide();
    }

    private void UpdateSlideshowBar()
    {
        if (_isSlideshowRunning)
        {
            _slideshowControlBar.Visibility = ViewStates.Visible;
            _txtSlideshowBadge.Text = $"Diashow ({_state.Settings.SlideshowIntervalSeconds}s)";
            _txtSlideshowBadge.SetTextColor(global::Android.Graphics.Color.ParseColor("#4FD1C5"));
            _btnSlideshowToggle.Text = "Pause";
        }
        else if (_isSlideshowPaused)
        {
            _slideshowControlBar.Visibility = ViewStates.Visible;
            _txtSlideshowBadge.Text = "Diashow pausiert";
            _txtSlideshowBadge.SetTextColor(global::Android.Graphics.Color.ParseColor("#F6AD55"));
            _btnSlideshowToggle.Text = "▶ Fortsetzen";
        }
        else
        {
            _slideshowControlBar.Visibility = ViewStates.Gone;
        }
    }

    private void ScheduleNextSlide()
    {
        StopSlideshowTimerOnly();
        if (!_isSlideshowRunning) return;

        var delayMs = Math.Max(1, _state.Settings.SlideshowIntervalSeconds) * 1000L;
        _slideshowRunnable = new Java.Lang.Runnable(() =>
        {
            if (!_isSlideshowRunning || _items.Count == 0) return;

            var eligible = _state.Settings.SlideshowIncludeVideos
                ? Enumerable.Range(0, _items.Count).ToList()
                : Enumerable.Range(0, _items.Count).Where(i => _items[i].IsImage).ToList();

            if (eligible.Count == 0)
            {
                PauseSlideshow();
                return;
            }

            int next;
            if (_state.Settings.SlideshowShuffle && eligible.Count > 1)
            {
                var pool = eligible.Where(i => i != _currentIndex).ToList();
                next = pool[_rng.Next(pool.Count)];
            }
            else
            {
                var posInEligible = eligible.IndexOf(_currentIndex);
                if (posInEligible >= 0 && posInEligible + 1 < eligible.Count)
                {
                    next = eligible[posInEligible + 1];
                }
                else if (_state.Settings.SlideshowLoop)
                {
                    next = eligible[0];
                }
                else
                {
                    PauseSlideshow();
                    return;
                }
            }

            _currentIndex = next;
            _viewPager.SetCurrentItem(_currentIndex, true);
            ScheduleNextSlide();
        });
        _slideshowHandler.PostDelayed(_slideshowRunnable, delayMs);
    }

    private void StopSlideshowTimerOnly()
    {
        if (_slideshowRunnable is not null)
        {
            _slideshowHandler.RemoveCallbacks(_slideshowRunnable);
            _slideshowRunnable = null;
        }
    }

    private void StopSlideshow()
    {
        _isSlideshowRunning = false;
        _isSlideshowPaused = false;
        StopSlideshowTimerOnly();
        Window?.ClearFlags(WindowManagerFlags.KeepScreenOn);
        UpdateSlideshowBar();
    }

    private void ShowAddToPlaylistDialog()
    {
        var current = GetCurrentItem();
        if (current is null || !current.IsVideo) return;

        var playlists = _state.Settings.VideoPlaylists;
        var names = playlists.Select(p => p.Name).Append("+ Neue Wiedergabeliste…").ToArray();

        new MaterialAlertDialogBuilder(this)
            .SetTitle("Zur Wiedergabeliste hinzufügen")
            .SetItems(names, (_, e) =>
            {
                if (e.Which < playlists.Count)
                {
                    _state.AddVideosToPlaylist(playlists[e.Which], [current]);
                    Toast.MakeText(this, $"Zu '{playlists[e.Which].Name}' hinzugefügt.", ToastLength.Short)?.Show();
                }
                else
                {
                    var input = new EditText(this) { Hint = "Name der Liste" };
                    input.SetTextColor(global::Android.Graphics.Color.ParseColor("#F1F5F9"));
                    var wrap = new FrameLayout(this);
                    wrap.SetPadding(UiHelpers.Dp(this, 20), UiHelpers.Dp(this, 8), UiHelpers.Dp(this, 20), 0);
                    wrap.AddView(input);

                    new MaterialAlertDialogBuilder(this)
                        .SetTitle("Neue Wiedergabeliste")
                        .SetView(wrap)
                        .SetPositiveButton("Erstellen & hinzufügen", (_, _) =>
                        {
                            var name = input.Text?.Trim();
                            if (string.IsNullOrWhiteSpace(name)) return;
                            var pl = new VideoPlaylist { Name = name };
                            _state.Settings.VideoPlaylists.Add(pl);
                            _state.AddVideosToPlaylist(pl, [current]);
                            Toast.MakeText(this, $"Zu '{name}' hinzugefügt.", ToastLength.Short)?.Show();
                        })
                        .SetNegativeButton("Abbrechen", (_, _) => { })
                        .Show();
                }
            })
            .SetNegativeButton("Abbrechen", (_, _) => { })
            .Show();
    }

    private void ReloadItems(bool keepIndex)
    {
        if (_explicitMediaKeys is { Length: > 0 })
        {
            _items = _state.FindMediaByKeys(_explicitMediaKeys);
        }
        else if (_recursive)
        {
            _items = _state.GetItemsUnderPath(_folderPath, _sourceFilter, _favoritesOnly, _mediaTypeFilter);
        }
        else
        {
            var (_, directItems) = _state.GetHierarchyLevel(_folderPath, _sourceFilter, _favoritesOnly, _mediaTypeFilter);
            _items = directItems;
        }

        if (_items.Count == 0)
        {
            Finish();
            return;
        }

        _currentIndex = keepIndex ? Math.Clamp(_currentIndex, 0, _items.Count - 1) : 0;
        _adapter.UpdateItems(_items);
        _viewPager.SetCurrentItem(_currentIndex, false);
        UpdateToolbarMeta();
    }

    private MediaItem? GetCurrentItem() =>
        _currentIndex >= 0 && _currentIndex < _items.Count ? _items[_currentIndex] : null;

    private void UpdateToolbarMeta()
    {
        var item = GetCurrentItem();
        if (item is null) return;

        _toolbar.Title = item.FileName;
        var stateLabel = item.LocationState switch
        {
            MediaLocationState.BothLocalAndRemote => "Lokal + Server",
            MediaLocationState.RemoteOnly => "Nur Server",
            _ => "Nur Lokal"
        };
        _toolbar.Subtitle = $"{UiHelpers.FormatDateTime(item.DateTakenUtc)} · {item.FormattedSize} · {stateLabel}";
        var serverBtn = FindViewById<MaterialButton>(Resource.Id.btnActionServer);
        if (serverBtn is not null)
            serverBtn.Visibility = _state.Settings.Server.IsConfigured || item.HasRemoteCopy
                ? ViewStates.Visible
                : ViewStates.Gone;
        InvalidateOptionsMenu();
    }

    private void PrefetchNeighbors(int pos)
    {
        if (pos + 1 < _items.Count)
            _state.Thumbnails.PrefetchFullImage(_items[pos + 1]);
        if (pos - 1 >= 0)
            _state.Thumbnails.PrefetchFullImage(_items[pos - 1]);
    }

    private void UpdateFavoriteIcon(IMenuItem? favItem)
    {
        var item = GetCurrentItem();
        if (favItem is null || item is null) return;
        favItem.SetIcon(item.IsFavorite ? Resource.Drawable.ic_star_filled : Resource.Drawable.ic_star_outline);
    }

    private void ToggleHud()
    {
        if (_isSlideshowRunning)
        {
            PauseSlideshow();
            _hudVisible = true;
            _toolbar.Visibility = ViewStates.Visible;
            _bottomBar.Visibility = ViewStates.Visible;
            return;
        }

        _hudVisible = !_hudVisible;
        var state = _hudVisible ? ViewStates.Visible : ViewStates.Gone;
        _toolbar.Visibility = state;
        _bottomBar.Visibility = state;
    }

    private async Task EditCurrentAsync()
    {
        var item = GetCurrentItem();
        if (item is null) return;

        string? editablePath = item.LocalPath;
        string? editableUri = item.ContentUri;

        if (!item.HasLocalCopy && item.HasRemoteCopy)
        {
            Toast.MakeText(this, "Lade Datei vom Server zum Bearbeiten…", ToastLength.Short)?.Show();
            try
            {
                editablePath = await _state.Thumbnails.GetOrDownloadRemoteFullFileAsync(item);
                editableUri = null;
            }
            catch (Exception ex)
            {
                Toast.MakeText(this, $"Download fehlgeschlagen: {ex.Message}", ToastLength.Long)?.Show();
                return;
            }
        }

        _editedItemKey = item.Key;
        if (item.IsImage)
        {
            var intent = new Intent(this, typeof(ImageEditorActivity));
            intent.PutExtra(ImageEditorActivity.ExtraContentUri, editableUri);
            intent.PutExtra(ImageEditorActivity.ExtraLocalPath, editablePath);
            intent.PutExtra(ImageEditorActivity.ExtraDirectoryName, item.DirectoryName);
            intent.PutExtra(ImageEditorActivity.ExtraFileName, item.FileName);
            StartActivity(intent);
        }
        else
        {
            var intent = new Intent(this, typeof(VideoEditorActivity));
            intent.PutExtra(VideoEditorActivity.ExtraContentUri, editableUri);
            intent.PutExtra(VideoEditorActivity.ExtraLocalPath, editablePath);
            intent.PutExtra(VideoEditorActivity.ExtraDirectoryName, item.DirectoryName);
            intent.PutExtra(VideoEditorActivity.ExtraFileName, item.FileName);
            StartActivity(intent);
        }
    }

    private void ShowServerSheet()
    {
        var item = GetCurrentItem();
        if (item is null) return;

        var dialog = new BottomSheetDialog(this);
        var view = LayoutInflater.Inflate(Resource.Layout.sheet_server_actions, null)!;
        dialog.SetContentView(view);

        view.FindViewById<TextView>(Resource.Id.txtSheetTitle)!.Text = item.FileName;
        view.FindViewById<TextView>(Resource.Id.txtSheetSubtitle)!.Text = item.LocationState switch
        {
            MediaLocationState.BothLocalAndRemote => "Synchronisiert (Lokal & Server vorhanden)",
            MediaLocationState.RemoteOnly => $"Nur auf dem Server: {item.RemotePath}",
            _ => "Nur lokal auf diesem Gerät"
        };

        var btnKeep = view.FindViewById<MaterialButton>(Resource.Id.btnSheetUploadKeep)!;
        var btnUploadDel = view.FindViewById<MaterialButton>(Resource.Id.btnSheetUploadDelete)!;
        var btnDownload = view.FindViewById<MaterialButton>(Resource.Id.btnSheetDownload)!;
        var btnDelRemote = view.FindViewById<MaterialButton>(Resource.Id.btnSheetDeleteRemote)!;

        btnKeep.Visibility = item.HasLocalCopy ? ViewStates.Visible : ViewStates.Gone;
        btnUploadDel.Visibility = item.HasLocalCopy ? ViewStates.Visible : ViewStates.Gone;
        btnDownload.Visibility = item.LocationState == MediaLocationState.RemoteOnly ? ViewStates.Visible : ViewStates.Gone;
        btnDelRemote.Visibility = item.HasRemoteCopy ? ViewStates.Visible : ViewStates.Gone;

        btnKeep.Click += (_, _) =>
        {
            dialog.Dismiss();
            _ = RunSingleUploadAsync(item, UploadBehavior.KeepLocal);
        };
        btnUploadDel.Click += (_, _) =>
        {
            dialog.Dismiss();
            _ = RunSingleUploadAsync(item, UploadBehavior.DeleteLocalAfterUpload);
        };
        btnDownload.Click += (_, _) =>
        {
            dialog.Dismiss();
            _ = DownloadToDeviceAsync(item);
        };
        btnDelRemote.Click += (_, _) =>
        {
            dialog.Dismiss();
            _ = DeleteRemoteOnlyAsync(item);
        };

        dialog.Show();
    }

    private async Task RunSingleUploadAsync(MediaItem item, UploadBehavior behavior)
    {
        var started = await UiHelpers.StartBackgroundUploadAsync(this, [item], behavior, item.DirectoryName);
        if (started)
            UpdateToolbarMeta();
    }

    private async Task DownloadToDeviceAsync(MediaItem item)
    {
        try
        {
            Toast.MakeText(this, "Lade herunter…", ToastLength.Short)?.Show();
            var cachedPath = await _state.Thumbnails.GetOrDownloadRemoteFullFileAsync(item);
            if (string.IsNullOrWhiteSpace(cachedPath))
            {
                Toast.MakeText(this, "Download fehlgeschlagen.", ToastLength.Long)?.Show();
                return;
            }

            await _state.LocalMedia.CopyFileToMediaStoreAsync(cachedPath, item).ConfigureAwait(false);
            await _state.RefreshCatalogAsync(includeRemote: false).ConfigureAwait(false);
            RunOnUiThread(() =>
            {
                if (IsFinishing || IsDestroyed) return;
                Toast.MakeText(this, $"'{item.FileName}' lokal gespeichert.", ToastLength.Short)?.Show();
                ReloadItems(keepIndex: true);
            });
        }
        catch (Exception ex)
        {
            RunOnUiThread(() =>
            {
                if (!IsFinishing && !IsDestroyed)
                    Toast.MakeText(this, $"Fehler: {ex.Message}", ToastLength.Long)?.Show();
            });
        }
    }

    private async Task<bool> DeleteRemoteOnlyAsync(MediaItem item, bool reloadAfter = true)
    {
        if (string.IsNullOrWhiteSpace(item.RemotePath) || !_state.Settings.Server.IsConfigured)
            return false;

        try
        {
            await using var client = RemoteStorageClientFactory.Create(_state.Settings.Server);
            await client.DeleteFileAsync(item.RemotePath).ConfigureAwait(false);
            _state.MarkRemoteDeleted(item);
            RunOnUiThread(() =>
            {
                if (IsFinishing || IsDestroyed) return;
                if (reloadAfter)
                {
                    Toast.MakeText(this, "Vom Server gelöscht.", ToastLength.Short)?.Show();
                    ReloadItems(keepIndex: true);
                }
            });
            return true;
        }
        catch (Exception ex)
        {
            RunOnUiThread(() =>
            {
                if (!IsFinishing && !IsDestroyed)
                    Toast.MakeText(this, $"Fehler: {ex.Message}", ToastLength.Long)?.Show();
            });
            return false;
        }
    }

    private async Task ShareCurrentAsync()
    {
        var item = GetCurrentItem();
        if (item is null) return;

        try
        {
            AndroidUri? shareUri = null;
            if (item.HasLocalCopy && !string.IsNullOrWhiteSpace(item.ContentUri))
            {
                shareUri = AndroidUri.Parse(item.ContentUri);
            }
            else if (item.HasLocalCopy && !string.IsNullOrWhiteSpace(item.LocalPath) && File.Exists(item.LocalPath))
            {
                shareUri = FileProvider.GetUriForFile(this, $"{PackageName}.fileprovider", new Java.IO.File(item.LocalPath));
            }
            else if (item.HasRemoteCopy)
            {
                Toast.MakeText(this, "Bereite Datei zum Teilen vor…", ToastLength.Short)?.Show();
                var path = await _state.Thumbnails.GetOrDownloadRemoteFullFileAsync(item);
                if (!string.IsNullOrWhiteSpace(path))
                    shareUri = FileProvider.GetUriForFile(this, $"{PackageName}.fileprovider", new Java.IO.File(path));
            }

            if (shareUri is null) return;

            var intent = new Intent(Intent.ActionSend);
            intent.SetType(item.MimeType);
            intent.PutExtra(Intent.ExtraStream, shareUri);
            intent.AddFlags(ActivityFlags.GrantReadUriPermission);
            StartActivity(Intent.CreateChooser(intent, "Medien teilen"));
        }
        catch (Exception ex)
        {
            Toast.MakeText(this, $"Teilen fehlgeschlagen: {ex.Message}", ToastLength.Long)?.Show();
        }
    }

    private void ConfirmDeleteCurrent()
    {
        var item = GetCurrentItem();
        if (item is null) return;

        var msg = item.LocationState == MediaLocationState.BothLocalAndRemote
            ? "Diese Datei ist lokal und auf dem Server vorhanden. Möchtest du nur die lokale Kopie löschen oder beide?"
            : "Möchtest du diese Datei wirklich löschen?";

        var builder = new MaterialAlertDialogBuilder(this)
            .SetTitle("Löschen")
            .SetMessage(msg)
            .SetNegativeButton("Abbrechen", (s, e) => { });

        if (item.LocationState == MediaLocationState.BothLocalAndRemote)
        {
            builder.SetPositiveButton("Nur lokal", (s, e) => _ = DeleteLocalCurrentAsync(item));
            builder.SetNeutralButton("Lokal & Server", (s, e) => _ = DeleteBothCurrentAsync(item));
        }
        else if (item.HasLocalCopy)
        {
            builder.SetPositiveButton("Löschen", (s, e) => _ = DeleteLocalCurrentAsync(item));
        }
        else
        {
            builder.SetPositiveButton("Vom Server löschen", (s, e) => _ = DeleteRemoteOnlyAsync(item));
        }

        builder.Show();
    }

    private async Task DeleteBothCurrentAsync(MediaItem item)
    {
        var remoteDeleted = await DeleteRemoteOnlyAsync(item, reloadAfter: false);
        if (!remoteDeleted)
        {
            RunOnUiThread(() =>
            {
                if (!IsFinishing && !IsDestroyed)
                    Toast.MakeText(this, "Server-Löschung fehlgeschlagen – lokale Kopie wurde sicherheitshalber behalten.", ToastLength.Long)?.Show();
            });
            return;
        }
        await DeleteLocalCurrentAsync(item);
    }

    private async Task DeleteLocalCurrentAsync(MediaItem item)
    {
        if (await _state.LocalMedia.TryDeleteLocalDirectAsync(item))
        {
            _state.MarkLocalDeleted([item]);
            RunOnUiThread(() => ReloadItems(keepIndex: true));
            return;
        }

        var sender = _state.LocalMedia.CreateDeleteIntentSender([item]);
        if (sender is not null)
        {
            _pendingDeleteItem = item;
            RunOnUiThread(() => StartIntentSenderForResult(sender, RequestDeleteCurrent, null, 0, 0, 0));
        }
    }

    private void ShowInfoSheet()
    {
        var item = GetCurrentItem();
        if (item is null) return;
        MediaInfoSheetHelper.Show(this, _state, item);
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == RequestDeleteCurrent && resultCode == Result.Ok && _pendingDeleteItem is not null)
        {
            _state.MarkLocalDeleted([_pendingDeleteItem]);
            _pendingDeleteItem = null;
            ReloadItems(keepIndex: true);
        }
    }

    private sealed class PageCallback : ViewPager2.OnPageChangeCallback
    {
        private readonly Action<int> _onChanged;
        public PageCallback(Action<int> onChanged) => _onChanged = onChanged;
        public override void OnPageSelected(int position) => _onChanged(position);
    }
}
