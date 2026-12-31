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
    private FolderViewMode _viewMode = FolderViewMode.LargeGrid;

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
            ? StringComparer.OrdinalIgnoreCase.GetHashCode(GetFolderKey(_folders[position]))
            : position;

    public void UpdateData(IReadOnlyList<MediaFolder> folders, FolderViewMode mode)
    {
        var sameContent = _viewMode == mode && _folders.Count == folders.Count;
        if (sameContent)
        {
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

        _folders.Clear();
        _folders.AddRange(folders);
        _viewMode = mode;

        if (_selectedPaths.Count > 0)
        {
            _selectedPaths.IntersectWith(_folders.Select(GetFolderKey));
            if (_selectedPaths.Count == 0)
                IsSelectionMode = false;
            SelectionChanged?.Invoke(_selectedPaths.Count);
        }

        NotifyDataSetChanged();
    }

    public List<MediaFolder> GetSelectedFolders() =>
        _folders.Where(f => _selectedPaths.Contains(GetFolderKey(f))).ToList();

    public void ClearSelection()
    {
        IsSelectionMode = false;
        _selectedPaths.Clear();
        NotifyDataSetChanged();
        SelectionChanged?.Invoke(0);
    }

    public override int GetItemViewType(int position) =>
        _viewMode == FolderViewMode.List ? 1 : 0;

    public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
    {
        var layoutId = viewType == 1 ? Resource.Layout.item_folder_list : Resource.Layout.item_folder_grid;
        var view = LayoutInflater.From(parent.Context)!.Inflate(layoutId, parent, false)!;
        return new FolderViewHolder(view);
    }

    public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
    {
        if (holder is not FolderViewHolder vh) return;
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

        var isUploading = BackgroundBackupManager.Instance.IsFolderUploading(folderKey)
            || BackgroundBackupManager.Instance.IsFolderUploading(folder.Name);

        if (isUploading)
        {
            vh.BadgeLocal.Visibility = ViewStates.Gone;
            vh.BadgeSynced.Visibility = ViewStates.Gone;
            vh.BadgeRemote.Visibility = ViewStates.Gone;
            vh.BadgeUploading.Visibility = ViewStates.Visible;
            UiHelpers.StartUploadPulseAnimation(vh.BadgeUploading);
        }
        else
        {
            UiHelpers.StopUploadPulseAnimation(vh.BadgeUploading);
            vh.BadgeUploading.Visibility = ViewStates.Gone;

            if (folder.IsRemoteOnly)
            {
                vh.BadgeLocal.Visibility = ViewStates.Gone;
                vh.BadgeSynced.Visibility = ViewStates.Gone;
                vh.BadgeRemote.Visibility = ViewStates.Visible;
            }
            else if (folder.RemoteCount == 0)
            {
                vh.BadgeLocal.Visibility = ViewStates.Visible;
                vh.BadgeSynced.Visibility = ViewStates.Gone;
                vh.BadgeRemote.Visibility = ViewStates.Gone;
            }
            else if (folder.SyncedCount >= folder.LocalCount && folder.RemoteCount == folder.SyncedCount)
            {
                vh.BadgeLocal.Visibility = ViewStates.Gone;
                vh.BadgeSynced.Visibility = ViewStates.Visible;
                vh.BadgeRemote.Visibility = ViewStates.Gone;
            }
            else
            {
                vh.BadgeLocal.Visibility = ViewStates.Visible;
                vh.BadgeSynced.Visibility = folder.SyncedCount > 0 ? ViewStates.Visible : ViewStates.Gone;
                vh.BadgeRemote.Visibility = folder.RemoteCount > folder.SyncedCount ? ViewStates.Visible : ViewStates.Gone;
            }
        }

        var isSelected = _selectedPaths.Contains(folderKey);
        if (vh.SelectionOverlay is not null)
            vh.SelectionOverlay.Visibility = isSelected ? ViewStates.Visible : ViewStates.Gone;
        if (vh.SelectedCheck is not null)
            vh.SelectedCheck.Visibility = isSelected ? ViewStates.Visible : ViewStates.Gone;

        vh.ItemView.Click -= vh.ClickHandler;
        vh.ClickHandler = (_, _) =>
        {
            if (IsSelectionMode && AllowMultiSelect)
                ToggleSelection(folderKey, vh.BindingAdapterPosition);
            else
                FolderClicked?.Invoke(folder);
        };
        vh.ItemView.Click += vh.ClickHandler;

        vh.ItemView.LongClick -= vh.LongClickHandler;
        vh.LongClickHandler = (_, e) =>
        {
            if (AllowMultiSelect)
            {
                IsSelectionMode = true;
                ToggleSelection(folderKey, vh.BindingAdapterPosition);
            }
            else
            {
                FolderMoreClicked?.Invoke(folder, vh.BtnMore);
            }
            e.Handled = true;
        };
        vh.ItemView.LongClick += vh.LongClickHandler;

        vh.BtnMore.Click -= vh.MoreHandler;
        vh.MoreHandler = (_, _) => FolderMoreClicked?.Invoke(folder, vh.BtnMore);
        vh.BtnMore.Click += vh.MoreHandler;

        vh.CancelLoad();
        var coverKey = folder.CoverItem?.Key ?? folderKey;
        var keyChanged = vh.BoundKey != coverKey;
        vh.BoundKey = coverKey;

        if (folder.CoverItem is not null)
        {
            var cached = _thumbnails.TryGetMemoryCachedThumbnail(folder.CoverItem, 480);
            if (cached is not null)
            {
                if (vh.ProgressCover is not null)
                    vh.ProgressCover.Visibility = ViewStates.Gone;
                vh.Cover.Alpha = 1f;
                vh.Cover.SetImageBitmap(cached);
            }
            else
            {
                if (keyChanged)
                {
                    vh.Cover.Animate()?.Cancel();
                    vh.Cover.Alpha = 1f;
                    vh.Cover.SetImageResource(Resource.Drawable.ic_image_placeholder);
                }

                var isRemoteUncached = !folder.CoverItem.HasLocalCopy
                    && folder.CoverItem.HasRemoteCopy
                    && !_thumbnails.HasCachedThumbnail(folder.CoverItem, 480);
                if (vh.ProgressCover is not null)
                    vh.ProgressCover.Visibility = isRemoteUncached ? ViewStates.Visible : ViewStates.Gone;

                vh.LoadCts = new CancellationTokenSource();
                _ = LoadCoverAsync(vh, folder.CoverItem, coverKey, isRemoteUncached, vh.LoadCts.Token);
            }
        }
        else
        {
            if (vh.ProgressCover is not null)
                vh.ProgressCover.Visibility = ViewStates.Gone;
            if (keyChanged)
                vh.Cover.SetImageResource(Resource.Drawable.ic_image_placeholder);
        }
    }

    public override void OnViewRecycled(Java.Lang.Object holder)
    {
        base.OnViewRecycled(holder);
        if (holder is FolderViewHolder vh)
        {
            vh.CancelLoad();
            vh.BoundKey = string.Empty;
            if (vh.ProgressCover is not null)
                vh.ProgressCover.Visibility = ViewStates.Gone;
            vh.Cover.Animate()?.Cancel();
            vh.Cover.SetImageDrawable(null);
        }
    }

    private void ToggleSelection(string key, int pos)
    {
        if (!_selectedPaths.Add(key))
            _selectedPaths.Remove(key);

        if (_selectedPaths.Count == 0)
            IsSelectionMode = false;

        if (pos >= 0 && pos < _folders.Count)
            NotifyItemChanged(pos);
        else
            NotifyDataSetChanged();

        SelectionChanged?.Invoke(_selectedPaths.Count);
    }

    private async Task LoadCoverAsync(FolderViewHolder vh, MediaItem cover, string expectedKey, bool fadeIn, CancellationToken ct)
    {
        try
        {
            var bmp = await _thumbnails.LoadThumbnailAsync(cover, 480, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;
            vh.Cover.Post(() =>
            {
                if (vh.Cover.Context is global::Android.App.Activity act && (act.IsFinishing || act.IsDestroyed)) return;
                if (vh.BoundKey != expectedKey || ct.IsCancellationRequested) return;
                if (vh.ProgressCover is not null)
                    vh.ProgressCover.Visibility = ViewStates.Gone;
                if (bmp is not null && !bmp.IsRecycled)
                {
                    vh.Cover.SetImageBitmap(bmp);
                    if (fadeIn)
                    {
                        vh.Cover.Alpha = 0f;
                        vh.Cover.Animate()?.Alpha(1f).SetDuration(140).Start();
                    }
                }
            });
        }
        catch (System.OperationCanceledException) { }
        catch { }
    }

    private sealed class FolderViewHolder : RecyclerView.ViewHolder
    {
        public ImageView Cover { get; }
        public ProgressBar? ProgressCover { get; }
        public TextView? ThumbCount { get; }
        public TextView Title { get; }
        public TextView Meta { get; }
        public ImageView BadgeLocal { get; }
        public ImageView BadgeSynced { get; }
        public ImageView BadgeRemote { get; }
        public ImageView BadgeUploading { get; }
        public ImageButton BtnMore { get; }
        public View? SelectionOverlay { get; }
        public ImageView? SelectedCheck { get; }
        public string BoundKey { get; set; } = string.Empty;
        public CancellationTokenSource? LoadCts { get; set; }
        public EventHandler? ClickHandler { get; set; }
        public EventHandler<View.LongClickEventArgs>? LongClickHandler { get; set; }
        public EventHandler? MoreHandler { get; set; }

        public FolderViewHolder(View itemView) : base(itemView)
        {
            Cover = itemView.FindViewById<ImageView>(Resource.Id.imgCover)!;
            ProgressCover = itemView.FindViewById<ProgressBar>(Resource.Id.progressCoverLoad);
            ThumbCount = itemView.FindViewById<TextView>(Resource.Id.txtThumbCount);
            Title = itemView.FindViewById<TextView>(Resource.Id.txtFolderName)!;
            Meta = itemView.FindViewById<TextView>(Resource.Id.txtFolderMeta)!;
            BadgeLocal = itemView.FindViewById<ImageView>(Resource.Id.imgBadgeLocal)!;
            BadgeSynced = itemView.FindViewById<ImageView>(Resource.Id.imgBadgeSynced)!;
            BadgeRemote = itemView.FindViewById<ImageView>(Resource.Id.imgBadgeRemote)!;
            BadgeUploading = itemView.FindViewById<ImageView>(Resource.Id.imgBadgeUploading)!;
            BtnMore = itemView.FindViewById<ImageButton>(Resource.Id.btnMore)!;
            SelectionOverlay = itemView.FindViewById<View>(Resource.Id.selectionOverlay);
            SelectedCheck = itemView.FindViewById<ImageView>(Resource.Id.imgSelectedCheck);
        }

        public void CancelLoad()
        {
            try { LoadCts?.Cancel(); } catch { }
            LoadCts?.Dispose();
            LoadCts = null;
        }
    }
}
