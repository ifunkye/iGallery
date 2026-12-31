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
            ? StringComparer.OrdinalIgnoreCase.GetHashCode(_items[position].Key)
            : position;

    public void UpdateData(IReadOnlyList<MediaItem> items, bool showFileNames)
    {
        var sameContent = _showFileNames == showFileNames && _items.Count == items.Count;
        if (sameContent)
        {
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

        _items.Clear();
        _items.AddRange(items);
        _showFileNames = showFileNames;
        _selectedKeys.IntersectWith(_items.Select(i => i.Key));
        if (_selectedKeys.Count == 0)
            IsSelectionMode = false;
        NotifyDataSetChanged();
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

    public void SelectAll()
    {
        if (_items.Count == 0)
            return;

        IsSelectionMode = true;
        foreach (var item in _items)
            _selectedKeys.Add(item.Key);
        NotifyDataSetChanged();
        SelectionChanged?.Invoke(_selectedKeys.Count);
    }

    public void ClearSelection()
    {
        IsSelectionMode = false;
        _selectedKeys.Clear();
        NotifyDataSetChanged();
        SelectionChanged?.Invoke(0);
    }

    public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
    {
        var view = LayoutInflater.From(parent.Context)!.Inflate(Resource.Layout.item_media_grid, parent, false)!;
        return new MediaViewHolder(view);
    }

    public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
    {
        if (holder is not MediaViewHolder vh) return;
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

        if (BackgroundBackupManager.Instance.IsItemUploading(item.Key))
        {
            vh.SyncState.SetImageResource(Resource.Drawable.ic_cloud_upload);
            vh.SyncState.SetColorFilter(global::Android.Graphics.Color.ParseColor("#F6AD55"));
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

        if (_showFileNames)
        {
            vh.FileName.Visibility = ViewStates.Visible;
            vh.FileName.Text = item.FileName;
        }
        else
        {
            vh.FileName.Visibility = ViewStates.Gone;
        }

        var isSelected = _selectedKeys.Contains(item.Key);
        vh.SelectionOverlay.Visibility = isSelected ? ViewStates.Visible : ViewStates.Gone;
        vh.SelectedCheck.Visibility = isSelected ? ViewStates.Visible : ViewStates.Gone;

        vh.ItemView.Click -= vh.ClickHandler;
        vh.ClickHandler = (_, _) =>
        {
            var adapterPos = vh.BindingAdapterPosition;
            if (adapterPos < 0 || adapterPos >= _items.Count)
                return;
            var currentItem = _items[adapterPos];
            if (IsSelectionMode)
                ToggleSelection(currentItem.Key, adapterPos);
            else
                ItemClicked?.Invoke(adapterPos, currentItem);
        };
        vh.ItemView.Click += vh.ClickHandler;

        vh.ItemView.LongClick -= vh.LongClickHandler;
        vh.LongClickHandler = (_, e) =>
        {
            var adapterPos = vh.BindingAdapterPosition;
            if (adapterPos >= 0 && adapterPos < _items.Count)
            {
                IsSelectionMode = true;
                ToggleSelection(_items[adapterPos].Key, adapterPos);
            }
            e.Handled = true;
        };
        vh.ItemView.LongClick += vh.LongClickHandler;

        vh.CancelLoad();
        var keyChanged = vh.BoundKey != item.Key;
        vh.BoundKey = item.Key;

        var cached = _thumbnails.TryGetMemoryCachedThumbnail(item, 320);
        if (cached is not null)
        {
            vh.ProgressRemote.Visibility = ViewStates.Gone;
            vh.Thumb.Alpha = 1f;
            vh.Thumb.SetImageBitmap(cached);
        }
        else
        {
            if (keyChanged)
            {
                vh.Thumb.Animate()?.Cancel();
                vh.Thumb.Alpha = 1f;
                vh.Thumb.SetImageResource(Resource.Drawable.ic_image_placeholder);
            }

            var isRemoteUncached = !item.HasLocalCopy && item.HasRemoteCopy && !_thumbnails.HasCachedThumbnail(item, 320);
            vh.ProgressRemote.Visibility = isRemoteUncached ? ViewStates.Visible : ViewStates.Gone;

            vh.LoadCts = new CancellationTokenSource();
            _ = LoadThumbAsync(vh, item, item.Key, isRemoteUncached, vh.LoadCts.Token);
        }
    }

    public override void OnViewRecycled(Java.Lang.Object holder)
    {
        base.OnViewRecycled(holder);
        if (holder is MediaViewHolder vh)
        {
            vh.CancelLoad();
            vh.BoundKey = string.Empty;
            vh.ProgressRemote.Visibility = ViewStates.Gone;
            vh.Thumb.Animate()?.Cancel();
            vh.Thumb.SetImageDrawable(null);
        }
    }

    private void ToggleSelection(string key, int pos)
    {
        if (!_selectedKeys.Add(key))
            _selectedKeys.Remove(key);

        if (_selectedKeys.Count == 0)
            IsSelectionMode = false;

        if (pos >= 0 && pos < _items.Count)
            NotifyItemChanged(pos);
        else
            NotifyDataSetChanged();

        SelectionChanged?.Invoke(_selectedKeys.Count);
    }

    private async Task LoadThumbAsync(MediaViewHolder vh, MediaItem item, string expectedKey, bool fadeIn, CancellationToken ct)
    {
        try
        {
            var bmp = await _thumbnails.LoadThumbnailAsync(item, 320, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;
            vh.Thumb.Post(() =>
            {
                if (vh.Thumb.Context is global::Android.App.Activity act && (act.IsFinishing || act.IsDestroyed)) return;
                if (vh.BoundKey != expectedKey || ct.IsCancellationRequested) return;
                vh.ProgressRemote.Visibility = ViewStates.Gone;
                if (bmp is not null && !bmp.IsRecycled)
                {
                    vh.Thumb.SetImageBitmap(bmp);
                    if (fadeIn)
                    {
                        vh.Thumb.Alpha = 0f;
                        vh.Thumb.Animate()?.Alpha(1f).SetDuration(140).Start();
                    }
                }
            });
        }
        catch (System.OperationCanceledException) { }
        catch { }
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
        public EventHandler? ClickHandler { get; set; }
        public EventHandler<View.LongClickEventArgs>? LongClickHandler { get; set; }

        public MediaViewHolder(View itemView) : base(itemView)
        {
            Thumb = itemView.FindViewById<ImageView>(Resource.Id.imgThumb)!;
            ProgressRemote = itemView.FindViewById<ProgressBar>(Resource.Id.progressRemoteLoad)!;
            VideoBadge = itemView.FindViewById<TextView>(Resource.Id.txtVideoBadge)!;
            Favorite = itemView.FindViewById<ImageView>(Resource.Id.imgFavorite)!;
            SyncState = itemView.FindViewById<ImageView>(Resource.Id.imgSyncState)!;
            FileName = itemView.FindViewById<TextView>(Resource.Id.txtFileName)!;
            SelectionOverlay = itemView.FindViewById<View>(Resource.Id.selectionOverlay)!;
            SelectedCheck = itemView.FindViewById<ImageView>(Resource.Id.imgSelectedCheck)!;
        }

        public void CancelLoad()
        {
            try { LoadCts?.Cancel(); } catch { }
            LoadCts?.Dispose();
            LoadCts = null;
        }
    }
}
