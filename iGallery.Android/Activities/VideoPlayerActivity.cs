using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.Graphics;
using Android.Media;
using Android.OS;
using Android.Util;
using Android.Views;
using Android.Widget;
using AndroidX.AppCompat.App;
using AndroidX.Core.View;
using Google.Android.Material.AppBar;
using Google.Android.Material.Button;
using Google.Android.Material.Dialog;
using iGallery.Android.Services;
using iGallery.Core.Models;
using iGallery.Core.Services;
using AndroidUri = Android.Net.Uri;

namespace iGallery.Android.Activities;

[Activity(
    Label = "Video-Player",
    Theme = "@style/Theme.iGallery.Viewer",
    SupportsPictureInPicture = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.KeyboardHidden)]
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
    private bool _isLocked;
    private bool _isFillMode;
    private bool _shuffle;
    private int _repeatMode = 1; // 0 = Off, 1 = Loop Playlist, 2 = Repeat One
    private int _speedIndex = 1;
    private int _loadVersion;
    private int _savedResumePosMs;
    private int _videoWidth;
    private int _videoHeight;
    private bool _isUserSeeking;
    private bool _isBoosted2x;
    private int _preBoostSpeedIndex = 1;
    private readonly float[] _speeds = [0.5f, 0.75f, 1f, 1.25f, 1.5f, 2f];

    private AudioManager? _audioManager;
    private AudioFocusListener? _audioFocusListener;
    private NoisyAudioReceiver? _noisyReceiver;

    private VideoView _videoView = null!;
    private MediaPlayer? _mediaPlayer;
    private MaterialToolbar _toolbar = null!;
    private LinearLayout _controlsOverlay = null!;
    private ProgressBar _progress = null!;
    private TextView _txtSeekFeedback = null!;
    private MaterialButton _btnUnlockScreen = null!;
    private ImageButton _btnPlayPause = null!;
    private ImageButton _btnMute = null!;
    private TextView _btnSpeed = null!;
    private TextView _btnAspectMode = null!;
    private TextView _btnShuffle = null!;
    private TextView _btnLoop = null!;
    private SeekBar _seekBar = null!;
    private TextView _txtElapsed = null!;
    private TextView _txtDuration = null!;

    private Handler _handler = null!;
    private Java.Lang.Runnable? _tickRunnable;
    private Java.Lang.Runnable? _hideSeekFeedbackRunnable;
    private Java.Lang.Runnable? _autoHideHudRunnable;
    private GestureDetector _gestureDetector = null!;
    private int _cumulativeSeekSec;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(Resource.Layout.activity_video_player);
        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);

        _state = GalleryAppState.Get(this);
        _repeatMode = Math.Clamp(_state.Settings.VideoRepeatMode, 0, 2);
        _handler = new Handler(Looper.MainLooper!);
        _audioManager = GetSystemService(AudioService) as AudioManager;
        _audioFocusListener = new AudioFocusListener(this);

        _videoView = FindViewById<VideoView>(Resource.Id.videoView)!;
        _toolbar = FindViewById<MaterialToolbar>(Resource.Id.toolbar)!;
        _controlsOverlay = FindViewById<LinearLayout>(Resource.Id.controlsOverlay)!;
        _progress = FindViewById<ProgressBar>(Resource.Id.progressLoad)!;
        _txtSeekFeedback = FindViewById<TextView>(Resource.Id.txtSeekFeedback)!;
        _btnUnlockScreen = FindViewById<MaterialButton>(Resource.Id.btnUnlockScreen)!;
        _btnPlayPause = FindViewById<ImageButton>(Resource.Id.btnPlayPause)!;
        _btnMute = FindViewById<ImageButton>(Resource.Id.btnMute)!;
        _btnSpeed = FindViewById<TextView>(Resource.Id.btnSpeed)!;
        _btnAspectMode = FindViewById<TextView>(Resource.Id.btnAspectMode)!;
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
        FindViewById<ImageButton>(Resource.Id.btnVideoCast)!.Click += (_, _) =>
        {
            var curPosSec = _mediaPlayer is not null ? _videoView.CurrentPosition / 1000.0 : 0.0;
            if (_videoView.IsPlaying)
            {
                _videoView.Pause();
                _btnPlayPause.SetImageResource(Resource.Drawable.ic_play);
            }
            _state.Cast.ShowCastDialog(this, GetCurrentMediaItem());
            _ = curPosSec;
        };

        _btnUnlockScreen.Click += (_, _) => SetScreenLocked(false);
        FindViewById<ImageButton>(Resource.Id.btnScreenLock)!.Click += (_, _) => SetScreenLocked(true);
        FindViewById<ImageButton>(Resource.Id.btnPip)!.Click += (_, _) => EnterPipMode();
        FindViewById<ImageButton>(Resource.Id.btnQueue)!.Click += (_, _) => ShowQueueDialog();
        _btnAspectMode.Click += (_, _) => ToggleAspectMode();

        var overlay = FindViewById<View>(Resource.Id.gestureOverlay)!;
        _gestureDetector = new GestureDetector(this, new PlayerGestureListener(this, overlay));
        float? dragStartX = null;
        float dragStartY = 0f;
        float startBrightness = 0.5f;
        int startVolume = 0;
        var verticalDragActive = false;

        overlay.Touch += (_, e) =>
        {
            var ev = e.Event;
            if (ev is null) { e.Handled = false; return; }
            if (_isLocked)
            {
                if (ev.ActionMasked == MotionEventActions.Up)
                    _btnUnlockScreen.Visibility = _btnUnlockScreen.Visibility == ViewStates.Visible ? ViewStates.Gone : ViewStates.Visible;
                e.Handled = true;
                return;
            }

            _gestureDetector.OnTouchEvent(ev);

            switch (ev.ActionMasked)
            {
                case MotionEventActions.Down:
                    dragStartX = ev.GetX();
                    dragStartY = ev.GetY();
                    verticalDragActive = false;
                    startBrightness = Window?.Attributes?.ScreenBrightness ?? 0.5f;
                    if (startBrightness < 0f) startBrightness = 0.5f;
                    startVolume = _audioManager?.GetStreamVolume(global::Android.Media.Stream.Music) ?? 0;
                    break;

                case MotionEventActions.Move:
                    if (dragStartX.HasValue && !_isBoosted2x && overlay.Height > 0)
                    {
                        var dy = dragStartY - ev.GetY();
                        var dx = ev.GetX() - dragStartX.Value;
                        if (!verticalDragActive && Math.Abs(dy) > 36f && Math.Abs(dy) > Math.Abs(dx) * 1.5f)
                            verticalDragActive = true;

                        if (verticalDragActive)
                        {
                            var delta = dy / (overlay.Height * 0.65f);
                            if (dragStartX.Value < overlay.Width * 0.5f)
                            {
                                var b = Math.Clamp(startBrightness + delta, 0.05f, 1f);
                                var lp = Window?.Attributes;
                                if (lp is not null)
                                {
                                    lp.ScreenBrightness = b;
                                    Window!.Attributes = lp;
                                }
                                ShowFeedback($"Helligkeit: {(int)(b * 100)}%");
                            }
                            else if (_audioManager is not null)
                            {
                                var maxVol = Math.Max(1, _audioManager.GetStreamMaxVolume(global::Android.Media.Stream.Music));
                                var vol = Math.Clamp((int)Math.Round(startVolume + delta * maxVol), 0, maxVol);
                                _audioManager.SetStreamVolume(global::Android.Media.Stream.Music, vol, 0);
                                ShowFeedback($"Lautstärke: {(int)(vol * 100f / maxVol)}%");
                            }
                        }
                    }
                    break;

                case MotionEventActions.Up:
                case MotionEventActions.Cancel:
                    dragStartX = null;
                    verticalDragActive = false;
                    if (_isBoosted2x)
                    {
                        _isBoosted2x = false;
                        _speedIndex = _preBoostSpeedIndex;
                        UpdateSpeedLabel();
                        ApplyAudioAndSpeed();
                    }
                    break;
            }
            e.Handled = true;
        };

        _btnPlayPause.Click += (_, _) => { TogglePlayPause(); ResetAutoHideHud(); };
        FindViewById<ImageButton>(Resource.Id.btnPrev)!.Click += (_, _) => { PlayPrev(); ResetAutoHideHud(); };
        FindViewById<ImageButton>(Resource.Id.btnNext)!.Click += (_, _) => { PlayNext(fromCompletion: false); ResetAutoHideHud(); };
        _btnMute.Click += (_, _) => { ToggleMute(); ResetAutoHideHud(); };
        _btnSpeed.Click += (_, _) => { CycleSpeed(); ResetAutoHideHud(); };
        _btnShuffle.Click += (_, _) => { ToggleShuffle(); ResetAutoHideHud(); };
        _btnLoop.Click += (_, _) => { ToggleLoop(); ResetAutoHideHud(); };

        _seekBar.StartTrackingTouch += (_, _) =>
        {
            _isUserSeeking = true;
            CancelAutoHideHud();
        };
        _seekBar.ProgressChanged += (_, e) =>
        {
            if (e.FromUser)
                _txtElapsed.Text = MediaFileHelper.FormatDuration(e.Progress);
        };
        _seekBar.StopTrackingTouch += (_, e) =>
        {
            _isUserSeeking = false;
            try { _videoView.SeekTo(e.SeekBar!.Progress); } catch { }
            ResetAutoHideHud();
        };

        _videoView.SetOnPreparedListener(new PreparedListener(mp =>
        {
            if (IsFinishing || IsDestroyed) return;
            _mediaPlayer = mp;
            _videoWidth = mp.VideoWidth;
            _videoHeight = mp.VideoHeight;
            _progress.Visibility = ViewStates.Gone;
            _seekBar.Max = Math.Max(1, mp.Duration);
            _txtDuration.Text = MediaFileHelper.FormatDuration(mp.Duration);
            ApplyAudioAndSpeed();

            if (_savedResumePosMs > 0 && _savedResumePosMs < mp.Duration)
            {
                _videoView.SeekTo(_savedResumePosMs);
                _savedResumePosMs = 0;
            }

            RequestAudioFocus();
            _videoView.Start();
            _btnPlayPause.SetImageResource(Resource.Drawable.ic_pause);
            StartTicker();
            ResetAutoHideHud();
        }));

        _videoView.SetOnCompletionListener(new CompletionListener(() =>
        {
            StopTicker();
            if (_repeatMode == 2 && _mediaPlayer is not null)
            {
                _videoView.SeekTo(0);
                _videoView.Start();
                _btnPlayPause.SetImageResource(Resource.Drawable.ic_pause);
                StartTicker();
                return;
            }
            PlayNext(fromCompletion: true);
        }));

        _videoView.SetOnErrorListener(new ErrorListener(() =>
        {
            _mediaPlayer = null;
            _progress.Visibility = ViewStates.Gone;
            StopTicker();
            Toast.MakeText(this, "Video konnte nicht abgespielt werden.", ToastLength.Short)?.Show();
            return true;
        }));

        UpdateLoopChip();
        UpdateSpeedLabel();

        var playlistId = Intent?.GetStringExtra(ExtraPlaylistId);
        var startIndex = Intent?.GetIntExtra(ExtraStartIndex, 0) ?? 0;
        _playlist = _state.Settings.VideoPlaylists.FirstOrDefault(p => p.Id == playlistId);

        if (_playlist is null || _playlist.Items.Count == 0)
        {
            Toast.MakeText(this, "Wiedergabeliste ist leer.", ToastLength.Short)?.Show();
            Finish();
            return;
        }

        _playOrder.AddRange(_playlist.Items);
        _currentIndex = Math.Clamp(startIndex, 0, _playOrder.Count - 1);
        _ = LoadAndPlayCurrentAsync();
    }

    private void SetScreenLocked(bool locked)
    {
        _isLocked = locked;
        if (locked)
        {
            _hudVisible = false;
            _toolbar.Visibility = ViewStates.Gone;
            _controlsOverlay.Visibility = ViewStates.Gone;
            _btnUnlockScreen.Visibility = ViewStates.Visible;
        }
        else
        {
            _btnUnlockScreen.Visibility = ViewStates.Gone;
            _hudVisible = true;
            _toolbar.Visibility = ViewStates.Visible;
            _controlsOverlay.Visibility = ViewStates.Visible;
            ResetAutoHideHud();
        }
    }

    private void ToggleAspectMode()
    {
        _isFillMode = !_isFillMode;
        _btnAspectMode.Text = _isFillMode ? "Ausfüllen" : "Einpassen";
        if (Build.VERSION.SdkInt >= BuildVersionCodes.J)
        {
            try
            {
                if (_mediaPlayer is not null)
                    _mediaPlayer.SetVideoScalingMode(_isFillMode ? VideoScalingMode.ScaleToFitWithCropping : VideoScalingMode.ScaleToFit);
            }
            catch { }
        }
        ResetAutoHideHud();
    }

    private void EnterPipMode()
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.O) return;
        try
        {
            var ratio = _videoWidth > 0 && _videoHeight > 0
                ? new Rational(Math.Clamp(_videoWidth, 1, 10000), Math.Clamp(_videoHeight, 1, 10000))
                : new Rational(16, 9);
            var pip = new PictureInPictureParams.Builder()!
                .SetAspectRatio(ratio)!
                .Build()!;
            EnterPictureInPictureMode(pip);
        }
        catch { }
    }

    public override void OnPictureInPictureModeChanged(bool isInPictureInPictureMode, Configuration newConfig)
    {
        base.OnPictureInPictureModeChanged(isInPictureInPictureMode, newConfig);
        if (isInPictureInPictureMode)
        {
            _toolbar.Visibility = ViewStates.Gone;
            _controlsOverlay.Visibility = ViewStates.Gone;
            _btnUnlockScreen.Visibility = ViewStates.Gone;
        }
        else if (!_isLocked)
        {
            _toolbar.Visibility = _hudVisible ? ViewStates.Visible : ViewStates.Gone;
            _controlsOverlay.Visibility = _hudVisible ? ViewStates.Visible : ViewStates.Gone;
        }
    }

    private void ShowQueueDialog()
    {
        var names = _playOrder.Select((it, i) => $"{i + 1}. {it.FileName} ({MediaFileHelper.FormatDuration(it.DurationMs)})").ToArray();
        new MaterialAlertDialogBuilder(this)
            .SetTitle($"Warteschlange ({_playOrder.Count})")
            .SetSingleChoiceItems(names, _currentIndex, (s, e) =>
            {
                if (e.Which >= 0 && e.Which < _playOrder.Count)
                {
                    _currentIndex = e.Which;
                    _ = LoadAndPlayCurrentAsync();
                }
                (s as Dialog)?.Dismiss();
            })
            .SetNegativeButton("Schließen", (_, _) => { })
            .Show();
    }

    private void ResetAutoHideHud()
    {
        CancelAutoHideHud();
        if (!_hudVisible || _isLocked || _isUserSeeking || !_videoView.IsPlaying)
            return;

        _autoHideHudRunnable = new Java.Lang.Runnable(() =>
        {
            if (IsFinishing || IsDestroyed || _isLocked || _isUserSeeking || !_videoView.IsPlaying)
                return;
            _hudVisible = false;
            _toolbar.Visibility = ViewStates.Gone;
            _controlsOverlay.Visibility = ViewStates.Gone;
        });
        _handler.PostDelayed(_autoHideHudRunnable, 3500);
    }

    private void CancelAutoHideHud()
    {
        if (_autoHideHudRunnable is not null)
        {
            _handler.RemoveCallbacks(_autoHideHudRunnable);
            _autoHideHudRunnable = null;
        }
    }

    private async Task LoadAndPlayCurrentAsync()
    {
        if (_playOrder.Count == 0) return;
        _currentIndex = Math.Clamp(_currentIndex, 0, _playOrder.Count - 1);
        var entry = _playOrder[_currentIndex];
        var version = ++_loadVersion;

        StopTicker();
        _mediaPlayer = null;
        try { _videoView.StopPlayback(); } catch { }

        _toolbar.Title = entry.FileName;
        _toolbar.Subtitle = $"{_playlist?.Name ?? "Playlist"} · {_currentIndex + 1} / {_playOrder.Count}";
        _progress.Visibility = ViewStates.Visible;
        _seekBar.Progress = 0;
        _txtElapsed.Text = "0:00";

        AndroidUri? uri = null;
        if (!string.IsNullOrWhiteSpace(entry.ContentUri))
            uri = AndroidUri.Parse(entry.ContentUri);
        else if (!string.IsNullOrWhiteSpace(entry.LocalPath) && File.Exists(entry.LocalPath))
            uri = AndroidUri.FromFile(new Java.IO.File(entry.LocalPath));
        else if (!string.IsNullOrWhiteSpace(entry.RemotePath))
        {
            var tempItem = new MediaItem
            {
                DirectoryName = entry.DirectoryName,
                FileName = entry.FileName,
                RemotePath = entry.RemotePath,
                MediaType = MediaType.Video,
                LocationState = MediaLocationState.RemoteOnly
            };
            var path = await _state.Thumbnails.GetOrDownloadRemoteFullFileAsync(tempItem).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(path))
                uri = AndroidUri.FromFile(new Java.IO.File(path));
        }

        if (version != _loadVersion || IsFinishing || IsDestroyed)
            return;

        RunOnUiThread(() =>
        {
            if (version != _loadVersion || IsFinishing || IsDestroyed) return;
            if (uri is null)
            {
                _progress.Visibility = ViewStates.Gone;
                Toast.MakeText(this, $"„{entry.FileName}“ konnte nicht geladen werden.", ToastLength.Short)?.Show();
                return;
            }
            _videoView.SetVideoURI(uri);
        });
    }

    private void TogglePlayPause()
    {
        if (_mediaPlayer is null) return;
        if (_videoView.IsPlaying)
        {
            _videoView.Pause();
            _btnPlayPause.SetImageResource(Resource.Drawable.ic_play);
            StopTicker();
            CancelAutoHideHud();
        }
        else
        {
            RequestAudioFocus();
            _videoView.Start();
            _btnPlayPause.SetImageResource(Resource.Drawable.ic_pause);
            StartTicker();
            ResetAutoHideHud();
        }
    }

    private void PlayPrev()
    {
        if (_playOrder.Count == 0) return;
        if (_mediaPlayer is not null && _videoView.CurrentPosition > 3000)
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
        else if (_repeatMode == 1)
        {
            _currentIndex = 0;
            _ = LoadAndPlayCurrentAsync();
        }
        else if (fromCompletion)
        {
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
        UpdateSpeedLabel();
        ApplyAudioAndSpeed();
    }

    private void UpdateSpeedLabel()
    {
        var sp = _speeds[_speedIndex];
        _btnSpeed.Text = sp % 1 == 0 ? $"{sp:0}x" : $"{sp:0.##}x";
    }

    private void ToggleShuffle()
    {
        _shuffle = !_shuffle;
        if (_playlist is null) return;
        var currentKey = _playOrder.Count > 0 ? _playOrder[_currentIndex].MediaKey : string.Empty;
        _playOrder.Clear();
        _playOrder.AddRange(_playlist.Items);
        if (_shuffle && _playOrder.Count > 1)
        {
            var rng = new Random();
            for (var i = _playOrder.Count - 1; i > 0; i--)
            {
                var j = rng.Next(i + 1);
                (_playOrder[i], _playOrder[j]) = (_playOrder[j], _playOrder[i]);
            }
        }
        var found = _playOrder.FindIndex(x => x.MediaKey.Equals(currentKey, StringComparison.OrdinalIgnoreCase));
        _currentIndex = found >= 0 ? found : 0;
        _toolbar.Subtitle = $"{_playlist.Name} · {_currentIndex + 1} / {_playOrder.Count}";
        _btnShuffle.SetTextColor(_shuffle ? Color.ParseColor("#7C9BFF") : Color.ParseColor("#94A3B8"));
    }

    private void ToggleLoop()
    {
        _repeatMode = (_repeatMode + 1) % 3;
        _state.Settings.VideoRepeatMode = _repeatMode;
        _state.SaveSettings();
        UpdateLoopChip();
    }

    private void UpdateLoopChip()
    {
        (_btnLoop.Text, var colorHex) = _repeatMode switch
        {
            2 => ("1× Loop", "#7C9BFF"),
            1 => ("Loop", "#4FD1C5"),
            _ => ("Aus", "#94A3B8")
        };
        _btnLoop.SetTextColor(Color.ParseColor(colorHex));
    }

    private void ApplyAudioAndSpeed()
    {
        var mp = _mediaPlayer;
        if (mp is null) return;
        try
        {
            var vol = _isMuted ? 0f : 1f;
            mp.SetVolume(vol, vol);
            if (Build.VERSION.SdkInt >= BuildVersionCodes.M)
            {
                var wasPlaying = _videoView.IsPlaying;
                var p = mp.PlaybackParams;
                p.SetSpeed(_speeds[_speedIndex]);
                mp.PlaybackParams = p;
                if (!wasPlaying)
                {
                    _videoView.Pause();
                    _btnPlayPause.SetImageResource(Resource.Drawable.ic_play);
                }
            }
        }
        catch { }
    }

    private void ToggleFullscreen()
    {
        _isFullscreen = !_isFullscreen;
        if (_isFullscreen)
        {
            RequestedOrientation = (_videoHeight > _videoWidth && _videoWidth > 0)
                ? ScreenOrientation.Portrait
                : ScreenOrientation.SensorLandscape;
            var controller = WindowCompat.GetInsetsController(Window!, Window!.DecorView);
            if (controller is not null)
            {
                controller.SystemBarsBehavior = WindowInsetsControllerCompat.BehaviorShowTransientBarsBySwipe;
                controller.Hide(WindowInsetsCompat.Type.SystemBars());
            }
        }
        else
        {
            RequestedOrientation = ScreenOrientation.Unspecified;
            var controller = WindowCompat.GetInsetsController(Window!, Window!.DecorView);
            controller?.Show(WindowInsetsCompat.Type.SystemBars());
        }
    }

    private void SeekRelative(int deltaSec)
    {
        if (_mediaPlayer is null) return;
        _cumulativeSeekSec += deltaSec;
        var target = Math.Clamp(_videoView.CurrentPosition + deltaSec * 1000, 0, Math.Max(0, _mediaPlayer.Duration));
        _videoView.SeekTo(target);
        _txtElapsed.Text = MediaFileHelper.FormatDuration(target);
        var sign = _cumulativeSeekSec > 0 ? "+" : "";
        ShowFeedback($"{sign}{_cumulativeSeekSec} Sek.");
    }

    private void ShowFeedback(string text)
    {
        _txtSeekFeedback.Text = text;
        _txtSeekFeedback.Visibility = ViewStates.Visible;
        if (_hideSeekFeedbackRunnable is not null)
            _handler.RemoveCallbacks(_hideSeekFeedbackRunnable);
        _hideSeekFeedbackRunnable = new Java.Lang.Runnable(() =>
        {
            _txtSeekFeedback.Visibility = ViewStates.Gone;
            _cumulativeSeekSec = 0;
        });
        _handler.PostDelayed(_hideSeekFeedbackRunnable, 850);
    }

    private void StartTicker()
    {
        StopTicker();
        _tickRunnable = new Java.Lang.Runnable(() =>
        {
            if (IsFinishing || IsDestroyed || _mediaPlayer is null) return;
            try
            {
                if (!_isUserSeeking)
                {
                    var pos = _videoView.CurrentPosition;
                    _seekBar.Progress = pos;
                    _txtElapsed.Text = MediaFileHelper.FormatDuration(pos);
                }
                if (_videoView.IsPlaying)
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

    private MediaItem? GetCurrentMediaItem()
    {
        if (_playOrder.Count == 0 || _currentIndex < 0 || _currentIndex >= _playOrder.Count)
            return null;
        var entry = _playOrder[_currentIndex];
        return _state.FindMediaByKeys([entry.MediaKey]).FirstOrDefault() ?? new MediaItem
        {
            FileName = entry.FileName,
            DirectoryName = entry.DirectoryName,
            ContentUri = entry.ContentUri,
            LocalPath = entry.LocalPath,
            RemotePath = entry.RemotePath,
            MediaType = MediaType.Video,
            DurationMs = entry.DurationMs,
            LocationState = !string.IsNullOrWhiteSpace(entry.RemotePath) && string.IsNullOrWhiteSpace(entry.LocalPath)
                ? MediaLocationState.RemoteOnly
                : MediaLocationState.LocalOnly
        };
    }

    private void ShowCurrentVideoInfo()
    {
        var item = GetCurrentMediaItem();
        if (item is not null)
            MediaInfoSheetHelper.Show(this, _state, item);
    }

    private void RequestAudioFocus()
    {
        if (_audioManager is null || _audioFocusListener is null) return;
        try
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            {
                var req = new AudioFocusRequestClass.Builder(AudioFocus.Gain)!
                    .SetOnAudioFocusChangeListener(_audioFocusListener)!
                    .Build()!;
                _audioManager.RequestAudioFocus(req);
            }
        }
        catch { }
    }

    protected override void OnResume()
    {
        base.OnResume();
        _state.Cast.StateChanged += OnCastStateChanged;
        _noisyReceiver = new NoisyAudioReceiver(this);
        RegisterReceiver(_noisyReceiver, new IntentFilter(AudioManager.ActionAudioBecomingNoisy));
    }

    protected override void OnPause()
    {
        base.OnPause();
        _state.Cast.StateChanged -= OnCastStateChanged;
        if (_noisyReceiver is not null)
        {
            try { UnregisterReceiver(_noisyReceiver); } catch { }
            _noisyReceiver = null;
        }
        CancelAutoHideHud();
        StopTicker();
        if (Build.VERSION.SdkInt >= BuildVersionCodes.N && IsInPictureInPictureMode)
            return;
        if (_mediaPlayer is not null && _videoView.IsPlaying)
        {
            _savedResumePosMs = _videoView.CurrentPosition;
            _videoView.Pause();
            _btnPlayPause.SetImageResource(Resource.Drawable.ic_play);
        }
    }

    protected override void OnDestroy()
    {
        CancelAutoHideHud();
        StopTicker();
        if (_hideSeekFeedbackRunnable is not null)
            _handler.RemoveCallbacks(_hideSeekFeedbackRunnable);
        _mediaPlayer = null;
        try { _videoView.StopPlayback(); } catch { }
        base.OnDestroy();
    }

    private void OnCastStateChanged()
    {
        RunOnUiThread(() =>
        {
            if (IsFinishing || IsDestroyed) return;
            var castBtn = FindViewById<ImageButton>(Resource.Id.btnVideoCast);
            castBtn?.SetImageResource(_state.Cast.IsConnected ? Resource.Drawable.ic_cast_connected : Resource.Drawable.ic_cast);
        });
    }

    private sealed class PlayerGestureListener(VideoPlayerActivity owner, View overlay) : GestureDetector.SimpleOnGestureListener
    {
        public override bool OnSingleTapConfirmed(MotionEvent e)
        {
            if (owner._isLocked) return true;
            owner._hudVisible = !owner._hudVisible;
            var vis = owner._hudVisible ? ViewStates.Visible : ViewStates.Gone;
            owner._toolbar.Visibility = vis;
            owner._controlsOverlay.Visibility = vis;
            if (owner._hudVisible)
                owner.ResetAutoHideHud();
            else
                owner.CancelAutoHideHud();
            return true;
        }

        public override bool OnDoubleTap(MotionEvent e)
        {
            if (owner._isLocked) return true;
            var isRight = e.GetX() > overlay.Width * 0.5f;
            owner.SeekRelative(isRight ? 10 : -10);
            return true;
        }

        public override void OnLongPress(MotionEvent e)
        {
            if (owner._isLocked || !owner._videoView.IsPlaying) return;
            owner._preBoostSpeedIndex = owner._speedIndex;
            owner._isBoosted2x = true;
            owner._speedIndex = owner._speeds.Length - 1;
            owner.UpdateSpeedLabel();
            owner.ApplyAudioAndSpeed();
            owner.ShowFeedback("2x >>");
        }
    }

    private sealed class AudioFocusListener(VideoPlayerActivity owner) : Java.Lang.Object, AudioManager.IOnAudioFocusChangeListener
    {
        public void OnAudioFocusChange(AudioFocus focusChange)
        {
            if (focusChange is AudioFocus.Loss or AudioFocus.LossTransient)
            {
                owner.RunOnUiThread(() =>
                {
                    if (owner._mediaPlayer is not null && owner._videoView.IsPlaying)
                    {
                        owner._videoView.Pause();
                        owner._btnPlayPause.SetImageResource(Resource.Drawable.ic_play);
                    }
                });
            }
        }
    }

    private sealed class NoisyAudioReceiver(VideoPlayerActivity owner) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (intent?.Action == AudioManager.ActionAudioBecomingNoisy &&
                owner._mediaPlayer is not null && owner._videoView.IsPlaying)
            {
                owner._videoView.Pause();
                owner._btnPlayPause.SetImageResource(Resource.Drawable.ic_play);
            }
        }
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
