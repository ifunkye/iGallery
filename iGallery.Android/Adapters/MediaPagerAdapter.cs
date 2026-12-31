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

    public Action? OverlayToggleRequested { get; set; }

    public MediaPagerAdapter(ThumbnailCacheService thumbnails)
    {
        _thumbnails = thumbnails;
    }

    public override int ItemCount => _items.Count;

    public void UpdateItems(IReadOnlyList<MediaItem> items)
    {
        _items.Clear();
        _items.AddRange(items);
        NotifyDataSetChanged();
    }

    public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
    {
        var view = LayoutInflater.From(parent.Context)!.Inflate(Resource.Layout.item_viewer_page, parent, false)!;
        return new PagerViewHolder(view, _uiHandler);
    }

    public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
    {
        if (holder is not PagerViewHolder vh) return;
        var item = _items[position];
        vh.Reset();
        vh.BoundKey = item.Key;
        vh.LoadCts = new CancellationTokenSource();
        var ct = vh.LoadCts.Token;

        if (item.IsImage)
        {
            vh.ZoomImage.Visibility = ViewStates.Visible;
            vh.ZoomImage.SingleTap = () => OverlayToggleRequested?.Invoke();

            // Progressive loading: immediately show cached thumbnail while full remote image downloads.
            var preview = _thumbnails.TryGetMemoryCachedThumbnail(item, 480)
                ?? _thumbnails.TryGetMemoryCachedThumbnail(item, 320);
            if (preview is not null)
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
            vh.VideoControls.Visibility = ViewStates.Visible;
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
                vh.Progress.Visibility = ViewStates.Gone;
                vh.LoadStatus.Visibility = ViewStates.Gone;
                if (bmp is not null && !bmp.IsRecycled)
                    vh.ZoomImage.SetImageBitmap(bmp);
                else
                    vh.ZoomImage.SetImageResource(Resource.Drawable.ic_image_placeholder);
            });
        }
        catch (System.OperationCanceledException)
        {
            // ViewHolder recycled before load finished.
        }
        catch (Exception ex)
        {
            vh.LoadStatus.Post(() =>
            {
                if (vh.BoundKey != expectedKey || ct.IsCancellationRequested) return;
                vh.LoadingCard.Visibility = ViewStates.Visible;
                vh.Progress.Visibility = ViewStates.Gone;
                vh.LoadStatus.Visibility = ViewStates.Visible;
                vh.LoadStatus.Text = $"Fehler: {ex.Message}";
            });
        }
    }

    private async Task LoadVideoAsync(PagerViewHolder vh, MediaItem item, string expectedKey, CancellationToken ct)
    {
        try
        {
            AndroidUri? videoUri = null;
            if (item.HasLocalCopy && !string.IsNullOrWhiteSpace(item.ContentUri))
            {
                videoUri = AndroidUri.Parse(item.ContentUri);
            }
            else if (item.HasLocalCopy && !string.IsNullOrWhiteSpace(item.LocalPath) && File.Exists(item.LocalPath))
            {
                videoUri = AndroidUri.FromFile(new Java.IO.File(item.LocalPath));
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
                        vh.LoadStatus.Text = $"Video vom Server laden… {tp.Percent}%";
                    });
                });

                var localFile = await _thumbnails.GetOrDownloadRemoteFullFileAsync(item, progress, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(localFile))
                    videoUri = AndroidUri.FromFile(new Java.IO.File(localFile));
            }

            if (ct.IsCancellationRequested) return;
            vh.VideoView.Post(() =>
            {
                if (vh.BoundKey != expectedKey || ct.IsCancellationRequested) return;
                vh.Progress.Visibility = ViewStates.Gone;
                vh.LoadStatus.Visibility = ViewStates.Gone;

                if (videoUri is null)
                {
                    vh.LoadingCard.Visibility = ViewStates.Visible;
                    vh.LoadStatus.Visibility = ViewStates.Visible;
                    vh.LoadStatus.Text = "Video konnte nicht geladen werden.";
                    return;
                }

                vh.LoadingCard.Visibility = ViewStates.Gone;
                vh.BindVideo(videoUri, OverlayToggleRequested);
            });
        }
        catch (System.OperationCanceledException)
        {
            // ViewHolder recycled before load finished.
        }
        catch (Exception ex)
        {
            vh.LoadStatus.Post(() =>
            {
                if (vh.BoundKey != expectedKey || ct.IsCancellationRequested) return;
                vh.LoadingCard.Visibility = ViewStates.Visible;
                vh.Progress.Visibility = ViewStates.Gone;
                vh.LoadStatus.Visibility = ViewStates.Visible;
                vh.LoadStatus.Text = $"Fehler: {ex.Message}";
            });
        }
    }

    private sealed class PagerViewHolder : RecyclerView.ViewHolder
    {
        private readonly Handler _handler;
        private Java.Lang.Runnable? _tickRunnable;
        private MediaPlayer? _mediaPlayer;
        private Action? _onVideoTap;
        private bool _isMuted;
        private int _speedIndex = 1;
        private readonly float[] _speeds = [0.5f, 1.0f, 1.5f, 2.0f];

        public ZoomableImageView ZoomImage { get; }
        public VideoView VideoView { get; }
        public LinearLayout VideoControls { get; }
        public ImageButton BtnPlayPause { get; }
        public TextView TxtElapsed { get; }
        public SeekBar SeekBar { get; }
        public TextView TxtDuration { get; }
        public ImageButton BtnMute { get; }
        public TextView BtnSpeed { get; }
        public View LoadingCard { get; }
        public ProgressBar Progress { get; }
        public TextView LoadStatus { get; }
        public string BoundKey { get; set; } = string.Empty;
        public CancellationTokenSource? LoadCts { get; set; }

        public PagerViewHolder(View itemView, Handler handler) : base(itemView)
        {
            _handler = handler;
            ZoomImage = itemView.FindViewById<ZoomableImageView>(Resource.Id.zoomImage)!;
            VideoView = itemView.FindViewById<VideoView>(Resource.Id.videoView)!;
            VideoControls = itemView.FindViewById<LinearLayout>(Resource.Id.videoControls)!;
            BtnPlayPause = itemView.FindViewById<ImageButton>(Resource.Id.btnPlayPause)!;
            TxtElapsed = itemView.FindViewById<TextView>(Resource.Id.txtElapsed)!;
            SeekBar = itemView.FindViewById<SeekBar>(Resource.Id.videoSeekBar)!;
            TxtDuration = itemView.FindViewById<TextView>(Resource.Id.txtDuration)!;
            BtnMute = itemView.FindViewById<ImageButton>(Resource.Id.btnMute)!;
            BtnSpeed = itemView.FindViewById<TextView>(Resource.Id.btnSpeed)!;
            LoadingCard = itemView.FindViewById<View>(Resource.Id.loadingCard)!;
            Progress = itemView.FindViewById<ProgressBar>(Resource.Id.progressLoad)!;
            LoadStatus = itemView.FindViewById<TextView>(Resource.Id.txtLoadStatus)!;

            // Wire video event handlers ONCE per ViewHolder to prevent duplicate firings on recycle.
            VideoView.SetOnPreparedListener(new PreparedListener(mp =>
            {
                _mediaPlayer = mp;
                if (_mediaPlayer is not null)
                    _mediaPlayer.Looping = false;

                var dur = Math.Max(0, VideoView.Duration);
                SeekBar.Max = dur;
                TxtDuration.Text = MediaFileHelper.FormatDuration(dur);
                VideoView.SeekTo(100);
            }));

            VideoView.SetOnErrorListener(new ErrorListener(() =>
            {
                StopTicker();
                LoadingCard.Visibility = ViewStates.Visible;
                Progress.Visibility = ViewStates.Gone;
                LoadStatus.Visibility = ViewStates.Visible;
                LoadStatus.Text = "Videoformat konnte nicht wiedergegeben werden.";
                return true;
            }));

            VideoView.Completion += (_, _) =>
            {
                BtnPlayPause.SetImageResource(Resource.Drawable.ic_play);
                StopTicker();
            };

            VideoView.Click += (_, _) => _onVideoTap?.Invoke();

            BtnPlayPause.Click += (_, _) =>
            {
                try
                {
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
                }
                catch { }
            };

            BtnMute.Click += (_, _) =>
            {
                if (_mediaPlayer is null) return;
                _isMuted = !_isMuted;
                var vol = _isMuted ? 0f : 1f;
                try { _mediaPlayer.SetVolume(vol, vol); } catch { }
                BtnMute.SetImageResource(_isMuted ? Resource.Drawable.ic_volume_off : Resource.Drawable.ic_volume_on);
            };

            BtnSpeed.Click += (_, _) =>
            {
                _speedIndex = (_speedIndex + 1) % _speeds.Length;
                var speed = _speeds[_speedIndex];
                BtnSpeed.Text = $"{speed:0.#}x";
                if (_mediaPlayer is not null && Build.VERSION.SdkInt >= BuildVersionCodes.M)
                {
                    try
                    {
                        var p = _mediaPlayer.PlaybackParams;
                        p.SetSpeed(speed);
                        _mediaPlayer.PlaybackParams = p;
                    }
                    catch { }
                }
            };

            SeekBar.ProgressChanged += (_, e) =>
            {
                if (e.FromUser)
                {
                    try { VideoView.SeekTo(e.Progress); } catch { }
                }
            };
        }

        public void CancelLoad()
        {
            try { LoadCts?.Cancel(); } catch { }
            LoadCts?.Dispose();
            LoadCts = null;
        }

        public void Reset()
        {
            CancelLoad();
            StopTicker();
            BoundKey = string.Empty;
            _onVideoTap = null;
            try
            {
                if (VideoView.IsPlaying)
                    VideoView.StopPlayback();
            }
            catch { }
            _mediaPlayer = null;
            _isMuted = false;
            _speedIndex = 1;
            BtnSpeed.Text = "1x";
            BtnMute.SetImageResource(Resource.Drawable.ic_volume_on);
            BtnPlayPause.SetImageResource(Resource.Drawable.ic_play);
            ZoomImage.SetImageDrawable(null);
            ZoomImage.Visibility = ViewStates.Gone;
            VideoView.Visibility = ViewStates.Gone;
            VideoControls.Visibility = ViewStates.Gone;
            LoadingCard.Visibility = ViewStates.Gone;
            Progress.Visibility = ViewStates.Gone;
            LoadStatus.Visibility = ViewStates.Gone;
        }

        public void BindVideo(AndroidUri uri, Action? onTap)
        {
            _onVideoTap = onTap;
            TxtElapsed.Text = "0:00";
            SeekBar.Progress = 0;
            VideoView.SetVideoURI(uri);
        }

        private void StartTicker()
        {
            StopTicker();
            _tickRunnable = new Java.Lang.Runnable(() =>
            {
                if (VideoView.IsPlaying)
                {
                    var pos = VideoView.CurrentPosition;
                    SeekBar.Progress = pos;
                    TxtElapsed.Text = MediaFileHelper.FormatDuration(pos);
                    _handler.PostDelayed(_tickRunnable!, 250);
                }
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

        private sealed class PreparedListener : Java.Lang.Object, MediaPlayer.IOnPreparedListener
        {
            private readonly Action<MediaPlayer?> _onPrepared;
            public PreparedListener(Action<MediaPlayer?> onPrepared) => _onPrepared = onPrepared;
            public void OnPrepared(MediaPlayer? mp) => _onPrepared(mp);
        }

        private sealed class ErrorListener : Java.Lang.Object, MediaPlayer.IOnErrorListener
        {
            private readonly Func<bool> _onError;
            public ErrorListener(Func<bool> onError) => _onError = onError;
            public bool OnError(MediaPlayer? mp, MediaError what, int extra) => _onError();
        }
    }
}
