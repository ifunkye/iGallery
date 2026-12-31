using Android.App;
using Android.Media;
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.AppCompat.App;
using Google.Android.Material.AppBar;
using Google.Android.Material.Button;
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

    private int _durationMs;
    private int _startMs;
    private int _endMs;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(Resource.Layout.activity_video_editor);
        UiHelpers.ApplyRootSystemBarInsets(this);

        _state = GalleryAppState.Get(this);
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
            _startMs = 0;
            _endMs = _durationMs;

            _seekStart.Max = _durationMs;
            _seekEnd.Max = _durationMs;
            _seekStart.Progress = 0;
            _seekEnd.Progress = _durationMs;
            UpdateLabels();
            _videoView.SeekTo(100);
        };

        _btnPlayPause.Click += (_, _) =>
        {
            if (_videoView.IsPlaying)
            {
                _videoView.Pause();
                _btnPlayPause.SetImageResource(Resource.Drawable.ic_play);
            }
            else
            {
                if (_videoView.CurrentPosition < _startMs || _videoView.CurrentPosition >= _endMs)
                    _videoView.SeekTo(_startMs);
                _videoView.Start();
                _btnPlayPause.SetImageResource(Resource.Drawable.ic_pause);
            }
        };

        _seekStart.ProgressChanged += (_, e) =>
        {
            if (!e.FromUser) return;
            _startMs = Math.Min(e.Progress, Math.Max(0, _endMs - 500));
            _seekStart.Progress = _startMs;
            _videoView.SeekTo(_startMs);
            UpdateLabels();
        };

        _seekEnd.ProgressChanged += (_, e) =>
        {
            if (!e.FromUser) return;
            _endMs = Math.Max(e.Progress, Math.Min(_durationMs, _startMs + 500));
            _seekEnd.Progress = _endMs;
            _videoView.SeekTo(_endMs);
            UpdateLabels();
        };

        FindViewById<MaterialButton>(Resource.Id.btnExtractFrame)!.Click += (_, _) => _ = ExtractFrameAsync();
        FindViewById<MaterialButton>(Resource.Id.btnTrimSave)!.Click += (_, _) => _ = TrimAndSaveAsync();
    }

    private void UpdateLabels()
    {
        var len = Math.Max(0, _endMs - _startMs);
        _txtStart.Text = $"Start: {MediaFileHelper.FormatDuration(_startMs)}";
        _txtEnd.Text = $"Ende: {MediaFileHelper.FormatDuration(_endMs)}";
        _txtSummary.Text = $"Bereich: {MediaFileHelper.FormatDuration(_startMs)} – {MediaFileHelper.FormatDuration(_endMs)} ({MediaFileHelper.FormatDuration(len)})";
    }

    private async Task ExtractFrameAsync()
    {
        _progress.Visibility = ViewStates.Visible;
        try
        {
            var posUs = (long)_videoView.CurrentPosition * 1000L;
            var frameName = MediaFileHelper.BuildEditedFileName(Path.ChangeExtension(_fileName, ".jpg"), "frame");

            var saved = await Task.Run(async () =>
            {
                using var retriever = new MediaMetadataRetriever();
                if (!string.IsNullOrWhiteSpace(_contentUri))
                    retriever.SetDataSource(this, AndroidUri.Parse(_contentUri)!);
                else if (!string.IsNullOrWhiteSpace(_localPath))
                    retriever.SetDataSource(_localPath);

                var bmp = retriever.GetFrameAtTime(posUs, Option.ClosestSync);
                if (bmp is null) return false;

                var uri = await _state.LocalMedia.SaveBitmapToMediaStoreAsync(bmp, _directoryName, frameName);
                bmp.Recycle();
                return uri is not null;
            });

            if (saved)
                await _state.RefreshCatalogAsync(includeRemote: false);

            RunOnUiThread(() =>
                Toast.MakeText(this, saved ? $"Einzelbild gespeichert: {frameName}" : "Einzelbild fehlgeschlagen.", ToastLength.Short)?.Show());
        }
        catch (Exception ex)
        {
            RunOnUiThread(() => Toast.MakeText(this, $"Fehler: {ex.Message}", ToastLength.Long)?.Show());
        }
        finally
        {
            RunOnUiThread(() => _progress.Visibility = ViewStates.Gone);
        }
    }

    private async Task TrimAndSaveAsync()
    {
        if (_endMs - _startMs < 500)
        {
            Toast.MakeText(this, "Bitte mindestens 0,5 Sekunden Bereich wählen.", ToastLength.Short)?.Show();
            return;
        }

        _progress.Visibility = ViewStates.Visible;
        var tempOut = Path.Combine(CacheDir!.AbsolutePath, $"trim_{Guid.NewGuid():N}.mp4");
        var outFileName = MediaFileHelper.BuildEditedFileName(Path.ChangeExtension(_fileName, ".mp4"), "trim");

        try
        {
            await Task.Run(() => TrimVideoMp4(tempOut, _startMs * 1000L, _endMs * 1000L));
            await _state.LocalMedia.SaveVideoFileToMediaStoreAsync(tempOut, _directoryName, outFileName);
            await _state.RefreshCatalogAsync(includeRemote: false);

            RunOnUiThread(() =>
            {
                Toast.MakeText(this, $"Video gespeichert: {outFileName}", ToastLength.Long)?.Show();
                Finish();
            });
        }
        catch (Exception ex)
        {
            RunOnUiThread(() => Toast.MakeText(this, $"Videoschnitt fehlgeschlagen: {ex.Message}", ToastLength.Long)?.Show());
        }
        finally
        {
            try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
            RunOnUiThread(() => _progress.Visibility = ViewStates.Gone);
        }
    }

    private void TrimVideoMp4(string outputPath, long startUs, long endUs)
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

            var trackCount = extractor.TrackCount;
            var indexMap = new Dictionary<int, int>();
            var maxBufferSize = 1024 * 1024;

            muxer = new MediaMuxer(outputPath, MuxerOutputType.Mpeg4);

            for (var i = 0; i < trackCount; i++)
            {
                var format = extractor.GetTrackFormat(i);
                var mime = format.GetString(MediaFormat.KeyMime) ?? string.Empty;
                if (mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
                    mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                {
                    extractor.SelectTrack(i);
                    indexMap[i] = muxer.AddTrack(format);

                    if (format.ContainsKey(MediaFormat.KeyMaxInputSize))
                    {
                        var suggested = format.GetInteger(MediaFormat.KeyMaxInputSize);
                        if (suggested > maxBufferSize)
                            maxBufferSize = suggested;
                    }
                }
            }

            if (indexMap.Count == 0)
                throw new InvalidOperationException("Keine unterstützten Video-/Audiotracks gefunden.");

            // Preserve rotation metadata when available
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
            var buffer = ByteBuffer.Allocate(maxBufferSize)!;
            var info = new MediaCodec.BufferInfo();

            muxer.Start();
            while (true)
            {
                info.Offset = 0;
                info.Size = extractor.ReadSampleData(buffer, 0);
                if (info.Size < 0)
                    break;

                var sampleTime = extractor.SampleTime;
                if (sampleTime > endUs)
                    break;

                if (sampleTime >= startUs)
                {
                    var trackIndex = extractor.SampleTrackIndex;
                    if (indexMap.TryGetValue(trackIndex, out var muxTrack))
                    {
                        info.PresentationTimeUs = sampleTime - startUs;
                        info.Flags = extractor.SampleFlags.HasFlag(MediaExtractorSampleFlags.Sync)
                            ? MediaCodecBufferFlags.KeyFrame
                            : MediaCodecBufferFlags.None;
                        muxer.WriteSampleData(muxTrack, buffer, info);
                    }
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
}
