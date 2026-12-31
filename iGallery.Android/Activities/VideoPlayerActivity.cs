using Android.App;
using Android.Content.PM;
using Android.Graphics;
using Android.Media;
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.AppCompat.App;
using AndroidX.Core.View;
using Google.Android.Material.AppBar;
using iGallery.Android.Services;
using iGallery.Core.Models;
using iGallery.Core.Services;
using AndroidUri = Android.Net.Uri;

namespace iGallery.Android.Activities;

[Activity(
    Label = "Video-Player",
    Theme = "@style/Theme.iGallery.Viewer",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden)]
public sealed class VideoPlayerActivity : AppCompatActivity
{
    public const string ExtraPlaylistId = "playlist_id";
    public const string ExtraStartIndex = "start_index";

    private GalleryAppState _state = null!;
    private VideoPlaylist? _playlist;
    private readonly List<VideoPlaylistEntry> _playOrder = new();
    private int _currentIndex;
    private bool _hudVisible = true;
    private bool _isFullscreen;
    private bool _isMuted;
    private bool _shuffle;
    private bool _loop = true;
    private int _speedIndex = 1;
    private int _loadVersion;
    private readonly float[] _speeds = [0.5f, 1f, 1.5f, 2f];

    private VideoView _videoView = null!;
    private MediaPlayer? _mediaPlayer;
    private MaterialToolbar _toolbar = null!;
    private LinearLayout _controlsOverlay = null!;
    private ProgressBar _progress = null!;
    private TextView _txtSeekFeedback = null!;
    private ImageButton _btnPlayPause = null!;
    private ImageButton _btnMute = null!;
    private TextView _btnSpeed = null!;
    private TextView _btnShuffle = null!;
    private TextView _btnLoop = null!;
    private SeekBar _seekBar = null!;
    private TextView _txtElapsed = null!;
    private TextView _txtDuration = null!;

    private Handler _handler = null!;
    private Java.Lang.Runnable? _tickRunnable;
    private Java.Lang.Runnable? _hideSeekFeedbackRunnable;
    private GestureDetector _gestureDetector = null!;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(Resource.Layout.activity_video_player);
        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);

        _state = GalleryAppState.Get(this);
        _handler = new Handler(Looper.MainLooper!);

        _videoView = FindViewById<VideoView>(Resource.Id.videoView)!;
        _toolbar = FindViewById<MaterialToolbar>(Resource.Id.toolbar)!;
        _controlsOverlay = FindViewById<LinearLayout>(Resource.Id.controlsOverlay)!;
        _progress = FindViewById<ProgressBar>(Resource.Id.progressLoad)!;
        _txtSeekFeedback = FindViewById<TextView>(Resource.Id.txtSeekFeedback)!;
        _btnPlayPause = FindViewById<ImageButton>(Resource.Id.btnPlayPause)!;
        _btnMute = FindViewById<ImageButton>(Resource.Id.btnMute)!;
        _btnSpeed = FindViewById<TextView>(Resource.Id.btnSpeed)!;
        _btnShuffle = FindViewById<TextView>(Resource.Id.btnShuffle)!;
        _btnLoop = FindViewById<TextView>(Resource.Id.btnLoop)!;
        _seekBar = FindViewById<SeekBar>(Resource.Id.seekBar)!;
        _txtElapsed = FindViewById<TextView>(Resource.Id.txtElapsed)!;
        _txtDuration = FindViewById<TextView>(Resource.Id.txtDuration)!;

        UiHelpers.ApplySystemBarInsets(_toolbar, applyTop: true, applyBottom: false);
        UiHelpers.ApplySystemBarInsets(_controlsOverlay, applyTop: false, applyBottom: true);

        _toolbar.NavigationClick += (_, _) => Finish();
        FindViewById<ImageButton>(Resource.Id.btnFullscreen)!.Click += (_, _) => ToggleFullscreen();
        FindViewById<ImageButton>(Resource.Id.btnVideoInfo)!.Click += (_, _) => ShowCurrentVideoInfo();
        FindViewById<ImageButton>(Resource.Id.btnVideoCast)!.Click += (_, _) => _state.Cast.ShowCastDialog(this, GetCurrentMediaItem());

        var overlay = FindViewById<View>(Resource.Id.gestureOverlay)!;
        _gestureDetector = new GestureDetector(this, new PlayerGestureListener(this, overlay));
        overlay.Touch += (_, e) =>
        {
            if (e.Event is not null)
                _gestureDetector.OnTouchEvent(e.Event);
            e.Handled = true;
        };

        _btnPlayPause.Click += (_, _) => TogglePlayPause();
        FindViewById<ImageButton>(Resource.Id.btnPrev)!.Click += (_, _) => PlayPrev();
        FindViewById<ImageButton>(Resource.Id.btnNext)!.Click += (_, _) => PlayNext(fromCompletion: false);
        _btnMute.Click += (_, _) => ToggleMute();
        _btnSpeed.Click += (_, _) => CycleSpeed();
        _btnShuffle.Click += (_, _) => ToggleShuffle();
        _btnLoop.Click += (_, _) => ToggleLoop();

        _seekBar.ProgressChanged += (_, e) =>
        {
            if (e.FromUser)
                _videoView.SeekTo(e.Progress);
        };

        _videoView.SetOnPreparedListener(new PreparedListener(mp =>
        {
            _mediaPlayer = mp;
            var dur = Math.Max(0, _videoView.Duration);
            _seekBar.Max = dur;
            _txtDuration.Text = MediaFileHelper.FormatDuration(dur);
            ApplyAudioAndSpeed();
            _progress.Visibility = ViewStates.Gone;
            _videoView.Start();
            _btnPlayPause.SetImageResource(Resource.Drawable.ic_pause);
            StartTicker();
        }));

        _videoView.SetOnErrorListener(new ErrorListener(() =>
        {
            StopTicker();
            _progress.Visibility = ViewStates.Gone;
            _btnPlayPause.SetImageResource(Resource.Drawable.ic_play);
            Toast.MakeText(this, "Video konnte nicht wiedergegeben werden.", ToastLength.Short)?.Show();
            return true;
        }));

        _videoView.Completion += (_, _) => PlayNext(fromCompletion: true);

        var plId = Intent?.GetStringExtra(ExtraPlaylistId);
        _playlist = _state.Settings.VideoPlaylists.FirstOrDefault(p => p.Id == plId);
        if (_playlist is null || _playlist.Items.Count == 0)
        {
            Toast.MakeText(this, "Keine Videos in der Wiedergabeliste.", ToastLength.Short)?.Show();
            Finish();
            return;
        }

        _playOrder.AddRange(_playlist.Items);
        _currentIndex = Math.Clamp(Intent?.GetIntExtra(ExtraStartIndex, 0) ?? 0, 0, _playOrder.Count - 1);
        UpdateToggleColors();
        _ = LoadAndPlayCurrentAsync();
    }

    private async Task LoadAndPlayCurrentAsync()
    {
        if (_currentIndex < 0 || _currentIndex >= _playOrder.Count)
            return;

        var loadVer = ++_loadVersion;
        StopTicker();
        var entry = _playOrder[_currentIndex];
        _toolbar.Title = entry.FileName;
        _toolbar.Subtitle = $"{_playlist?.Name} · {_currentIndex + 1} / {_playOrder.Count}";
        _progress.Visibility = ViewStates.Visible;
        _txtElapsed.Text = "0:00";
        _seekBar.Progress = 0;

        try
        {
            AndroidUri? uri = null;
            if (!string.IsNullOrWhiteSpace(entry.ContentUri))
                uri = AndroidUri.Parse(entry.ContentUri);
            else if (!string.IsNullOrWhiteSpace(entry.LocalPath) && File.Exists(entry.LocalPath))
                uri = AndroidUri.FromFile(new Java.IO.File(entry.LocalPath));
            else if (!string.IsNullOrWhiteSpace(entry.RemotePath))
            {
                var tempItem = new MediaItem
                {
                    FileName = entry.FileName,
                    DirectoryName = entry.DirectoryName,
                    RemotePath = entry.RemotePath,
                    MediaType = MediaType.Video,
                    LocationState = MediaLocationState.RemoteOnly
                };
                var localFile = await _state.Thumbnails.GetOrDownloadRemoteFullFileAsync(tempItem).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(localFile))
                    uri = AndroidUri.FromFile(new Java.IO.File(localFile));
            }

            if (IsFinishing || IsDestroyed || loadVer != _loadVersion)
                return;

            if (uri is null)
            {
                RunOnUiThread(() =>
                {
                    if (IsFinishing || IsDestroyed || loadVer != _loadVersion) return;
                    _progress.Visibility = ViewStates.Gone;
                    Toast.MakeText(this, $"Video nicht verfügbar: {entry.FileName}", ToastLength.Short)?.Show();
                });
                return;
            }

            RunOnUiThread(() =>
            {
                if (IsFinishing || IsDestroyed || loadVer != _loadVersion) return;
                _videoView.SetVideoURI(uri);
            });
        }
        catch (Exception ex)
        {
            RunOnUiThread(() =>
            {
                if (IsFinishing || IsDestroyed || loadVer != _loadVersion) return;
                _progress.Visibility = ViewStates.Gone;
                Toast.MakeText(this, $"Fehler: {ex.Message}", ToastLength.Long)?.Show();
            });
        }
    }

    private void TogglePlayPause()
    {
        if (_videoView.IsPlaying)
        {
            _videoView.Pause();
            _btnPlayPause.SetImageResource(Resource.Drawable.ic_play);
            StopTicker();
        }
        else
        {
            _videoView.Start();
            _btnPlayPause.SetImageResource(Resource.Drawable.ic_pause);
            StartTicker();
        }
    }

    private void PlayPrev()
    {
        if (_playOrder.Count == 0) return;
        if (_videoView.CurrentPosition > 3000)
        {
            _videoView.SeekTo(0);
            return;
        }
        _currentIndex = (_currentIndex - 1 + _playOrder.Count) % _playOrder.Count;
        _ = LoadAndPlayCurrentAsync();
    }

    private void PlayNext(bool fromCompletion)
    {
        if (_playOrder.Count == 0) return;
        if (_currentIndex + 1 < _playOrder.Count)
        {
            _currentIndex++;
            _ = LoadAndPlayCurrentAsync();
        }
        else if (_loop)
        {
            _currentIndex = 0;
            _ = LoadAndPlayCurrentAsync();
        }
        else if (fromCompletion)
        {
            StopTicker();
            _btnPlayPause.SetImageResource(Resource.Drawable.ic_play);
        }
    }

    private void ToggleMute()
    {
        _isMuted = !_isMuted;
        _btnMute.SetImageResource(_isMuted ? Resource.Drawable.ic_volume_off : Resource.Drawable.ic_volume_on);
        ApplyAudioAndSpeed();
    }

    private void CycleSpeed()
    {
        _speedIndex = (_speedIndex + 1) % _speeds.Length;
        _btnSpeed.Text = $"{_speeds[_speedIndex]:0.#}x";
        ApplyAudioAndSpeed();
    }

    private void ApplyAudioAndSpeed()
    {
        if (_mediaPlayer is null) return;
        var vol = _isMuted ? 0f : 1f;
        _mediaPlayer.SetVolume(vol, vol);
        if (Build.VERSION.SdkInt >= BuildVersionCodes.M)
        {
            try
            {
                var p = _mediaPlayer.PlaybackParams;
                p.SetSpeed(_speeds[_speedIndex]);
                _mediaPlayer.PlaybackParams = p;
            }
            catch { }
        }
    }

    private void ToggleShuffle()
    {
        if (_playlist is null || _playOrder.Count == 0) return;
        _shuffle = !_shuffle;
        var current = _playOrder[Math.Clamp(_currentIndex, 0, _playOrder.Count - 1)];
        _playOrder.Clear();
        _playOrder.AddRange(_playlist.Items);
        if (_shuffle && _playOrder.Count > 1)
        {
            // Fisher-Yates shuffle (avoids List.Sort invalid comparator ArgumentException).
            var rng = Random.Shared;
            for (var i = _playOrder.Count - 1; i > 0; i--)
            {
                var j = rng.Next(i + 1);
                (_playOrder[i], _playOrder[j]) = (_playOrder[j], _playOrder[i]);
            }
        }
        _currentIndex = Math.Max(0, _playOrder.FindIndex(e => e.MediaKey == current.MediaKey));
        UpdateToggleColors();
    }

    private void ToggleLoop()
    {
        _loop = !_loop;
        UpdateToggleColors();
    }

    private void UpdateToggleColors()
    {
        _btnShuffle.SetTextColor(Color.ParseColor(_shuffle ? "#4FD1C5" : "#94A3B8"));
        _btnLoop.SetTextColor(Color.ParseColor(_loop ? "#4FD1C5" : "#94A3B8"));
    }

    private void ToggleHud()
    {
        _hudVisible = !_hudVisible;
        var state = _hudVisible ? ViewStates.Visible : ViewStates.Gone;
        _toolbar.Visibility = state;
        _controlsOverlay.Visibility = state;
    }

    private void ToggleFullscreen()
    {
        _isFullscreen = !_isFullscreen;
        var controller = WindowCompat.GetInsetsController(Window!, Window!.DecorView);
        if (_isFullscreen)
        {
            RequestedOrientation = ScreenOrientation.SensorLandscape;
            controller?.Hide(WindowInsetsCompat.Type.SystemBars());
            if (controller is not null)
                controller.SystemBarsBehavior = WindowInsetsControllerCompat.BehaviorShowTransientBarsBySwipe;
            if (_hudVisible) ToggleHud();
        }
        else
        {
            RequestedOrientation = ScreenOrientation.Unspecified;
            controller?.Show(WindowInsetsCompat.Type.SystemBars());
            if (!_hudVisible) ToggleHud();
        }
    }

    private void SeekRelative(int deltaMs)
    {
        var dur = Math.Max(0, _videoView.Duration);
        if (dur <= 0) return;

        var target = Math.Clamp(_videoView.CurrentPosition + deltaMs, 0, dur);
        _videoView.SeekTo(target);
        _seekBar.Progress = target;
        _txtElapsed.Text = MediaFileHelper.FormatDuration(target);

        _txtSeekFeedback.Text = deltaMs < 0 ? "⏪ -5 Sek." : "+5 Sek. ⏩";
        _txtSeekFeedback.Visibility = ViewStates.Visible;
        if (_hideSeekFeedbackRunnable is not null)
            _handler.RemoveCallbacks(_hideSeekFeedbackRunnable);
        _hideSeekFeedbackRunnable = new Java.Lang.Runnable(() => _txtSeekFeedback.Visibility = ViewStates.Gone);
        _handler.PostDelayed(_hideSeekFeedbackRunnable, 800);
    }

    private void StartTicker()
    {
        StopTicker();
        _tickRunnable = new Java.Lang.Runnable(() =>
        {
            if (_videoView.IsPlaying)
            {
                var pos = _videoView.CurrentPosition;
                _seekBar.Progress = pos;
                _txtElapsed.Text = MediaFileHelper.FormatDuration(pos);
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

    protected override void OnResume()
    {
        base.OnResume();
        _state.Cast.StateChanged += OnCastStateChanged;
        UpdateCastIcon();
    }

    protected override void OnPause()
    {
        base.OnPause();
        _state.Cast.StateChanged -= OnCastStateChanged;
    }

    private void OnCastStateChanged() => RunOnUiThread(UpdateCastIcon);

    private void UpdateCastIcon()
    {
        var btn = FindViewById<ImageButton>(Resource.Id.btnVideoCast);
        btn?.SetImageResource(_state.Cast.IsConnected ? Resource.Drawable.ic_cast_connected : Resource.Drawable.ic_cast);
    }

    private MediaItem? GetCurrentMediaItem()
    {
        if (_currentIndex < 0 || _currentIndex >= _playOrder.Count)
            return null;
        var entry = _playOrder[_currentIndex];
        var matched = _state.FindMediaByKeys([entry.MediaKey]).FirstOrDefault();
        return matched ?? new MediaItem
        {
            FileName = entry.FileName,
            DirectoryName = entry.DirectoryName,
            ContentUri = entry.ContentUri,
            LocalPath = entry.LocalPath,
            RemotePath = entry.RemotePath,
            DurationMs = entry.DurationMs,
            MediaType = MediaType.Video,
            LocationState = !string.IsNullOrWhiteSpace(entry.LocalPath) || !string.IsNullOrWhiteSpace(entry.ContentUri)
                ? (!string.IsNullOrWhiteSpace(entry.RemotePath) ? MediaLocationState.BothLocalAndRemote : MediaLocationState.LocalOnly)
                : MediaLocationState.RemoteOnly
        };
    }

    private void ShowCurrentVideoInfo()
    {
        var item = GetCurrentMediaItem();
        if (item is not null)
            MediaInfoSheetHelper.Show(this, _state, item);
    }

    protected override void OnDestroy()
    {
        base.OnDestroy();
        StopTicker();
        if (_hideSeekFeedbackRunnable is not null)
            _handler.RemoveCallbacks(_hideSeekFeedbackRunnable);
        try { _videoView.StopPlayback(); } catch { }
    }

    private sealed class PlayerGestureListener : GestureDetector.SimpleOnGestureListener
    {
        private readonly VideoPlayerActivity _activity;
        private readonly View _overlay;

        public PlayerGestureListener(VideoPlayerActivity activity, View overlay)
        {
            _activity = activity;
            _overlay = overlay;
        }

        public override bool OnDown(MotionEvent e) => true;

        public override bool OnSingleTapConfirmed(MotionEvent e)
        {
            _activity.ToggleHud();
            return true;
        }

        public override bool OnDoubleTap(MotionEvent e)
        {
            var isRight = e.GetX() >= _overlay.Width / 2f;
            _activity.SeekRelative(isRight ? 5000 : -5000);
            return true;
        }
    }

    private sealed class PreparedListener : Java.Lang.Object, MediaPlayer.IOnPreparedListener
    {
        private readonly Action<MediaPlayer?> _cb;
        public PreparedListener(Action<MediaPlayer?> cb) => _cb = cb;
        public void OnPrepared(MediaPlayer? mp) => _cb(mp);
    }

    private sealed class ErrorListener : Java.Lang.Object, MediaPlayer.IOnErrorListener
    {
        private readonly Func<bool> _cb;
        public ErrorListener(Func<bool> cb) => _cb = cb;
        public bool OnError(MediaPlayer? mp, MediaError what, int extra) => _cb();
    }
}
