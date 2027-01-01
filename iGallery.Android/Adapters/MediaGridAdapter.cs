using Android.Graphics;
using Android.Views;
using Android.Widget;
using AndroidX.RecyclerView.Widget;
using iGallery.Android.Services;
using iGallery.Core.Models;

namespace iGallery.Android.Adapters;

public sealed class MediaGridAdapter : RecyclerView.Adapter
{
    private readonly ThumbnailCacheService _thumbnails;
    private readonly List<MediaItem> _items = new();
    private readonly HashSet<string> _selectedKeys = new(StringComparer.OrdinalIgnoreCase);
    private bool _showFileNames;
    private int _lastActiveSetVersion = -1;

    public bool IsSelectionMode { get; private set; }
    public Action<int, MediaItem>? ItemClicked { get; set; }
    public Action<int>? SelectionChanged { get; set; }

    public MediaGridAdapter(ThumbnailCacheService thumbnails)
    {
        _thumbnails = thumbnails;
        HasStableIds = true;
    }

    public override int ItemCount => _items.Count;

    public override long GetItemId(int position) =>
        position >= 0 && position < _items.Count
            ? AdapterHelpers.ComputeStableId64(_items[position].Key)
            : position;

    public void NotifySyncStateChanged()
    {
        var ver = BackgroundBackupManager.Instance.ActiveSetVersion;
        if (ver == _lastActiveSetVersion) return;
        _lastActiveSetVersion = ver;
        if (_items.Count > 0)
            NotifyItemRangeChanged(0, _items.Count, AdapterHelpers.PayloadSyncState);
    }

    public void UpdateData(IReadOnlyList<MediaItem> items, bool showFileNames)
    {
        var activeVer = BackgroundBackupManager.Instance.ActiveSetVersion;
        var namesChanged = _showFileNames != showFileNames;

        if (!namesChanged && _items.Count == items.Count && _lastActiveSetVersion == activeVer)
        {
            var sameContent = true;
            for (var i = 0; i < items.Count; i++)
            {
                var a = _items[i];
                var b = items[i];
                if (a.Key != b.Key ||
                    a.LocationState != b.LocationState ||
                    a.IsFavorite != b.IsFavorite)
                {
                    sameContent = false;
                    break;
                }
            }
            if (sameContent)
                return;
        }

        _lastActiveSetVersion = activeVer;

        if (namesChanged || _items.Count == 0 || items.Count == 0)
        {
            _items.Clear();
            _items.AddRange(items);
            _showFileNames = showFileNames;
            ReconcileSelection();
            NotifyDataSetChanged();
            return;
        }

        var oldList = new List<MediaItem>(_items);
        var diff = DiffUtil.CalculateDiff(new MediaDiffCallback(oldList, items));
        _items.Clear();
        _items.AddRange(items);
        _showFileNames = showFileNames;
        ReconcileSelection();
        diff.DispatchUpdatesTo(this);
    }

    private void ReconcileSelection()
    {
        _selectedKeys.IntersectWith(_items.Select(i => i.Key));
        if (_selectedKeys.Count == 0)
            IsSelectionMode = false;
        SelectionChanged?.Invoke(_selectedKeys.Count);
    }

    public void AppendItems(IReadOnlyList<MediaItem> moreItems)
    {
        if (moreItems.Count == 0)
            return;

        var startIndex = _items.Count;
        _items.AddRange(moreItems);
        NotifyItemRangeInserted(startIndex, moreItems.Count);
    }

    public List<MediaItem> GetSelectedItems() =>
        _items.Where(i => _selectedKeys.Contains(i.Key)).ToList();

    public List<string> GetSelectedKeys() =>
        _selectedKeys.ToList();

    public void RestoreSelection(IEnumerable<string> keys)
    {
        _selectedKeys.Clear();
        foreach (var k in keys)
            _selectedKeys.Add(k);
        IsSelectionMode = _selectedKeys.Count > 0;
        if (_items.Count > 0)
            NotifyItemRangeChanged(0, _items.Count, AdapterHelpers.PayloadSelection);
        SelectionChanged?.Invoke(_selectedKeys.Count);
    }

    public void SelectAll()
    {
        if (_items.Count == 0)
            return;

        IsSelectionMode = true;
        foreach (var item in _items)
            _selectedKeys.Add(item.Key);
        NotifyItemRangeChanged(0, _items.Count, AdapterHelpers.PayloadSelection);
        SelectionChanged?.Invoke(_selectedKeys.Count);
    }

    public void ClearSelection()
    {
        IsSelectionMode = false;
        _selectedKeys.Clear();
        if (_items.Count > 0)
            NotifyItemRangeChanged(0, _items.Count, AdapterHelpers.PayloadSelection);
        SelectionChanged?.Invoke(0);
    }

    public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
    {
        var view = LayoutInflater.From(parent.Context)!.Inflate(Resource.Layout.item_media_grid, parent, false)!;
        var vh = new MediaViewHolder(view);

        vh.ItemView.Click += (_, _) =>
        {
            var pos = vh.BindingAdapterPosition;
            if (pos < 0 || pos >= _items.Count) return;
            if (IsSelectionMode)
                ToggleSelection(_items[pos].Key, pos);
            else
                ItemClicked?.Invoke(pos, _items[pos]);
        };

        vh.ItemView.LongClick += (_, e) =>
        {
            var pos = vh.BindingAdapterPosition;
            if (pos < 0 || pos >= _items.Count) return;
            IsSelectionMode = true;
            ToggleSelection(_items[pos].Key, pos);
            e.Handled = true;
        };

        return vh;
    }

    public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position, IList<Java.Lang.Object> payloads)
    {
        if (payloads is { Count: > 0 } && holder is MediaViewHolder vh && position >= 0 && position < _items.Count)
        {
            var item = _items[position];
            var handled = false;
            foreach (var p in payloads)
            {
                var tag = p?.ToString();
                if (tag == AdapterHelpers.PayloadSelection.ToString())
                {
                    BindSelection(vh, _selectedKeys.Contains(item.Key));
                    handled = true;
                }
                else if (tag == AdapterHelpers.PayloadSyncState.ToString())
                {
                    BindSyncState(vh, item);
                    handled = true;
                }
                else if (tag == AdapterHelpers.PayloadFavorite.ToString())
                {
                    vh.Favorite.Visibility = item.IsFavorite ? ViewStates.Visible : ViewStates.Gone;
                    handled = true;
                }
            }
            if (handled) return;
        }

        base.OnBindViewHolder(holder, position, payloads);
    }

    public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
    {
        if (holder is not MediaViewHolder vh || position < 0 || position >= _items.Count) return;
        var item = _items[position];

        if (item.IsVideo)
        {
            vh.VideoBadge.Visibility = ViewStates.Visible;
            vh.VideoBadge.Text = item.DurationMs > 0 ? item.FormattedDuration : "VIDEO";
        }
        else
        {
            vh.VideoBadge.Visibility = ViewStates.Gone;
        }

        vh.Favorite.Visibility = item.IsFavorite ? ViewStates.Visible : ViewStates.Gone;
        if (vh.Favorite.LayoutParameters is FrameLayout.LayoutParams favLp)
        {
            var bottomMarginDp = _showFileNames ? 22 : 5;
            favLp.BottomMargin = UiHelpers.Dp(vh.ItemView.Context!, bottomMarginDp);
            vh.Favorite.LayoutParameters = favLp;
        }

        BindSyncState(vh, item);

        if (_showFileNames)
        {
            vh.FileName.Visibility = ViewStates.Visible;
            vh.FileName.Text = item.FileName;
        }
        else
        {
            vh.FileName.Visibility = ViewStates.Gone;
        }

        BindSelection(vh, _selectedKeys.Contains(item.Key));

        vh.CancelLoad();
        vh.BoundKey = item.Key;
        const int targetSize = 320;

        var cached = _thumbnails.TryGetMemoryCachedThumbnail(item, targetSize);
        if (cached is not null)
        {
            vh.ProgressRemote.Visibility = ViewStates.Gone;
            vh.Thumb.Alpha = 1f;
            vh.Thumb.SetImageBitmap(cached);
            return;
        }

        vh.Thumb.SetImageResource(Resource.Drawable.ic_image_placeholder);
        var isRemotePending = !item.HasLocalCopy && item.HasRemoteCopy;
        vh.ProgressRemote.Visibility = isRemotePending ? ViewStates.Visible : ViewStates.Gone;
        vh.LoadCts = new CancellationTokenSource();
        var ct = vh.LoadCts.Token;
        _ = LoadThumbAsync(vh, item, item.Key, targetSize, isRemotePending, ct);
    }

    private static void BindSyncState(MediaViewHolder vh, MediaItem item)
    {
        if (BackgroundBackupManager.Instance.IsItemUploading(item.Key))
        {
            vh.SyncState.SetImageResource(Resource.Drawable.ic_cloud_upload);
            vh.SyncState.SetColorFilter(Color.ParseColor("#F6AD55"));
            UiHelpers.StartUploadPulseAnimation(vh.SyncState);
        }
        else
        {
            UiHelpers.StopUploadPulseAnimation(vh.SyncState);
            vh.SyncState.ClearColorFilter();
            vh.SyncState.SetImageResource(item.LocationState switch
            {
                MediaLocationState.BothLocalAndRemote => Resource.Drawable.ic_cloud_done,
                MediaLocationState.RemoteOnly => Resource.Drawable.ic_cloud_only,
                _ => Resource.Drawable.ic_phone_local
            });
        }
    }

    private static void BindSelection(MediaViewHolder vh, bool selected)
    {
        vh.SelectionOverlay.Visibility = selected ? ViewStates.Visible : ViewStates.Gone;
        vh.SelectedCheck.Visibility = selected ? ViewStates.Visible : ViewStates.Gone;
        var scale = selected ? 0.94f : 1f;
        vh.Thumb.ScaleX = scale;
        vh.Thumb.ScaleY = scale;
    }

    public override void OnViewRecycled(Java.Lang.Object holder)
    {
        base.OnViewRecycled(holder);
        if (holder is MediaViewHolder vh)
        {
            vh.CancelLoad();
            UiHelpers.StopUploadPulseAnimation(vh.SyncState);
        }
    }

    public override void OnViewDetachedFromWindow(Java.Lang.Object holder)
    {
        base.OnViewDetachedFromWindow(holder);
        if (holder is MediaViewHolder vh)
            UiHelpers.StopUploadPulseAnimation(vh.SyncState);
    }

    private void ToggleSelection(string key, int position)
    {
        if (!_selectedKeys.Add(key))
            _selectedKeys.Remove(key);

        if (_selectedKeys.Count == 0)
            IsSelectionMode = false;

        NotifyItemChanged(position, AdapterHelpers.PayloadSelection);
        SelectionChanged?.Invoke(_selectedKeys.Count);
    }

    private async Task LoadThumbAsync(MediaViewHolder vh, MediaItem item, string expectedKey, int targetSize, bool animateIn, CancellationToken ct)
    {
        Bitmap? bmp = null;
        try
        {
            bmp = await _thumbnails.LoadThumbnailAsync(item, targetSize, ct).ConfigureAwait(false);
        }
        catch (System.OperationCanceledException)
        {
            return;
        }
        catch
        {
            bmp = null;
        }

        if (ct.IsCancellationRequested) return;

        vh.Thumb.Post(() =>
        {
            if (vh.BoundKey != expectedKey || ct.IsCancellationRequested) return;
            vh.ProgressRemote.Visibility = ViewStates.Gone;
            if (bmp is not null && !bmp.IsRecycled)
            {
                if (animateIn)
                {
                    vh.Thumb.Alpha = 0f;
                    vh.Thumb.SetImageBitmap(bmp);
                    vh.Thumb.Animate()?.Alpha(1f).SetDuration(150).Start();
                }
                else
                {
                    vh.Thumb.Alpha = 1f;
                    vh.Thumb.SetImageBitmap(bmp);
                }
            }
        });
    }

    private sealed class MediaDiffCallback(IReadOnlyList<MediaItem> oldList, IReadOnlyList<MediaItem> newList) : DiffUtil.Callback
    {
        public override int OldListSize => oldList.Count;
        public override int NewListSize => newList.Count;

        public override bool AreItemsTheSame(int oldItemPosition, int newItemPosition) =>
            string.Equals(oldList[oldItemPosition].Key, newList[newItemPosition].Key, StringComparison.OrdinalIgnoreCase);

        public override bool AreContentsTheSame(int oldItemPosition, int newItemPosition)
        {
            var a = oldList[oldItemPosition];
            var b = newList[newItemPosition];
            return a.LocationState == b.LocationState
                && a.IsFavorite == b.IsFavorite
                && a.SizeBytes == b.SizeBytes
                && a.DateTakenUtc == b.DateTakenUtc;
        }
    }

    private sealed class MediaViewHolder : RecyclerView.ViewHolder
    {
        public ImageView Thumb { get; }
        public ProgressBar ProgressRemote { get; }
        public TextView VideoBadge { get; }
        public ImageView Favorite { get; }
        public ImageView SyncState { get; }
        public TextView FileName { get; }
        public View SelectionOverlay { get; }
        public ImageView SelectedCheck { get; }

        public string BoundKey { get; set; } = string.Empty;
        public CancellationTokenSource? LoadCts { get; set; }

        public MediaViewHolder(View itemView) : base(itemView)
        {
            Thumb = itemView.FindViewById<ImageView>(Resource.Id.imgThumb)!;
            ProgressRemote = itemView.FindViewById<ProgressBar>(Resource.Id.progressRemoteLoad)!;
            VideoBadge = itemView.FindViewById<TextView>(Resource.Id.txtVideoBadge)!;
            Favorite = itemView.FindViewById<ImageView>(Resource.Id.imgFavorite)!;
            SyncState = itemView.FindViewById<ImageView>(Resource.Id.imgSyncState)!;
            FileName = itemView.FindViewById<TextView>(Resource.Id.txtFileName)!;
            SelectionOverlay = itemView.FindViewById(Resource.Id.selectionOverlay)!;
            SelectedCheck = itemView.FindViewById<ImageView>(Resource.Id.imgSelectedCheck)!;
        }

        public void CancelLoad()
        {
            if (LoadCts is null) return;
            try { LoadCts.Cancel(); } catch { }
            LoadCts.Dispose();
            LoadCts = null;
        }
    }
}
