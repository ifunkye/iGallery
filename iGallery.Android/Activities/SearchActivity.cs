using Android.App;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using AndroidX.AppCompat.App;
using AndroidX.RecyclerView.Widget;
using Google.Android.Material.Button;
using Google.Android.Material.Chip;
using iGallery.Android.Services;
using iGallery.Core.Models;
using iGallery.Core.Services;

namespace iGallery.Android.Activities;

[Activity(Label = "KI-Suche", Theme = "@style/Theme.iGallery")]
public sealed class SearchActivity : AppCompatActivity
{
    public const string ExtraInitialQuery = "initial_query";
    public const string ExtraInitialFolderPath = "initial_folder_path";

    private GalleryAppState _state = null!;
    private string? _folderFilter;
    private List<MediaItem> _searchableMedia = new();
    private List<AiSearchResult> _results = new();
    private int _loadedResultCount;
    private GridLayoutManager _gridLayoutManager = null!;
    private const int SearchPageSize = 60;

    private EditText _editQuery = null!;
    private ImageButton _btnClear = null!;
    private TextView _txtAiStatus = null!;
    private ProgressBar _progressAi = null!;
    private MaterialButton _btnAnalyzeNow = null!;
    private HorizontalScrollView _scrollTopTags = null!;
    private ChipGroup _chipGroupTopTags = null!;
    private TextView _txtResultCount = null!;
    private RecyclerView _recycler = null!;
    private LinearLayout _emptyContainer = null!;
    private TextView _txtEmpty = null!;
    private SearchResultAdapter _adapter = null!;

    private Handler _debounceHandler = null!;
    private Java.Lang.Runnable? _debounceRunnable;
    private long _lastAiUiTickMs;
    private int _searchVersion;
    private bool _didInitialLoad;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(Resource.Layout.activity_search);
        UiHelpers.ApplyRootSystemBarInsets(this);

        _state = GalleryAppState.Get(this);
        _debounceHandler = new Handler(Looper.MainLooper!);
        _folderFilter = Intent?.GetStringExtra(ExtraInitialFolderPath);

        FindViewById<ImageButton>(Resource.Id.btnSearchBack)!.Click += (_, _) => Finish();
        _editQuery = FindViewById<EditText>(Resource.Id.editSearchQuery)!;
        _btnClear = FindViewById<ImageButton>(Resource.Id.btnSearchClear)!;
        _txtAiStatus = FindViewById<TextView>(Resource.Id.txtSearchAiStatus)!;
        _progressAi = FindViewById<ProgressBar>(Resource.Id.progressSearchAi)!;
        _btnAnalyzeNow = FindViewById<MaterialButton>(Resource.Id.btnSearchAnalyzeNow)!;
        _scrollTopTags = FindViewById<HorizontalScrollView>(Resource.Id.scrollTopTags)!;
        _chipGroupTopTags = FindViewById<ChipGroup>(Resource.Id.chipGroupTopTags)!;
        _txtResultCount = FindViewById<TextView>(Resource.Id.txtSearchResultCount)!;
        _recycler = FindViewById<RecyclerView>(Resource.Id.recyclerSearchResults)!;
        _emptyContainer = FindViewById<LinearLayout>(Resource.Id.searchEmptyContainer)!;
        _txtEmpty = FindViewById<TextView>(Resource.Id.txtSearchEmpty)!;

        var cols = Math.Clamp(_state.Settings.MediaGridColumns, 2, 5);
        _gridLayoutManager = new GridLayoutManager(this, cols);
        _recycler.SetLayoutManager(_gridLayoutManager);
        _recycler.HasFixedSize = true;
        _recycler.SetItemViewCacheSize(24);
        if (_recycler.GetItemAnimator() is SimpleItemAnimator sa)
            sa.SupportsChangeAnimations = false;

        _adapter = new SearchResultAdapter(_state.Thumbnails)
        {
            ItemClicked = OpenResultInViewer
        };
        _recycler.SetAdapter(_adapter);
        _recycler.AddOnScrollListener(new LazyScrollListener(TryLoadNextSearchPage));

        _btnClear.Click += (_, _) =>
        {
            _editQuery.Text = string.Empty;
            PerformSearch();
        };

        _btnAnalyzeNow.Click += (_, _) =>
        {
            if (_state.AiAnalyzer.IsBatchRunning)
            {
                _state.AiAnalyzer.CancelBatchAnalysis();
                return;
            }
            if (!_state.Settings.AiAnalysisEnabled)
            {
                Toast.MakeText(this, "KI-Analyse ist in den Einstellungen deaktiviert.", ToastLength.Short)?.Show();
                return;
            }
            var started = _state.AiAnalyzer.StartBatchAnalysis(_searchableMedia, reanalyzeAll: false);
            if (!started)
                Toast.MakeText(this, "Alle Medien sind bereits analysiert.", ToastLength.Short)?.Show();
        };

        _editQuery.TextChanged += (_, _) =>
        {
            var hasText = !string.IsNullOrEmpty(_editQuery.Text);
            _btnClear.Visibility = hasText ? ViewStates.Visible : ViewStates.Gone;
            ScheduleSearch();
        };

        _editQuery.EditorAction += (_, e) =>
        {
            if (e.ActionId == ImeAction.Search)
            {
                PerformSearch();
                HideKeyboard();
                e.Handled = true;
            }
        };

        var initialQuery = Intent?.GetStringExtra(ExtraInitialQuery);
        if (!string.IsNullOrWhiteSpace(initialQuery))
        {
            _editQuery.Text = initialQuery;
            _editQuery.SetSelection(initialQuery.Length);
        }
        else
        {
            _editQuery.RequestFocus();
        }

        UpdateAiStatusUi(_state.AiAnalyzer.LastProgress);
        _ = LoadSearchDataAsync();
    }

    protected override void OnResume()
    {
        base.OnResume();
        _state.AiAnalyzer.ProgressChanged += OnAiProgressChanged;
        _state.AiAnalyzer.ItemAnalyzed += OnItemAnalyzed;
        _state.AiAnalyzer.IndexLoaded += OnAiIndexLoaded;
        if (_didInitialLoad)
            _ = LoadSearchDataAsync();
        else
            _didInitialLoad = true;
    }

    protected override void OnPause()
    {
        base.OnPause();
        _state.AiAnalyzer.ProgressChanged -= OnAiProgressChanged;
        _state.AiAnalyzer.ItemAnalyzed -= OnItemAnalyzed;
        _state.AiAnalyzer.IndexLoaded -= OnAiIndexLoaded;
        if (_debounceRunnable is not null)
            _debounceHandler.RemoveCallbacks(_debounceRunnable);
    }

    private void OnAiIndexLoaded()
    {
        RunOnUiThread(() =>
        {
            if (IsFinishing || IsDestroyed) return;
            _ = LoadSearchDataAsync();
        });
    }

    private long _lastItemSearchTickMs;
    private int _loadVersion;

    public override void OnTrimMemory(TrimMemory level)
    {
        base.OnTrimMemory(level);
        if (level >= TrimMemory.RunningLow)
        {
            _state?.Thumbnails.TrimMemoryCaches();
            _state?.AiAnalyzer.TrimMemory();
        }
    }

    private async Task LoadSearchDataAsync()
    {
        var version = Interlocked.Increment(ref _loadVersion);
        try
        {
            await _state.AiAnalyzer.WaitForIndexLoadedAsync().ConfigureAwait(false);
            var media = await Task.Run(() =>
                !string.IsNullOrWhiteSpace(_folderFilter)
                    ? _state.GetItemsUnderPath(_folderFilter)
                    : _state.GetAllAccessibleMedia(includePrivate: _state.IsPrivateMode)).ConfigureAwait(false);
            var topTags = await Task.Run(() =>
                AiSearchService.GetTopTags(_state.AiAnalyzer.GetAllAnalysesSnapshot(), limit: 18)).ConfigureAwait(false);

            RunOnUiThread(() =>
            {
                if (IsFinishing || IsDestroyed || version != Volatile.Read(ref _loadVersion)) return;
                _searchableMedia = media;
                UpdateAiStatusUi(_state.AiAnalyzer.LastProgress);
                BindTopTagChips(topTags);
                PerformSearch();
            });
        }
        catch { }
    }

    private void OnAiProgressChanged(AiAnalysisProgress progress)
    {
        var now = System.Environment.TickCount64;
        if (progress.IsRunning && now - Interlocked.Read(ref _lastAiUiTickMs) < 150)
            return;
        Interlocked.Exchange(ref _lastAiUiTickMs, now);

        RunOnUiThread(() =>
        {
            if (IsFinishing || IsDestroyed) return;
            UpdateAiStatusUi(progress);
            if (!progress.IsRunning)
                _ = LoadSearchDataAsync();
        });
    }

    private void OnItemAnalyzed(string _)
    {
        if (string.IsNullOrWhiteSpace(_editQuery.Text)) return;
        var now = System.Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastItemSearchTickMs) < 350)
            return;
        Interlocked.Exchange(ref _lastItemSearchTickMs, now);
        RunOnUiThread(() =>
        {
            if (!IsFinishing && !IsDestroyed)
                ScheduleSearch();
        });
    }

    private void UpdateAiStatusUi(AiAnalysisProgress progress)
    {
        var totalLocal = _searchableMedia.Count(i =>
            (i.HasLocalCopy || _state.Settings.AiIncludeRemoteMedia) &&
            (i.IsImage || _state.Settings.AiIncludeVideos));
        var analyzed = _state.AiAnalyzer.AnalyzedCount;

        if (progress.IsRunning)
        {
            _txtAiStatus.Text = $"Analysiere {progress.Processed}/{progress.Total}: {progress.CurrentFileName}";
            _progressAi.Visibility = ViewStates.Visible;
            _progressAi.Max = Math.Max(1, progress.Total);
            _progressAi.Progress = progress.Processed;
            _btnAnalyzeNow.Text = "Stopp";
        }
        else
        {
            _progressAi.Visibility = ViewStates.Gone;
            var scope = !string.IsNullOrWhiteSpace(_folderFilter) ? $" ({MediaFileHelper.GetLeafFolderName(_folderFilter)})" : string.Empty;
            _txtAiStatus.Text = $"{analyzed} Medien im KI-Index · {totalLocal} bereit{scope}";
            _btnAnalyzeNow.Text = "Analysieren";
        }
    }

    private void BindTopTagChips(List<(string Label, int Count)> topTags)
    {
        _chipGroupTopTags.RemoveAllViews();
        if (topTags.Count == 0)
        {
            _scrollTopTags.Visibility = ViewStates.Gone;
            return;
        }

        _scrollTopTags.Visibility = ViewStates.Visible;
        foreach (var (label, count) in topTags)
        {
            var chip = new Chip(this)
            {
                Text = $"{label} ({count})",
                Checkable = false,
                Clickable = true
            };
            chip.TextSize = 12f;
            chip.ChipBackgroundColor = ColorStateList.ValueOf(Color.ParseColor("#1C222D"));
            chip.SetTextColor(Color.ParseColor("#E2E8F0"));
            chip.ChipStrokeWidth = UiHelpers.Dp(this, 1);
            chip.ChipStrokeColor = ColorStateList.ValueOf(Color.ParseColor("#2E3746"));
            chip.Click += (_, _) =>
            {
                _editQuery.Text = label;
                _editQuery.SetSelection(label.Length);
                PerformSearch();
                HideKeyboard();
            };
            _chipGroupTopTags.AddView(chip);
        }
    }

    private void ScheduleSearch()
    {
        if (_debounceRunnable is not null)
            _debounceHandler.RemoveCallbacks(_debounceRunnable);
        _debounceRunnable = new Java.Lang.Runnable(PerformSearch);
        _debounceHandler.PostDelayed(_debounceRunnable, 120);
    }

    private void PerformSearch()
    {
        var query = _editQuery.Text?.Trim() ?? string.Empty;
        var version = ++_searchVersion;

        if (string.IsNullOrWhiteSpace(query))
        {
            _results = new List<AiSearchResult>();
            _loadedResultCount = 0;
            _adapter.UpdateItems(_results);
            _txtResultCount.Visibility = ViewStates.Gone;
            _emptyContainer.Visibility = ViewStates.Visible;
            _txtEmpty.Text = _state.AiAnalyzer.AnalyzedCount == 0
                ? "Es wurden noch keine Medien mit der lokalen KI analysiert.\nTippe oben auf „Analysieren“, um Tags (z. B. Bär, Hund, Auto, Strand) zu erstellen."
                : "Gib einen Begriff ein (z.B. „Bär“, „Hund“, „Auto“, „Berg“) oder tippe oben auf ein Tag.";
            return;
        }

        var mediaSnapshot = _searchableMedia;
        _ = Task.Run(() =>
        {
            var snapshot = _state.AiAnalyzer.GetAllAnalysesSnapshot();
            var matched = AiSearchService.Search(mediaSnapshot, snapshot, query);
            RunOnUiThread(() =>
            {
                if (IsFinishing || IsDestroyed || version != _searchVersion)
                    return;

                _results = matched;
                _loadedResultCount = Math.Min(_results.Count, SearchPageSize);
                var initialSlice = _results.Count == _loadedResultCount
                    ? _results
                    : _results.Take(_loadedResultCount).ToList();
                _adapter.UpdateItems(initialSlice);

                if (_results.Count == 0)
                {
                    _txtResultCount.Visibility = ViewStates.Gone;
                    _emptyContainer.Visibility = ViewStates.Visible;
                    _txtEmpty.Text = $"Keine Treffer für „{query}“.\nTipp: Prüfe, ob alle Medien schon analysiert wurden, oder versuche einen allgemeineren Begriff (z. B. Tier, Natur, Auto).";
                }
                else
                {
                    _emptyContainer.Visibility = ViewStates.Gone;
                    _txtResultCount.Visibility = ViewStates.Visible;
                    _txtResultCount.Text = _results.Count == 1
                        ? $"1 Treffer für „{query}“"
                        : $"{_results.Count} Treffer für „{query}“";
                }
            });
        });
    }

    private void TryLoadNextSearchPage()
    {
        if (_loadedResultCount >= _results.Count)
            return;
        var lastVisible = _gridLayoutManager.FindLastVisibleItemPosition();
        if (lastVisible < _adapter.ItemCount - 18 && _recycler.CanScrollVertically(1))
            return;

        var take = Math.Min(SearchPageSize, _results.Count - _loadedResultCount);
        if (take <= 0) return;
        var slice = _results.GetRange(_loadedResultCount, take);
        _loadedResultCount += take;
        _adapter.AppendItems(slice);
    }

    private sealed class LazyScrollListener : RecyclerView.OnScrollListener
    {
        private readonly Action _onScrollCheck;
        public LazyScrollListener(Action onScrollCheck) => _onScrollCheck = onScrollCheck;
        public override void OnScrolled(RecyclerView recyclerView, int dx, int dy)
        {
            if (dy > 0) _onScrollCheck();
        }
    }

    private void OpenResultInViewer(int position)
    {
        if (_results.Count == 0 || position < 0 || position >= _results.Count)
            return;

        var keys = _results.Select(r => r.Item.Key).ToList();
        var token = _state.CreateViewerSession(keys);
        var intent = new Intent(this, typeof(MediaViewerActivity));
        intent.PutExtra(MediaViewerActivity.ExtraViewerSessionToken, token);
        intent.PutExtra(MediaViewerActivity.ExtraStartIndex, position);
        StartActivity(intent);
    }

    private void HideKeyboard()
    {
        var imm = GetSystemService(InputMethodService) as InputMethodManager;
        imm?.HideSoftInputFromWindow(_editQuery.WindowToken, HideSoftInputFlags.None);
    }

    private sealed class SearchResultAdapter : RecyclerView.Adapter
    {
        private readonly ThumbnailCacheService _thumbnails;
        private List<AiSearchResult> _items = new();

        public Action<int>? ItemClicked { get; set; }

        public SearchResultAdapter(ThumbnailCacheService thumbnails)
        {
            _thumbnails = thumbnails;
            HasStableIds = true;
        }

        public void UpdateItems(List<AiSearchResult> items)
        {
            _items = new List<AiSearchResult>(items);
            NotifyDataSetChanged();
        }

        public void AppendItems(List<AiSearchResult> moreItems)
        {
            if (moreItems.Count == 0) return;
            var start = _items.Count;
            _items.AddRange(moreItems);
            NotifyItemRangeInserted(start, moreItems.Count);
        }

        public override int ItemCount => _items.Count;

        public override long GetItemId(int position) =>
            position >= 0 && position < _items.Count
                ? Adapters.AdapterHelpers.ComputeStableId64(_items[position].Item.Key)
                : position;

        public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
        {
            var view = LayoutInflater.From(parent.Context)!.Inflate(Resource.Layout.item_search_result, parent, false)!;
            var vh = new ViewHolder(view);
            vh.ItemView.Click += (_, _) =>
            {
                var pos = vh.BindingAdapterPosition;
                if (pos >= 0 && pos < _items.Count)
                    ItemClicked?.Invoke(pos);
            };
            return vh;
        }

        public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
        {
            if (holder is not ViewHolder vh) return;
            var res = _items[position];
            var item = res.Item;

            vh.BoundKey = item.Key;
            vh.VideoBadge.Visibility = item.IsVideo ? ViewStates.Visible : ViewStates.Gone;
            if (item.IsVideo)
                vh.VideoBadge.Text = item.DurationMs > 0 ? item.FormattedDuration : "VIDEO";

            var tagLabel = res.MatchedTags.FirstOrDefault() ?? res.Analysis?.Tags.FirstOrDefault()?.Label;
            if (!string.IsNullOrWhiteSpace(tagLabel))
            {
                vh.TagBadge.Text = tagLabel;
                vh.TagBadge.Visibility = ViewStates.Visible;
            }
            else
            {
                vh.TagBadge.Visibility = ViewStates.Gone;
            }

            vh.CancelLoad();
            var cached = _thumbnails.TryGetMemoryCachedThumbnail(item, 320);
            if (cached is not null)
            {
                vh.ProgressRemote.Visibility = ViewStates.Gone;
                vh.Image.Alpha = 1f;
                vh.Image.SetImageBitmap(cached);
            }
            else
            {
                vh.Image.Animate()?.Cancel();
                vh.Image.Alpha = 1f;
                vh.Image.SetImageResource(Resource.Drawable.ic_image_placeholder);
                var isRemoteUncached = !item.HasLocalCopy && item.HasRemoteCopy && !_thumbnails.HasCachedThumbnail(item, 320);
                vh.ProgressRemote.Visibility = isRemoteUncached ? ViewStates.Visible : ViewStates.Gone;

                vh.LoadCts = new CancellationTokenSource();
                _ = LoadSearchThumbAsync(vh, item, item.Key, isRemoteUncached, vh.LoadCts.Token);
            }
        }

        private async Task LoadSearchThumbAsync(ViewHolder vh, MediaItem item, string expectedKey, bool fadeIn, CancellationToken ct)
        {
            try
            {
                var bmp = await _thumbnails.LoadThumbnailAsync(item, 320, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;
                vh.Image.Post(() =>
                {
                    if (vh.BoundKey != expectedKey || ct.IsCancellationRequested) return;
                    vh.ProgressRemote.Visibility = ViewStates.Gone;
                    if (bmp is not null && !bmp.IsRecycled)
                    {
                        vh.Image.SetImageBitmap(bmp);
                        if (fadeIn)
                        {
                            vh.Image.Alpha = 0f;
                            vh.Image.Animate()?.Alpha(1f).SetDuration(140).Start();
                        }
                    }
                });
            }
            catch (System.OperationCanceledException) { }
            catch { }
        }

        public override void OnViewRecycled(Java.Lang.Object holder)
        {
            base.OnViewRecycled(holder);
            if (holder is ViewHolder vh)
            {
                vh.CancelLoad();
                vh.BoundKey = string.Empty;
                vh.ProgressRemote.Visibility = ViewStates.Gone;
                vh.Image.Animate()?.Cancel();
                vh.Image.SetImageDrawable(null);
            }
        }

        private sealed class ViewHolder : RecyclerView.ViewHolder
        {
            public ImageView Image { get; }
            public ProgressBar ProgressRemote { get; }
            public TextView VideoBadge { get; }
            public TextView TagBadge { get; }
            public string BoundKey { get; set; } = string.Empty;
            public CancellationTokenSource? LoadCts { get; set; }

            public ViewHolder(View itemView) : base(itemView)
            {
                Image = itemView.FindViewById<ImageView>(Resource.Id.imgSearchThumb)!;
                ProgressRemote = itemView.FindViewById<ProgressBar>(Resource.Id.progressSearchRemoteLoad)!;
                VideoBadge = itemView.FindViewById<TextView>(Resource.Id.txtSearchVideoBadge)!;
                TagBadge = itemView.FindViewById<TextView>(Resource.Id.txtSearchTagBadge)!;
            }

            public void CancelLoad()
            {
                try { LoadCts?.Cancel(); } catch { }
                LoadCts?.Dispose();
                LoadCts = null;
            }
        }
    }
}
