using Android.Graphics;
using Android.Views;
using Android.Widget;
using AndroidX.RecyclerView.Widget;
using iGallery.Android.Services;
using iGallery.Core.Models;

namespace iGallery.Android.Adapters;

public sealed class FolderAdapter : RecyclerView.Adapter
{
    private readonly ThumbnailCacheService _thumbnails;
    private readonly List<MediaFolder> _folders = new();
    private readonly HashSet<string> _selectedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _autoBackupPaths = new(StringComparer.OrdinalIgnoreCase);
    private FolderViewMode _viewMode = FolderViewMode.LargeGrid;
    private int _lastActiveSetVersion = -1;

    public bool IsSelectionMode { get; private set; }
    public bool AllowMultiSelect { get; set; } = true;
    public Action<MediaFolder>? FolderClicked { get; set; }
    public Action<MediaFolder, View>? FolderMoreClicked { get; set; }
    public Action<int>? SelectionChanged { get; set; }

    public FolderAdapter(ThumbnailCacheService thumbnails)
    {
        _thumbnails = thumbnails;
        HasStableIds = true;
    }

    public override int ItemCount => _folders.Count;

    private static string GetFolderKey(MediaFolder f) =>
        string.IsNullOrWhiteSpace(f.FullPath) ? f.Name : f.FullPath;

    public override long GetItemId(int position) =>
        position >= 0 && position < _folders.Count
            ? AdapterHelpers.ComputeStableId64(GetFolderKey(_folders[position]))
            : position;

    public void SetAutoBackupFolders(IEnumerable<string>? autoBackupFolders)
    {
        _autoBackupPaths.Clear();
        if (autoBackupFolders is not null)
        {
            foreach (var f in autoBackupFolders)
            {
                if (!string.IsNullOrWhiteSpace(f))
                    _autoBackupPaths.Add(f);
            }
        }
    }

    public void NotifySyncStateChanged()
    {
        var ver = BackgroundBackupManager.Instance.ActiveSetVersion;
        if (ver == _lastActiveSetVersion) return;
        _lastActiveSetVersion = ver;
        if (_folders.Count > 0)
            NotifyItemRangeChanged(0, _folders.Count, AdapterHelpers.PayloadSyncState);
    }

    public void UpdateData(IReadOnlyList<MediaFolder> folders, FolderViewMode mode, IEnumerable<string>? autoBackupFolders = null)
    {
        if (autoBackupFolders is not null)
            SetAutoBackupFolders(autoBackupFolders);

        var activeVer = BackgroundBackupManager.Instance.ActiveSetVersion;
        var modeChanged = _viewMode != mode;

        if (!modeChanged && _folders.Count == folders.Count && _lastActiveSetVersion == activeVer)
        {
            var sameContent = true;
            for (var i = 0; i < folders.Count; i++)
            {
                var a = _folders[i];
                var b = folders[i];
                if (GetFolderKey(a) != GetFolderKey(b) ||
                    a.TotalCount != b.TotalCount ||
                    a.LocalCount != b.LocalCount ||
                    a.RemoteCount != b.RemoteCount ||
                    a.SyncedCount != b.SyncedCount ||
                    a.SubfolderCount != b.SubfolderCount ||
                    a.CoverItem?.Key != b.CoverItem?.Key)
                {
                    sameContent = false;
                    break;
                }
            }
            if (sameContent)
                return;
        }

        _lastActiveSetVersion = activeVer;

        if (modeChanged || _folders.Count == 0 || folders.Count == 0)
        {
            _folders.Clear();
            _folders.AddRange(folders);
            _viewMode = mode;
            ReconcileSelection();
            NotifyDataSetChanged();
            return;
        }

        var oldList = new List<MediaFolder>(_folders);
        var diffResult = DiffUtil.CalculateDiff(new FolderDiffCallback(oldList, folders));
        _folders.Clear();
        _folders.AddRange(folders);
        ReconcileSelection();
        diffResult.DispatchUpdatesTo(this);
    }

    private void ReconcileSelection()
    {
        if (_selectedPaths.Count == 0) return;
        _selectedPaths.IntersectWith(_folders.Select(GetFolderKey));
        if (_selectedPaths.Count == 0)
            IsSelectionMode = false;
        SelectionChanged?.Invoke(_selectedPaths.Count);
    }

    public List<MediaFolder> GetSelectedFolders() =>
        _folders.Where(f => _selectedPaths.Contains(GetFolderKey(f))).ToList();

    public void RestoreSelection(IEnumerable<string> keys)
    {
        _selectedPaths.Clear();
        foreach (var k in keys)
            _selectedPaths.Add(k);
        IsSelectionMode = _selectedPaths.Count > 0;
        if (_folders.Count > 0)
            NotifyItemRangeChanged(0, _folders.Count, AdapterHelpers.PayloadSelection);
        SelectionChanged?.Invoke(_selectedPaths.Count);
    }

    public void ClearSelection()
    {
        IsSelectionMode = false;
        _selectedPaths.Clear();
        if (_folders.Count > 0)
            NotifyItemRangeChanged(0, _folders.Count, AdapterHelpers.PayloadSelection);
        SelectionChanged?.Invoke(0);
    }

    public override int GetItemViewType(int position) =>
        _viewMode == FolderViewMode.List ? 1 : 0;

    public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
    {
        var layoutId = viewType == 1 ? Resource.Layout.item_folder_list : Resource.Layout.item_folder_grid;
        var view = LayoutInflater.From(parent.Context)!.Inflate(layoutId, parent, false)!;
        var vh = new FolderViewHolder(view);

        vh.ItemView.Click += (_, _) =>
        {
            var pos = vh.BindingAdapterPosition;
            if (pos < 0 || pos >= _folders.Count) return;
            var folder = _folders[pos];
            if (AllowMultiSelect && IsSelectionMode)
                ToggleSelection(GetFolderKey(folder), pos);
            else
                FolderClicked?.Invoke(folder);
        };

        vh.ItemView.LongClick += (_, e) =>
        {
            var pos = vh.BindingAdapterPosition;
            if (pos < 0 || pos >= _folders.Count) return;
            var folder = _folders[pos];
            if (AllowMultiSelect)
            {
                IsSelectionMode = true;
                ToggleSelection(GetFolderKey(folder), pos);
                e.Handled = true;
            }
            else
            {
                FolderMoreClicked?.Invoke(folder, vh.BtnMore);
                e.Handled = true;
            }
        };

        vh.BtnMore.Click += (_, _) =>
        {
            var pos = vh.BindingAdapterPosition;
            if (pos < 0 || pos >= _folders.Count) return;
            var folder = _folders[pos];
            if (AllowMultiSelect && IsSelectionMode)
                ToggleSelection(GetFolderKey(folder), pos);
            else
                FolderMoreClicked?.Invoke(folder, vh.BtnMore);
        };

        return vh;
    }

    public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position, IList<Java.Lang.Object> payloads)
    {
        if (payloads is { Count: > 0 } && holder is FolderViewHolder vh && position >= 0 && position < _folders.Count)
        {
            var folder = _folders[position];
            var folderKey = GetFolderKey(folder);
            var handled = false;
            foreach (var p in payloads)
            {
                var tag = p?.ToString();
                if (tag == AdapterHelpers.PayloadSelection.ToString())
                {
                    BindSelection(vh, _selectedPaths.Contains(folderKey));
                    handled = true;
                }
                else if (tag == AdapterHelpers.PayloadSyncState.ToString())
                {
                    BindSyncBadges(vh, folder, folderKey);
                    handled = true;
                }
            }
            if (handled) return;
        }

        base.OnBindViewHolder(holder, position, payloads);
    }

    public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
    {
        if (holder is not FolderViewHolder vh || position < 0 || position >= _folders.Count) return;
        var folder = _folders[position];
        var folderKey = GetFolderKey(folder);

        vh.Title.Text = folder.Name;
        var dateText = UiHelpers.FormatDate(folder.LatestDateUtc);

        if (_viewMode == FolderViewMode.List)
        {
            if (vh.ThumbCount is not null)
                vh.ThumbCount.Text = folder.TotalCount.ToString();

            vh.Meta.Text = folder.SubfolderCount > 0
                ? $"{folder.SubfolderCount} Unterordner · {dateText} · {folder.FormattedSize}"
                : $"{dateText} · {folder.FormattedSize}";
        }
        else
        {
            vh.Meta.Text = folder.SubfolderCount > 0
                ? $"{folder.SubfolderCount} Ordner · {folder.TotalCount} · {dateText}"
                : $"{folder.TotalCount} · {dateText}";
        }

        BindSyncBadges(vh, folder, folderKey);
        BindSelection(vh, _selectedPaths.Contains(folderKey));

        vh.CancelLoad();
        var cover = folder.CoverItem;
        if (cover is null)
        {
            vh.Cover.SetImageResource(Resource.Drawable.ic_image_placeholder);
            vh.ProgressCover.Visibility = ViewStates.Gone;
            vh.BoundKey = string.Empty;
            return;
        }

        vh.BoundKey = cover.Key;
        var targetSize = 480;

        var cached = _thumbnails.TryGetMemoryCachedThumbnail(cover, targetSize);
        if (cached is not null)
        {
            vh.ProgressCover.Visibility = ViewStates.Gone;
            vh.Cover.Alpha = 1f;
            vh.Cover.SetImageBitmap(cached);
            return;
        }

        vh.Cover.SetImageResource(Resource.Drawable.ic_image_placeholder);
        var isRemotePending = !cover.HasLocalCopy && cover.HasRemoteCopy;
        vh.ProgressCover.Visibility = isRemotePending ? ViewStates.Visible : ViewStates.Gone;
        vh.LoadCts = new CancellationTokenSource();
        var ct = vh.LoadCts.Token;
        _ = LoadCoverAsync(vh, cover, cover.Key, targetSize, isRemotePending, ct);
    }

    private void BindSyncBadges(FolderViewHolder vh, MediaFolder folder, string folderKey)
    {
        var isUploading = BackgroundBackupManager.Instance.IsFolderUploading(folderKey) ||
                          BackgroundBackupManager.Instance.IsFolderUploading(folder.Name);

        var hasLocal = folder.LocalCount > 0 && folder.SyncedCount < folder.LocalCount;
        var hasSynced = folder.SyncedCount > 0;
        var hasRemoteOnly = folder.RemoteCount > folder.SyncedCount;
        var hasAutoSync = _autoBackupPaths.Contains(folderKey) || _autoBackupPaths.Contains(folder.Name);

        vh.BadgeLocal.Visibility = hasLocal ? ViewStates.Visible : ViewStates.Gone;
        vh.BadgeSynced.Visibility = hasSynced ? ViewStates.Visible : ViewStates.Gone;
        vh.BadgeRemote.Visibility = hasRemoteOnly ? ViewStates.Visible : ViewStates.Gone;
        if (vh.BadgeAutoSync is not null)
            vh.BadgeAutoSync.Visibility = hasAutoSync ? ViewStates.Visible : ViewStates.Gone;

        if (isUploading)
        {
            vh.BadgeUploading.Visibility = ViewStates.Visible;
            UiHelpers.StartUploadPulseAnimation(vh.BadgeUploading);
        }
        else
        {
            UiHelpers.StopUploadPulseAnimation(vh.BadgeUploading);
            vh.BadgeUploading.Visibility = ViewStates.Gone;
        }

        vh.BadgePill.Visibility = (hasLocal || hasSynced || hasRemoteOnly || hasAutoSync || isUploading)
            ? ViewStates.Visible
            : ViewStates.Gone;
    }

    private static void BindSelection(FolderViewHolder vh, bool selected)
    {
        vh.SelectionOverlay.Visibility = selected ? ViewStates.Visible : ViewStates.Gone;
        vh.SelectedCheck.Visibility = selected ? ViewStates.Visible : ViewStates.Gone;
        var targetScale = selected ? 0.96f : 1f;
        vh.ItemView.ScaleX = targetScale;
        vh.ItemView.ScaleY = targetScale;
    }

    public override void OnViewRecycled(Java.Lang.Object holder)
    {
        base.OnViewRecycled(holder);
        if (holder is FolderViewHolder vh)
        {
            vh.CancelLoad();
            UiHelpers.StopUploadPulseAnimation(vh.BadgeUploading);
        }
    }

    public override void OnViewDetachedFromWindow(Java.Lang.Object holder)
    {
        base.OnViewDetachedFromWindow(holder);
        if (holder is FolderViewHolder vh)
            UiHelpers.StopUploadPulseAnimation(vh.BadgeUploading);
    }

    private void ToggleSelection(string folderKey, int position)
    {
        if (!_selectedPaths.Add(folderKey))
            _selectedPaths.Remove(folderKey);

        if (_selectedPaths.Count == 0)
            IsSelectionMode = false;

        NotifyItemChanged(position, AdapterHelpers.PayloadSelection);
        SelectionChanged?.Invoke(_selectedPaths.Count);
    }

    private async Task LoadCoverAsync(FolderViewHolder vh, MediaItem cover, string expectedKey, int targetSize, bool animateIn, CancellationToken ct)
    {
        Bitmap? bmp = null;
        try
        {
            bmp = await _thumbnails.LoadThumbnailAsync(cover, targetSize, ct).ConfigureAwait(false);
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

        vh.Cover.Post(() =>
        {
            if (vh.BoundKey != expectedKey || ct.IsCancellationRequested) return;
            vh.ProgressCover.Visibility = ViewStates.Gone;
            if (bmp is not null && !bmp.IsRecycled)
            {
                if (animateIn)
                {
                    vh.Cover.Alpha = 0f;
                    vh.Cover.SetImageBitmap(bmp);
                    vh.Cover.Animate()?.Alpha(1f).SetDuration(160).Start();
                }
                else
                {
                    vh.Cover.Alpha = 1f;
                    vh.Cover.SetImageBitmap(bmp);
                }
            }
        });
    }

    private sealed class FolderDiffCallback(IReadOnlyList<MediaFolder> oldList, IReadOnlyList<MediaFolder> newList) : DiffUtil.Callback
    {
        public override int OldListSize => oldList.Count;
        public override int NewListSize => newList.Count;

        public override bool AreItemsTheSame(int oldItemPosition, int newItemPosition) =>
            string.Equals(GetFolderKey(oldList[oldItemPosition]), GetFolderKey(newList[newItemPosition]), StringComparison.OrdinalIgnoreCase);

        public override bool AreContentsTheSame(int oldItemPosition, int newItemPosition)
        {
            var a = oldList[oldItemPosition];
            var b = newList[newItemPosition];
            return a.Name == b.Name
                && a.TotalCount == b.TotalCount
                && a.LocalCount == b.LocalCount
                && a.RemoteCount == b.RemoteCount
                && a.SyncedCount == b.SyncedCount
                && a.SubfolderCount == b.SubfolderCount
                && a.LatestDateUtc == b.LatestDateUtc
                && a.TotalSizeBytes == b.TotalSizeBytes
                && a.CoverItem?.Key == b.CoverItem?.Key;
        }
    }

    private sealed class FolderViewHolder : RecyclerView.ViewHolder
    {
        public ImageView Cover { get; }
        public ProgressBar ProgressCover { get; }
        public TextView Title { get; }
        public TextView Meta { get; }
        public TextView? ThumbCount { get; }
        public View BadgePill { get; }
        public ImageView BadgeLocal { get; }
        public ImageView BadgeSynced { get; }
        public ImageView BadgeRemote { get; }
        public ImageView? BadgeAutoSync { get; }
        public ImageView BadgeUploading { get; }
        public ImageButton BtnMore { get; }
        public View SelectionOverlay { get; }
        public ImageView SelectedCheck { get; }

        public string BoundKey { get; set; } = string.Empty;
        public CancellationTokenSource? LoadCts { get; set; }

        public FolderViewHolder(View itemView) : base(itemView)
        {
            Cover = itemView.FindViewById<ImageView>(Resource.Id.imgCover)!;
            ProgressCover = itemView.FindViewById<ProgressBar>(Resource.Id.progressCoverLoad)!;
            Title = itemView.FindViewById<TextView>(Resource.Id.txtFolderName)!;
            Meta = itemView.FindViewById<TextView>(Resource.Id.txtFolderMeta)!;
            ThumbCount = itemView.FindViewById<TextView>(Resource.Id.txtThumbCount);
            BadgePill = itemView.FindViewById(Resource.Id.badgePill)!;
            BadgeLocal = itemView.FindViewById<ImageView>(Resource.Id.imgBadgeLocal)!;
            BadgeSynced = itemView.FindViewById<ImageView>(Resource.Id.imgBadgeSynced)!;
            BadgeRemote = itemView.FindViewById<ImageView>(Resource.Id.imgBadgeRemote)!;
            BadgeAutoSync = itemView.FindViewById<ImageView>(Resource.Id.imgBadgeAutoSync);
            BadgeUploading = itemView.FindViewById<ImageView>(Resource.Id.imgBadgeUploading)!;
            BtnMore = itemView.FindViewById<ImageButton>(Resource.Id.btnMore)!;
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
