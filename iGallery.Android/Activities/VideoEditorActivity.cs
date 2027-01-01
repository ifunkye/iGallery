using Android.App;
using Android.Graphics;
using Android.Media;
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.AppCompat.App;
using Google.Android.Material.AppBar;
using Google.Android.Material.Button;
using Google.Android.Material.MaterialSwitch;
using iGallery.Android.Services;
using iGallery.Core.Services;
using Java.Nio;
using AndroidUri = Android.Net.Uri;

namespace iGallery.Android.Activities;

[Activity(Label = "@string/video_editor_title", Theme = "@style/Theme.iGallery")]
public sealed class VideoEditorActivity : AppCompatActivity
{
    public const string ExtraContentUri = "content_uri";
    public const string ExtraLocalPath = "local_path";
    public const string ExtraDirectoryName = "directory_name";
    public const string ExtraFileName = "file_name";

    private const string StateStartMs = "trim_start_ms";
    private const string StateEndMs = "trim_end_ms";

    private GalleryAppState _state = null!;
    private string? _contentUri;
    private string? _localPath;
    private string _directoryName = "iGallery";
    private string _fileName = "video.mp4";

    private VideoView _videoView = null!;
    private ProgressBar _progress = null!;
    private ImageButton _btnPlayPause = null!;
    private SeekBar _seekStart = null!;
    private SeekBar _seekEnd = null!;
    private TextView _txtStart = null!;
    private TextView _txtEnd = null!;
    private TextView _txtSummary = null!;
    private LinearLayout _filmstripContainer = null!;
    private MaterialSwitch _switchMuteAudio = null!;
    private MaterialButton _btnExtractFrame = null!;
    private MaterialButton _btnTrimSave = null!;

    private Handler _handler = null!;
    private Java.Lang.Runnable? _tickRunnable;
    private int _durationMs;
    private int _startMs;
    private int _endMs;
    private int _savedStartMs = -1;
    private int _savedEndMs = -1;
    private bool _isBusy;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(Resource.Layout.activity_video_editor);
        UiHelpers.ApplyRootSystemBarInsets(this);

        if (savedInstanceState is not null)
        {
            _savedStartMs = savedInstanceState.GetInt(StateStartMs, -1);
            _savedEndMs = savedInstanceState.GetInt(StateEndMs, -1);
        }

        _state = GalleryAppState.Get(this);
        _handler = new Handler(Looper.MainLooper!);
        _contentUri = Intent?.GetStringExtra(ExtraContentUri);
        _localPath = Intent?.GetStringExtra(ExtraLocalPath);
        _directoryName = Intent?.GetStringExtra(ExtraDirectoryName) ?? "iGallery";
        _fileName = Intent?.GetStringExtra(ExtraFileName) ?? "video.mp4";

        var toolbar = FindViewById<MaterialToolbar>(Resource.Id.toolbar)!;
        toolbar.NavigationClick += (_, _) => Finish();

        _videoView = FindViewById<VideoView>(Resource.Id.videoPreview)!;
        _progress = FindViewById<ProgressBar>(Resource.Id.progressVideoEditor)!;
        _btnPlayPause = FindViewById<ImageButton>(Resource.Id.btnPlayPause)!;
        _seekStart = FindViewById<SeekBar>(Resource.Id.seekStart)!;
        _seekEnd = FindViewById<SeekBar>(Resource.Id.seekEnd)!;
        _txtStart = FindViewById<TextView>(Resource.Id.txtTrimStart)!;
        _txtEnd = FindViewById<TextView>(Resource.Id.txtTrimEnd)!;
        _txtSummary = FindViewById<TextView>(Resource.Id.txtRangeSummary)!;
        _filmstripContainer = FindViewById<LinearLayout>(Resource.Id.filmstripContainer)!;
        _switchMuteAudio = FindViewById<MaterialSwitch>(Resource.Id.switchMuteAudio)!;
        _btnExtractFrame = FindViewById<MaterialButton>(Resource.Id.btnExtractFrame)!;
        _btnTrimSave = FindViewById<MaterialButton>(Resource.Id.btnTrimSave)!;

        var uri = !string.IsNullOrWhiteSpace(_contentUri)
            ? AndroidUri.Parse(_contentUri)
            : (!string.IsNullOrWhiteSpace(_localPath) ? AndroidUri.FromFile(new Java.IO.File(_localPath)) : null);

        if (uri is null)
        {
            Toast.MakeText(this, "Videoquelle fehlt.", ToastLength.Long)?.Show();
            Finish();
            return;
        }

        _videoView.SetVideoURI(uri);
        _videoView.Prepared += (_, _) =>
        {
            _durationMs = Math.Max(1000, _videoView.Duration);
            _startMs = _savedStartMs >= 0 ? Math.Clamp(_savedStartMs, 0, _durationMs - 500) : 0;
            _endMs = _savedEndMs > _startMs ? Math.Clamp(_savedEndMs, _startMs + 500, _durationMs) : _durationMs;

            _seekStart.Max = _durationMs;
            _seekEnd.Max = _durationMs;
            _seekStart.Progress = _startMs;
            _seekEnd.Progress = _endMs;
            UpdateLabels();
            _videoView.SeekTo(Math.Max(100, _startMs));
            _ = LoadFilmstripAsync();
        };

        _videoView.Completion += (_, _) =>
        {
            StopTicker();
            _btnPlayPause.SetImageResource(Resource.Drawable.ic_play);
        };

        _videoView.Error += (_, _) =>
        {
            StopTicker();
            _btnPlayPause.SetImageResource(Resource.Drawable.ic_play);
            Toast.MakeText(this, "Video-Vorschau konnte nicht geladen werden.", ToastLength.Short)?.Show();
        };

        _btnPlayPause.Click += (_, _) =>
        {
            if (_videoView.IsPlaying)
            {
                _videoView.Pause();
                StopTicker();
                _btnPlayPause.SetImageResource(Resource.Drawable.ic_play);
            }
            else
            {
                if (_videoView.CurrentPosition < _startMs || _videoView.CurrentPosition >= _endMs)
                    _videoView.SeekTo(_startMs);
                _videoView.Start();
                _btnPlayPause.SetImageResource(Resource.Drawable.ic_pause);
                StartTicker();
            }
        };

        _seekStart.ProgressChanged += (_, e) =>
        {
            if (!e.FromUser) return;
            SetStartMs(e.Progress);
        };

        _seekEnd.ProgressChanged += (_, e) =>
        {
            if (!e.FromUser) return;
            SetEndMs(e.Progress);
        };

        FindViewById<MaterialButton>(Resource.Id.btnStartMinus)!.Click += (_, _) => SetStartMs(_startMs - 500);
        FindViewById<MaterialButton>(Resource.Id.btnStartPlus)!.Click += (_, _) => SetStartMs(_startMs + 500);
        FindViewById<MaterialButton>(Resource.Id.btnEndMinus)!.Click += (_, _) => SetEndMs(_endMs - 500);
        FindViewById<MaterialButton>(Resource.Id.btnEndPlus)!.Click += (_, _) => SetEndMs(_endMs + 500);

        _btnExtractFrame.Click += (_, _) => _ = ExtractFrameAsync();
        _btnTrimSave.Click += (_, _) => _ = TrimAndSaveAsync();
    }

    private void SetStartMs(int ms)
    {
        if (_durationMs <= 0) return;
        _startMs = Math.Clamp(ms, 0, Math.Max(0, _endMs - 500));
        _seekStart.Progress = _startMs;
        _videoView.SeekTo(_startMs);
        UpdateLabels();
    }

    private void SetEndMs(int ms)
    {
        if (_durationMs <= 0) return;
        _endMs = Math.Clamp(ms, Math.Min(_durationMs, _startMs + 500), _durationMs);
        _seekEnd.Progress = _endMs;
        _videoView.SeekTo(_endMs);
        UpdateLabels();
    }

    private void StartTicker()
    {
        StopTicker();
        _tickRunnable = new Java.Lang.Runnable(() =>
        {
            if (IsFinishing || IsDestroyed) return;
            try
            {
                if (_videoView.IsPlaying && _videoView.CurrentPosition >= _endMs)
                {
                    _videoView.Pause();
                    _videoView.SeekTo(_startMs);
                    _btnPlayPause.SetImageResource(Resource.Drawable.ic_play);
                    return;
                }
                if (_videoView.IsPlaying)
                    _handler.PostDelayed(_tickRunnable!, 100);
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

    private async Task LoadFilmstripAsync()
    {
        if (_durationMs <= 0 || IsFinishing || IsDestroyed) return;
        const int frameCount = 8;

        var frames = await Task.Run(() =>
        {
            var list = new List<Bitmap>(frameCount);
            using var retriever = new MediaMetadataRetriever();
            try
            {
                if (!string.IsNullOrWhiteSpace(_contentUri))
                    retriever.SetDataSource(this, AndroidUri.Parse(_contentUri)!);
                else if (!string.IsNullOrWhiteSpace(_localPath))
                    retriever.SetDataSource(_localPath);
                else
                    return list;

                for (var i = 0; i < frameCount; i++)
                {
                    var timeUs = (long)(_durationMs * (i + 0.5) / frameCount) * 1000L;
                    Bitmap? bmp;
                    if (Build.VERSION.SdkInt >= BuildVersionCodes.OMr1)
                        bmp = retriever.GetScaledFrameAtTime(timeUs, Option.ClosestSync, 140, 140);
                    else
                        bmp = retriever.GetFrameAtTime(timeUs, Option.ClosestSync);
                    if (bmp is not null)
                        list.Add(bmp);
                }
            }
            catch { }
            return list;
        }).ConfigureAwait(false);

        RunOnUiThread(() =>
        {
            if (IsFinishing || IsDestroyed)
            {
                foreach (var b in frames) b.Recycle();
                return;
            }
            _filmstripContainer.RemoveAllViews();
            foreach (var bmp in frames)
            {
                var iv = new ImageView(this);
                iv.SetScaleType(ImageView.ScaleType.CenterCrop);
                iv.SetImageBitmap(bmp);
                var lp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent, 1f);
                _filmstripContainer.AddView(iv, lp);
            }
        });
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        _progress.Visibility = busy ? ViewStates.Visible : ViewStates.Gone;
        _btnExtractFrame.Enabled = !busy;
        _btnTrimSave.Enabled = !busy;
    }

    private void UpdateLabels()
    {
        var startText = MediaFileHelper.FormatDuration(_startMs);
        var endText = MediaFileHelper.FormatDuration(_endMs);
        var durText = MediaFileHelper.FormatDuration(Math.Max(0, _endMs - _startMs));
        _txtStart.Text = $"Start: {startText}";
        _txtEnd.Text = $"Ende: {endText}";
        _txtSummary.Text = $"Bereich: {startText} – {endText} ({durText})";
    }

    private async Task ExtractFrameAsync()
    {
        if (_isBusy) return;
        SetBusy(true);
        var posUs = (long)_videoView.CurrentPosition * 1000L;
        try
        {
            var bmp = await Task.Run(() =>
            {
                using var retriever = new MediaMetadataRetriever();
                if (!string.IsNullOrWhiteSpace(_contentUri))
                    retriever.SetDataSource(this, AndroidUri.Parse(_contentUri)!);
                else if (!string.IsNullOrWhiteSpace(_localPath))
                    retriever.SetDataSource(_localPath);
                else
                    return null;

                return retriever.GetFrameAtTime(posUs, Option.Closest)
                    ?? retriever.GetFrameAtTime(posUs, Option.ClosestSync);
            });

            if (IsFinishing || IsDestroyed)
            {
                bmp?.Recycle();
                return;
            }

            if (bmp is null)
            {
                Toast.MakeText(this, "Einzelbild konnte nicht gelesen werden.", ToastLength.Short)?.Show();
                return;
            }

            var frameName = System.IO.Path.ChangeExtension(MediaFileHelper.BuildEditedFileName(_fileName, "frame"), ".jpg");
            var saved = await _state.LocalMedia.SaveBitmapToMediaStoreAsync(bmp, _directoryName, frameName, null);
            bmp.Recycle();

            if (saved is not null)
            {
                Toast.MakeText(this, $"Einzelbild gespeichert: {frameName}", ToastLength.Long)?.Show();
                await _state.RefreshCatalogAsync(includeRemote: false);
            }
            else
            {
                Toast.MakeText(this, "Einzelbild konnte nicht gespeichert werden.", ToastLength.Long)?.Show();
            }
        }
        catch (Exception ex)
        {
            if (!IsFinishing && !IsDestroyed)
                Toast.MakeText(this, $"Fehler: {ex.Message}", ToastLength.Long)?.Show();
        }
        finally
        {
            if (!IsFinishing && !IsDestroyed)
                SetBusy(false);
        }
    }

    private async Task TrimAndSaveAsync()
    {
        if (_isBusy || _durationMs <= 0 || _endMs <= _startMs) return;
        var muteAudio = _switchMuteAudio.Checked;
        SetBusy(true);
        var tempOut = System.IO.Path.Combine(CacheDir!.AbsolutePath, $"trim_{Guid.NewGuid():N}.mp4");

        try
        {
            await Task.Run(() => TrimVideoMp4(tempOut, _startMs * 1000L, _endMs * 1000L, muteAudio));

            var outName = System.IO.Path.ChangeExtension(MediaFileHelper.BuildEditedFileName(_fileName, "trim"), ".mp4");
            var saved = await _state.LocalMedia.SaveVideoFileToMediaStoreAsync(tempOut, _directoryName, outName);

            if (!IsFinishing && !IsDestroyed)
            {
                if (saved is not null)
                {
                    Toast.MakeText(this, $"Video gespeichert: {outName}", ToastLength.Long)?.Show();
                    await _state.RefreshCatalogAsync(includeRemote: false);
                }
                else
                {
                    Toast.MakeText(this, "Video konnte nicht in MediaStore gespeichert werden.", ToastLength.Long)?.Show();
                }
            }
        }
        catch (Exception ex)
        {
            if (!IsFinishing && !IsDestroyed)
                Toast.MakeText(this, $"Video-Schnitt fehlgeschlagen: {ex.Message}", ToastLength.Long)?.Show();
        }
        finally
        {
            try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
            if (!IsFinishing && !IsDestroyed)
                SetBusy(false);
        }
    }

    private void TrimVideoMp4(string outputPath, long startUs, long endUs, bool muteAudio)
    {
        var extractor = new MediaExtractor();
        MediaMuxer? muxer = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(_contentUri))
                extractor.SetDataSource(this, AndroidUri.Parse(_contentUri)!, null);
            else if (!string.IsNullOrWhiteSpace(_localPath))
                extractor.SetDataSource(_localPath);
            else
                throw new InvalidOperationException("Keine Videoquelle vorhanden.");

            muxer = new MediaMuxer(outputPath, MuxerOutputType.Mpeg4);
            var indexMap = new Dictionary<int, int>();
            var trackDone = new HashSet<int>();
            var maxBufferSize = 2 * 1024 * 1024;
            var primaryVideoTrack = -1;

            for (var i = 0; i < extractor.TrackCount; i++)
            {
                var format = extractor.GetTrackFormat(i);
                var mime = format.GetString(MediaFormat.KeyMime) ?? string.Empty;
                var isVideo = mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
                var isAudio = mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);

                if (isVideo)
                {
                    if (!mime.Contains("avc", StringComparison.OrdinalIgnoreCase) &&
                        !mime.Contains("hevc", StringComparison.OrdinalIgnoreCase) &&
                        !mime.Contains("mp4v", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new NotSupportedException($"Video-Codec '{mime}' wird für verlustfreien MP4-Schnitt nicht unterstützt.");
                    }
                    primaryVideoTrack = i;
                }
                else if (isAudio && !muteAudio)
                {
                    if (!mime.Contains("mp4a", StringComparison.OrdinalIgnoreCase) &&
                        !mime.Contains("aac", StringComparison.OrdinalIgnoreCase))
                    {
                        continue; // Skip incompatible audio codec safely instead of crashing muxer.
                    }
                }
                else
                {
                    continue;
                }

                extractor.SelectTrack(i);
                var muxTrack = muxer.AddTrack(format);
                indexMap[i] = muxTrack;

                if (format.ContainsKey(MediaFormat.KeyMaxInputSize))
                {
                    var sz = format.GetInteger(MediaFormat.KeyMaxInputSize);
                    if (sz > maxBufferSize) maxBufferSize = sz;
                }
            }

            if (indexMap.Count == 0)
                throw new InvalidOperationException("Keine unterstützten Video-/Audio-Spuren gefunden.");

            try
            {
                using var retriever = new MediaMetadataRetriever();
                if (!string.IsNullOrWhiteSpace(_contentUri))
                    retriever.SetDataSource(this, AndroidUri.Parse(_contentUri)!);
                else if (!string.IsNullOrWhiteSpace(_localPath))
                    retriever.SetDataSource(_localPath);

                var rotStr = retriever.ExtractMetadata(MetadataKey.VideoRotation);
                if (int.TryParse(rotStr, out var rot))
                    muxer.SetOrientationHint(rot);
            }
            catch { }

            extractor.SeekTo(startUs, MediaExtractorSeekTo.PreviousSync);
            var actualStartUs = extractor.SampleTime >= 0 ? extractor.SampleTime : startUs;

            var buffer = ByteBuffer.Allocate(maxBufferSize)!;
            var info = new MediaCodec.BufferInfo();
            var sawVideoKeyframe = primaryVideoTrack < 0;

            muxer.Start();
            while (trackDone.Count < indexMap.Count)
            {
                var trackIndex = extractor.SampleTrackIndex;
                if (trackIndex < 0) break;

                var sampleTime = extractor.SampleTime;
                if (sampleTime > endUs)
                {
                    trackDone.Add(trackIndex);
                    extractor.Advance();
                    continue;
                }

                if (!indexMap.TryGetValue(trackIndex, out var muxTrack))
                {
                    extractor.Advance();
                    continue;
                }

                var isSync = extractor.SampleFlags.HasFlag(MediaExtractorSampleFlags.Sync);
                if (trackIndex == primaryVideoTrack && isSync)
                    sawVideoKeyframe = true;

                if (sawVideoKeyframe && sampleTime >= actualStartUs)
                {
                    buffer.Clear();
                    var readSize = extractor.ReadSampleData(buffer, 0);
                    if (readSize < 0)
                    {
                        trackDone.Add(trackIndex);
                        extractor.Advance();
                        continue;
                    }

                    info.Offset = 0;
                    info.Size = readSize;
                    info.PresentationTimeUs = Math.Max(0, sampleTime - actualStartUs);
                    info.Flags = isSync ? MediaCodecBufferFlags.KeyFrame : MediaCodecBufferFlags.None;
                    muxer.WriteSampleData(muxTrack, buffer, info);
                }

                extractor.Advance();
            }

            muxer.Stop();
        }
        finally
        {
            try { muxer?.Release(); } catch { }
            try { extractor.Release(); } catch { }
        }
    }

    protected override void OnPause()
    {
        base.OnPause();
        StopTicker();
        if (_videoView.IsPlaying)
        {
            _videoView.Pause();
            _btnPlayPause.SetImageResource(Resource.Drawable.ic_play);
        }
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        outState.PutInt(StateStartMs, _startMs);
        outState.PutInt(StateEndMs, _endMs);
    }

    protected override void OnDestroy()
    {
        StopTicker();
        try { _videoView.StopPlayback(); } catch { }
        base.OnDestroy();
    }
}
