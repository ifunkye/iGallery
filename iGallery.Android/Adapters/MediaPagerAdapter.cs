using Android.Media;
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.RecyclerView.Widget;
using iGallery.Android.Services;
using iGallery.Android.Views;
using iGallery.Core.Models;
using iGallery.Core.Services;
using AndroidUri = Android.Net.Uri;

namespace iGallery.Android.Adapters;

public sealed class MediaPagerAdapter : RecyclerView.Adapter
{
    private readonly ThumbnailCacheService _thumbnails;
    private readonly List<MediaItem> _items = new();
    private readonly Handler _uiHandler = new(Looper.MainLooper!);
    private readonly List<WeakReference<PagerViewHolder>> _activeHolders = new();

    private bool _hudVisible = true;
    private int _bottomControlsMarginPx;

    public Action? OverlayToggleRequested { get; set; }
    public Action<float>? SwipeDismissProgress { get; set; }
    public Action<bool>? SwipeDismissFinished { get; set; }

    public MediaPagerAdapter(ThumbnailCacheService thumbnails)
    {
        _thumbnails = thumbnails;
        HasStableIds = true;
    }

    public override int ItemCount => _items.Count;

    public override long GetItemId(int position) =>
        position >= 0 && position < _items.Count
            ? AdapterHelpers.ComputeStableId64(_items[position].Key)
            : position;

    public void UpdateItems(IReadOnlyList<MediaItem> items)
    {
        _items.Clear();
        _items.AddRange(items);
        NotifyDataSetChanged();
    }

    public void SyncHudVisibility(bool hudVisible, int bottomBarOffsetPx)
    {
        _hudVisible = hudVisible;
        _bottomControlsMarginPx = Math.Max(0, bottomBarOffsetPx);

        foreach (var vh in GetLiveHolders())
        {
            vh.ApplyHudState(_hudVisible, _bottomControlsMarginPx);
        }
    }

    public void PauseAllVideos() => PauseAllVideosExcept(-1);

    public void PauseAllVideosExcept(int keepPosition)
    {
        foreach (var vh in GetLiveHolders())
        {
            if (vh.BindingAdapterPosition != keepPosition)
                vh.PauseVideo();
        }
    }

    public bool TryPlayVideoForSlideshow(int position, Action onCompletedOrFailed)
    {
        foreach (var vh in GetLiveHolders())
        {
            if (vh.BindingAdapterPosition == position && vh.IsVideoBound)
            {
                vh.PlayForSlideshow(onCompletedOrFailed);
                return true;
            }
        }
        return false;
    }

    public void ReleaseAll()
    {
        foreach (var vh in GetLiveHolders())
            vh.Reset();
        _activeHolders.Clear();
    }

    private IEnumerable<PagerViewHolder> GetLiveHolders()
    {
        for (var i = _activeHolders.Count - 1; i >= 0; i--)
        {
            if (_activeHolders[i].TryGetTarget(out var vh))
                yield return vh;
            else
                _activeHolders.RemoveAt(i);
        }
    }

    public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
    {
        var view = LayoutInflater.From(parent.Context)!.Inflate(Resource.Layout.item_viewer_page, parent, false)!;
        var vh = new PagerViewHolder(view, _uiHandler);
        _activeHolders.Add(new WeakReference<PagerViewHolder>(vh));
        return vh;
    }

    public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
    {
        if (holder is not PagerViewHolder vh || position < 0 || position >= _items.Count) return;
        var item = _items[position];
        vh.Reset();
        vh.BoundKey = item.Key;
        vh.IsVideoBound = item.IsVideo;
        vh.LoadCts = new CancellationTokenSource();
        var ct = vh.LoadCts.Token;

        if (item.IsImage)
        {
            vh.ZoomImage.Visibility = ViewStates.Visible;
            vh.ZoomImage.SingleTap = () => OverlayToggleRequested?.Invoke();
            vh.ZoomImage.SwipeDismissProgress = dy => SwipeDismissProgress?.Invoke(dy);
            vh.ZoomImage.SwipeDismissFinished = dismiss => SwipeDismissFinished?.Invoke(dismiss);

            var preview = _thumbnails.TryGetMemoryCachedThumbnail(item, 480)
                ?? _thumbnails.TryGetMemoryCachedThumbnail(item, 320);
            if (preview is not null && !preview.IsRecycled)
                vh.ZoomImage.SetImageBitmap(preview);

            var showRemotePill = !item.HasLocalCopy && item.HasRemoteCopy && !_thumbnails.HasCachedFullFile(item);
            vh.LoadingCard.Visibility = ViewStates.Visible;
            vh.Progress.Visibility = ViewStates.Visible;
            if (showRemotePill)
            {
                vh.LoadStatus.Visibility = ViewStates.Visible;
                vh.LoadStatus.Text = "Lade vom Server…";
            }
            else
            {
                vh.LoadStatus.Visibility = ViewStates.Gone;
            }
            _ = LoadImageAsync(vh, item, item.Key, ct);
        }
        else
        {
            vh.VideoView.Visibility = ViewStates.Visible;
            vh.ApplyHudState(_hudVisible, _bottomControlsMarginPx);
            vh.LoadingCard.Visibility = ViewStates.Visible;
            vh.Progress.Visibility = ViewStates.Visible;
            if (!item.HasLocalCopy && item.HasRemoteCopy && !_thumbnails.HasCachedFullFile(item))
            {
                vh.LoadStatus.Visibility = ViewStates.Visible;
                vh.LoadStatus.Text = "Video vom Server laden…";
            }
            _ = LoadVideoAsync(vh, item, item.Key, ct);
        }
    }

    public override void OnViewRecycled(Java.Lang.Object holder)
    {
        base.OnViewRecycled(holder);
        if (holder is PagerViewHolder vh)
            vh.Reset();
    }

    public override void OnViewDetachedFromWindow(Java.Lang.Object holder)
    {
        base.OnViewDetachedFromWindow(holder);
        if (holder is PagerViewHolder vh)
            vh.PauseVideo();
    }

    public override void OnDetachedFromRecyclerView(RecyclerView recyclerView)
    {
        base.OnDetachedFromRecyclerView(recyclerView);
        ReleaseAll();
    }

    private async Task LoadImageAsync(PagerViewHolder vh, MediaItem item, string expectedKey, CancellationToken ct)
    {
        try
        {
            var progress = new Progress<TransferProgress>(tp =>
            {
                if (ct.IsCancellationRequested) return;
                vh.LoadStatus.Post(() =>
                {
                    if (vh.BoundKey != expectedKey || ct.IsCancellationRequested) return;
                    vh.LoadingCard.Visibility = ViewStates.Visible;
                    vh.LoadStatus.Visibility = ViewStates.Visible;
                    vh.LoadStatus.Text = $"Lade vom Server… {tp.Percent}%";
                });
            });

            var bmp = await _thumbnails.LoadFullImageAsync(item, 2048, progress, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            vh.ZoomImage.Post(() =>
            {
                if (vh.BoundKey != expectedKey || ct.IsCancellationRequested) return;
                vh.LoadingCard.Visibility = ViewStates.Gone;
                if (bmp is not null && !bmp.IsRecycled)
                    vh.ZoomImage.SetImageBitmapPreservingZoom(bmp);
            });
        }
        catch (System.OperationCanceledException) { }
        catch
        {
            vh.ZoomImage.Post(() =>
            {
                if (vh.BoundKey != expectedKey) return;
                vh.LoadingCard.Visibility = ViewStates.Gone;
            });
        }
    }

    private async Task LoadVideoAsync(PagerViewHolder vh, MediaItem item, string expectedKey, CancellationToken ct)
    {
        try
        {
            AndroidUri? uri = null;
            if (item.HasLocalCopy)
            {
                if (!string.IsNullOrWhiteSpace(item.ContentUri))
                    uri = AndroidUri.Parse(item.ContentUri);
                else if (!string.IsNullOrWhiteSpace(item.LocalPath))
                    uri = AndroidUri.FromFile(new Java.IO.File(item.LocalPath));
            }
            else if (item.HasRemoteCopy)
            {
                var progress = new Progress<TransferProgress>(tp =>
                {
                    if (ct.IsCancellationRequested) return;
                    vh.LoadStatus.Post(() =>
                    {
                        if (vh.BoundKey != expectedKey || ct.IsCancellationRequested) return;
                        vh.LoadingCard.Visibility = ViewStates.Visible;
                        vh.LoadStatus.Visibility = ViewStates.Visible;
                        vh.LoadStatus.Text = $"Video laden… {tp.Percent}%";
                    });
                });

                var path = await _thumbnails.GetOrDownloadRemoteFullFileAsync(item, progress, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(path))
                    uri = AndroidUri.FromFile(new Java.IO.File(path));
            }

            if (ct.IsCancellationRequested) return;

            vh.VideoView.Post(() =>
            {
                if (vh.BoundKey != expectedKey || ct.IsCancellationRequested) return;
                if (uri is null)
                {
                    vh.LoadingCard.Visibility = ViewStates.Visible;
                    vh.Progress.Visibility = ViewStates.Gone;
                    vh.LoadStatus.Visibility = ViewStates.Visible;
                    vh.LoadStatus.Text = "Video konnte nicht geladen werden.";
                    return;
                }

                vh.BindVideo(uri, () => OverlayToggleRequested?.Invoke());
            });
        }
        catch (System.OperationCanceledException) { }
        catch
        {
            vh.VideoView.Post(() =>
            {
                if (vh.BoundKey != expectedKey) return;
                vh.LoadingCard.Visibility = ViewStates.Visible;
                vh.Progress.Visibility = ViewStates.Gone;
                vh.LoadStatus.Visibility = ViewStates.Visible;
                vh.LoadStatus.Text = "Video konnte nicht geladen werden.";
            });
        }
    }

    private sealed class PagerViewHolder : RecyclerView.ViewHolder
    {
        private static readonly float[] Speeds = [0.5f, 1f, 1.5f, 2f];

        private readonly Handler _handler;
        private Java.Lang.Runnable? _tickRunnable;
        private MediaPlayer? _mediaPlayer;
        private bool _isMuted;
        private bool _isPrepared;
        private int _speedIndex = 1;
        private Action? _slideshowCompletionCallback;

        public ZoomableImageView ZoomImage { get; }
        public VideoView VideoView { get; }
        public LinearLayout VideoControls { get; }
        public ImageButton BtnPlayPause { get; }
        public TextView TxtTime { get; }
        public SeekBar SeekBar { get; }
        public TextView TxtDuration { get; }
        public ImageButton BtnMute { get; }
        public TextView BtnSpeed { get; }
        public View LoadingCard { get; }
        public ProgressBar Progress { get; }
        public TextView LoadStatus { get; }

        public string BoundKey { get; set; } = string.Empty;
        public bool IsVideoBound { get; set; }
        public CancellationTokenSource? LoadCts { get; set; }

        public PagerViewHolder(View itemView, Handler handler) : base(itemView)
        {
            _handler = handler;
            ZoomImage = itemView.FindViewById<ZoomableImageView>(Resource.Id.zoomImage)!;
            VideoView = itemView.FindViewById<VideoView>(Resource.Id.videoView)!;
            VideoControls = itemView.FindViewById<LinearLayout>(Resource.Id.videoControls)!;
            BtnPlayPause = itemView.FindViewById<ImageButton>(Resource.Id.btnPlayPause)!;
            TxtTime = itemView.FindViewById<TextView>(Resource.Id.txtVideoTime)!;
            SeekBar = itemView.FindViewById<SeekBar>(Resource.Id.seekBar)!;
            TxtDuration = itemView.FindViewById<TextView>(Resource.Id.txtVideoDuration)!;
            BtnMute = itemView.FindViewById<ImageButton>(Resource.Id.btnMute)!;
            BtnSpeed = itemView.FindViewById<TextView>(Resource.Id.btnSpeed)!;
            LoadingCard = itemView.FindViewById(Resource.Id.loadingContainer)!;
            Progress = itemView.FindViewById<ProgressBar>(Resource.Id.progressLoad)!;
            LoadStatus = itemView.FindViewById<TextView>(Resource.Id.txtLoadStatus)!;

            BtnPlayPause.Click += (_, _) =>
            {
                if (!_isPrepared) return;
                if (VideoView.IsPlaying)
                {
                    VideoView.Pause();
                    BtnPlayPause.SetImageResource(Resource.Drawable.ic_play);
                    StopTicker();
                }
                else
                {
                    VideoView.Start();
                    BtnPlayPause.SetImageResource(Resource.Drawable.ic_pause);
                    StartTicker();
                }
            };

            BtnMute.Click += (_, _) =>
            {
                _isMuted = !_isMuted;
                ApplyVolume();
                BtnMute.SetImageResource(_isMuted ? Resource.Drawable.ic_volume_off : Resource.Drawable.ic_volume_on);
            };

            BtnSpeed.Click += (_, _) =>
            {
                _speedIndex = (_speedIndex + 1) % Speeds.Length;
                var speed = Speeds[_speedIndex];
                BtnSpeed.Text = speed % 1 == 0 ? $"{speed:0}x" : $"{speed:0.0}x";
                ApplySpeed();
            };

            SeekBar.ProgressChanged += (_, e) =>
            {
                if (e.FromUser && _isPrepared)
                {
                    VideoView.SeekTo(e.Progress);
                    TxtTime.Text = MediaFileHelper.FormatDuration(e.Progress);
                }
            };
        }

        public void ApplyHudState(bool hudVisible, int bottomBarOffsetPx)
        {
            if (!IsVideoBound)
            {
                VideoControls.Visibility = ViewStates.Gone;
                return;
            }
            if (VideoControls.LayoutParameters is FrameLayout.LayoutParams lp)
            {
                lp.BottomMargin = bottomBarOffsetPx > 0
                    ? bottomBarOffsetPx + UiHelpers.Dp(ItemView.Context!, 8)
                    : UiHelpers.Dp(ItemView.Context!, 92);
                VideoControls.LayoutParameters = lp;
            }
            VideoControls.Visibility = hudVisible ? ViewStates.Visible : ViewStates.Gone;
        }

        public void PauseVideo()
        {
            _slideshowCompletionCallback = null;
            if (!IsVideoBound) return;
            try
            {
                if (_isPrepared && VideoView.IsPlaying)
                {
                    VideoView.Pause();
                    BtnPlayPause.SetImageResource(Resource.Drawable.ic_play);
                }
            }
            catch { }
            StopTicker();
        }

        public void PlayForSlideshow(Action onCompletedOrFailed)
        {
            _slideshowCompletionCallback = onCompletedOrFailed;
            if (!IsVideoBound)
            {
                onCompletedOrFailed();
                return;
            }
            if (_isPrepared)
            {
                try
                {
                    VideoView.SeekTo(0);
                    VideoView.Start();
                    BtnPlayPause.SetImageResource(Resource.Drawable.ic_pause);
                    StartTicker();
                }
                catch
                {
                    var cb = _slideshowCompletionCallback;
                    _slideshowCompletionCallback = null;
                    cb?.Invoke();
                }
            }
        }

        public void BindVideo(AndroidUri uri, Action onTap)
        {
            _isPrepared = false;
            _mediaPlayer = null;
            VideoView.SetOnPreparedListener(new PreparedListener(mp =>
            {
                _mediaPlayer = mp;
                _isPrepared = true;
                LoadingCard.Visibility = ViewStates.Gone;
                SeekBar.Max = Math.Max(1, mp.Duration);
                TxtDuration.Text = MediaFileHelper.FormatDuration(mp.Duration);
                TxtTime.Text = "0:00";
                ApplyVolume();

                if (_slideshowCompletionCallback is not null)
                {
                    VideoView.Start();
                    BtnPlayPause.SetImageResource(Resource.Drawable.ic_pause);
                    StartTicker();
                }
                else
                {
                    VideoView.SeekTo(1);
                    BtnPlayPause.SetImageResource(Resource.Drawable.ic_play);
                }
            }));

            VideoView.SetOnCompletionListener(new CompletionListener(() =>
            {
                BtnPlayPause.SetImageResource(Resource.Drawable.ic_play);
                StopTicker();
                var cb = _slideshowCompletionCallback;
                _slideshowCompletionCallback = null;
                cb?.Invoke();
            }));

            VideoView.SetOnErrorListener(new ErrorListener(() =>
            {
                _isPrepared = false;
                _mediaPlayer = null;
                LoadingCard.Visibility = ViewStates.Visible;
                Progress.Visibility = ViewStates.Gone;
                LoadStatus.Visibility = ViewStates.Visible;
                LoadStatus.Text = "Videoformat nicht unterstützt.";
                StopTicker();
                var cb = _slideshowCompletionCallback;
                _slideshowCompletionCallback = null;
                cb?.Invoke();
                return true;
            }));

            VideoView.Click += (_, _) => onTap();
            VideoView.SetVideoURI(uri);
        }

        private void ApplyVolume()
        {
            try
            {
                var vol = _isMuted ? 0f : 1f;
                _mediaPlayer?.SetVolume(vol, vol);
            }
            catch { }
        }

        private void ApplySpeed()
        {
            if (Build.VERSION.SdkInt < BuildVersionCodes.M || _mediaPlayer is null || !_isPrepared)
                return;
            try
            {
                var wasPlaying = VideoView.IsPlaying;
                var p = _mediaPlayer.PlaybackParams;
                p.SetSpeed(Speeds[_speedIndex]);
                _mediaPlayer.PlaybackParams = p;
                if (!wasPlaying)
                {
                    // Guard against Android auto-starting playback when PlaybackParams changes while paused.
                    VideoView.Pause();
                    BtnPlayPause.SetImageResource(Resource.Drawable.ic_play);
                    StopTicker();
                }
            }
            catch { }
        }

        private void StartTicker()
        {
            StopTicker();
            _tickRunnable = new Java.Lang.Runnable(() =>
            {
                if (!_isPrepared) return;
                try
                {
                    var pos = VideoView.CurrentPosition;
                    SeekBar.Progress = pos;
                    TxtTime.Text = MediaFileHelper.FormatDuration(pos);
                    if (VideoView.IsPlaying)
                        _handler.PostDelayed(_tickRunnable!, 250);
                }
                catch { }
            });
            _handler.Post(_tickRunnable);
        }

        private void StopTicker()
        {
            if (_tickRunnable is not null)
            {
                _handler.RemoveCallbacks(_tickRunnable);
                _tickRunnable = null;
            }
        }

        public void Reset()
        {
            BoundKey = string.Empty;
            IsVideoBound = false;
            _slideshowCompletionCallback = null;
            StopTicker();
            if (LoadCts is not null)
            {
                try { LoadCts.Cancel(); } catch { }
                LoadCts.Dispose();
                LoadCts = null;
            }

            _isPrepared = false;
            _mediaPlayer = null;
            try { VideoView.StopPlayback(); } catch { }

            ZoomImage.SingleTap = null;
            ZoomImage.SwipeDismissProgress = null;
            ZoomImage.SwipeDismissFinished = null;
            ZoomImage.SetImageDrawable(null);
            ZoomImage.Visibility = ViewStates.Gone;
            VideoView.Visibility = ViewStates.Gone;
            VideoControls.Visibility = ViewStates.Gone;
            LoadingCard.Visibility = ViewStates.Gone;
            Progress.Visibility = ViewStates.Visible;
            LoadStatus.Visibility = ViewStates.Gone;
        }

        private sealed class PreparedListener(Action<MediaPlayer> cb) : Java.Lang.Object, MediaPlayer.IOnPreparedListener
        {
            public void OnPrepared(MediaPlayer? mp)
            {
                if (mp is not null) cb(mp);
            }
        }

        private sealed class CompletionListener(Action cb) : Java.Lang.Object, MediaPlayer.IOnCompletionListener
        {
            public void OnCompletion(MediaPlayer? mp) => cb();
        }

        private sealed class ErrorListener(Func<bool> cb) : Java.Lang.Object, MediaPlayer.IOnErrorListener
        {
            public bool OnError(MediaPlayer? mp, MediaError what, int extra) => cb();
        }
    }
}
