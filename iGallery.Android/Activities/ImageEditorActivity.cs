using Android.App;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.AppCompat.App;
using Google.Android.Material.AppBar;
using Google.Android.Material.Button;
using Google.Android.Material.Chip;
using Google.Android.Material.Dialog;
using iGallery.Android.Services;
using iGallery.Android.Views;
using iGallery.Core.Services;
using AndroidExif = AndroidX.ExifInterface.Media.ExifInterface;
using AndroidUri = Android.Net.Uri;

namespace iGallery.Android.Activities;

[Activity(Label = "@string/image_editor_title", Theme = "@style/Theme.iGallery")]
public sealed class ImageEditorActivity : AppCompatActivity
{
    public const string ExtraContentUri = "content_uri";
    public const string ExtraLocalPath = "local_path";
    public const string ExtraDirectoryName = "directory_name";
    public const string ExtraFileName = "file_name";

    private GalleryAppState _state = null!;
    private string? _contentUri;
    private string? _localPath;
    private string _directoryName = "iGallery";
    private string _fileName = "photo.jpg";

    private Bitmap? _originalBitmap;
    private Bitmap? _workingBitmap;

    private ImageView _imgPreview = null!;
    private CropOverlayView _cropOverlay = null!;
    private ProgressBar _progress = null!;
    private View _panelCrop = null!;
    private View _panelRotate = null!;
    private View _panelAdjust = null!;
    private View _panelFilters = null!;

    private SeekBar _seekBrightness = null!;
    private SeekBar _seekContrast = null!;
    private SeekBar _seekSaturation = null!;
    private TextView _txtBrightness = null!;
    private TextView _txtContrast = null!;
    private TextView _txtSaturation = null!;

    private float _brightness;
    private float _contrast = 1f;
    private float _saturation = 1f;
    private FilterPreset _activeFilter = FilterPreset.None;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(Resource.Layout.activity_image_editor);
        UiHelpers.ApplyRootSystemBarInsets(this);

        _state = GalleryAppState.Get(this);
        _contentUri = Intent?.GetStringExtra(ExtraContentUri);
        _localPath = Intent?.GetStringExtra(ExtraLocalPath);
        _directoryName = Intent?.GetStringExtra(ExtraDirectoryName) ?? "iGallery";
        _fileName = Intent?.GetStringExtra(ExtraFileName) ?? "photo.jpg";

        var toolbar = FindViewById<MaterialToolbar>(Resource.Id.toolbar)!;
        toolbar.NavigationClick += (_, _) => Finish();

        _imgPreview = FindViewById<ImageView>(Resource.Id.imgPreview)!;
        _cropOverlay = FindViewById<CropOverlayView>(Resource.Id.cropOverlay)!;
        _progress = FindViewById<ProgressBar>(Resource.Id.progressEditor)!;
        _panelCrop = FindViewById<View>(Resource.Id.panelCrop)!;
        _panelRotate = FindViewById<View>(Resource.Id.panelRotate)!;
        _panelAdjust = FindViewById<View>(Resource.Id.panelAdjust)!;
        _panelFilters = FindViewById<View>(Resource.Id.panelFilters)!;

        _seekBrightness = FindViewById<SeekBar>(Resource.Id.seekBrightness)!;
        _seekContrast = FindViewById<SeekBar>(Resource.Id.seekContrast)!;
        _seekSaturation = FindViewById<SeekBar>(Resource.Id.seekSaturation)!;
        _txtBrightness = FindViewById<TextView>(Resource.Id.txtBrightness)!;
        _txtContrast = FindViewById<TextView>(Resource.Id.txtContrast)!;
        _txtSaturation = FindViewById<TextView>(Resource.Id.txtSaturation)!;

        FindViewById<MaterialButton>(Resource.Id.btnTabAdjust)!.Click += (_, _) => SwitchTab(_panelAdjust, false);
        FindViewById<MaterialButton>(Resource.Id.btnTabFilter)!.Click += (_, _) => SwitchTab(_panelFilters, false);
        FindViewById<MaterialButton>(Resource.Id.btnTabCrop)!.Click += (_, _) => SwitchTab(_panelCrop, true);
        FindViewById<MaterialButton>(Resource.Id.btnTabRotate)!.Click += (_, _) => SwitchTab(_panelRotate, false);

        FindViewById<MaterialButton>(Resource.Id.btnRatioFree)!.Click += (_, _) => _cropOverlay.SetAspectRatio(0f);
        FindViewById<MaterialButton>(Resource.Id.btnRatio11)!.Click += (_, _) => _cropOverlay.SetAspectRatio(1f);
        FindViewById<MaterialButton>(Resource.Id.btnRatio43)!.Click += (_, _) => _cropOverlay.SetAspectRatio(4f / 3f);
        FindViewById<MaterialButton>(Resource.Id.btnRatio169)!.Click += (_, _) => _cropOverlay.SetAspectRatio(16f / 9f);
        FindViewById<MaterialButton>(Resource.Id.btnRatio32)!.Click += (_, _) => _cropOverlay.SetAspectRatio(3f / 2f);
        FindViewById<MaterialButton>(Resource.Id.btnApplyCrop)!.Click += (_, _) => ApplyCrop();

        FindViewById<MaterialButton>(Resource.Id.btnRotateLeft)!.Click += (_, _) => TransformWorking(m => m.PostRotate(-90f));
        FindViewById<MaterialButton>(Resource.Id.btnRotateRight)!.Click += (_, _) => TransformWorking(m => m.PostRotate(90f));
        FindViewById<MaterialButton>(Resource.Id.btnFlipH)!.Click += (_, _) => TransformWorking(m => m.PostScale(-1f, 1f));
        FindViewById<MaterialButton>(Resource.Id.btnFlipV)!.Click += (_, _) => TransformWorking(m => m.PostScale(1f, -1f));

        FindViewById<MaterialButton>(Resource.Id.btnReset)!.Click += (_, _) => ResetAll();
        FindViewById<MaterialButton>(Resource.Id.btnSave)!.Click += (_, _) => ShowSaveDialog();

        _seekBrightness.ProgressChanged += (_, _) =>
        {
            _brightness = (_seekBrightness.Progress - 100) * 1.2f;
            _txtBrightness.Text = $"Helligkeit: {_seekBrightness.Progress - 100}";
            UpdatePreviewColorFilter();
        };
        _seekContrast.ProgressChanged += (_, _) =>
        {
            _contrast = Math.Max(0.2f, _seekContrast.Progress / 100f);
            _txtContrast.Text = $"Kontrast: {_seekContrast.Progress}%";
            UpdatePreviewColorFilter();
        };
        _seekSaturation.ProgressChanged += (_, _) =>
        {
            _saturation = _seekSaturation.Progress / 100f;
            _txtSaturation.Text = $"Sättigung: {_seekSaturation.Progress}%";
            UpdatePreviewColorFilter();
        };

        var filterGroup = FindViewById<ChipGroup>(Resource.Id.filterChipGroup)!;
        filterGroup.CheckedStateChange += (_, _) =>
        {
            _activeFilter = filterGroup.CheckedChipId switch
            {
                Resource.Id.chipFilterVivid => FilterPreset.Vivid,
                Resource.Id.chipFilterBw => FilterPreset.BlackAndWhite,
                Resource.Id.chipFilterSepia => FilterPreset.Sepia,
                Resource.Id.chipFilterCool => FilterPreset.Cool,
                Resource.Id.chipFilterWarm => FilterPreset.Warm,
                Resource.Id.chipFilterDrama => FilterPreset.Drama,
                _ => FilterPreset.None
            };
            UpdatePreviewColorFilter();
        };

        SwitchTab(_panelCrop, true);
        _ = LoadSourceBitmapAsync();
    }

    private async Task LoadSourceBitmapAsync()
    {
        _progress.Visibility = ViewStates.Visible;
        try
        {
            var bmp = await Task.Run(DecodeSourceBitmap);
            if (bmp is null)
            {
                Toast.MakeText(this, "Bild konnte nicht geladen werden.", ToastLength.Long)?.Show();
                Finish();
                return;
            }

            _originalBitmap = bmp;
            _workingBitmap = bmp.Copy(Bitmap.Config.Argb8888!, true);
            _imgPreview.SetImageBitmap(_workingBitmap);
            _cropOverlay.SetAspectRatio(0f);
            _imgPreview.Post(UpdateCropBounds);
        }
        finally
        {
            _progress.Visibility = ViewStates.Gone;
        }
    }

    private Bitmap? DecodeSourceBitmap()
    {
        const int maxDim = 2048;
        BitmapFactory.Options bounds = new() { InJustDecodeBounds = true };

        if (!string.IsNullOrWhiteSpace(_contentUri))
        {
            var uri = AndroidUri.Parse(_contentUri)!;
            using (var s = ContentResolver!.OpenInputStream(uri))
                if (s is not null) BitmapFactory.DecodeStream(s, null, bounds);

            var sample = CalcSample(bounds.OutWidth, bounds.OutHeight, maxDim);
            using var s2 = ContentResolver!.OpenInputStream(uri);
            var bmp = s2 is null ? null : BitmapFactory.DecodeStream(s2, null, new BitmapFactory.Options { InSampleSize = sample });
            if (bmp is null) return null;

            try
            {
                using var s3 = ContentResolver!.OpenInputStream(uri);
                if (s3 is not null)
                {
                    var exif = new AndroidExif(s3);
                    return RotateByExif(bmp, exif.GetAttributeInt(AndroidExif.TagOrientation, AndroidExif.OrientationNormal));
                }
            }
            catch { }
            return bmp;
        }

        if (!string.IsNullOrWhiteSpace(_localPath) && File.Exists(_localPath))
        {
            BitmapFactory.DecodeFile(_localPath, bounds);
            var sample = CalcSample(bounds.OutWidth, bounds.OutHeight, maxDim);
            var bmp = BitmapFactory.DecodeFile(_localPath, new BitmapFactory.Options { InSampleSize = sample });
            if (bmp is null) return null;
            try
            {
                var exif = new AndroidExif(_localPath);
                return RotateByExif(bmp, exif.GetAttributeInt(AndroidExif.TagOrientation, AndroidExif.OrientationNormal));
            }
            catch { }
            return bmp;
        }

        return null;
    }

    private static Bitmap RotateByExif(Bitmap src, int orientation)
    {
        var m = new Matrix();
        switch (orientation)
        {
            case AndroidExif.OrientationRotate90: m.PostRotate(90); break;
            case AndroidExif.OrientationRotate180: m.PostRotate(180); break;
            case AndroidExif.OrientationRotate270: m.PostRotate(270); break;
            case AndroidExif.OrientationFlipHorizontal: m.PostScale(-1, 1); break;
            case AndroidExif.OrientationFlipVertical: m.PostScale(1, -1); break;
            default: return src;
        }
        var res = Bitmap.CreateBitmap(src, 0, 0, src.Width, src.Height, m, true);
        if (res is not null && res != src) src.Recycle();
        return res ?? src;
    }

    private static int CalcSample(int w, int h, int maxDim)
    {
        var s = 1;
        while (Math.Max(w, h) / s > maxDim) s *= 2;
        return s;
    }

    private void SwitchTab(View activePanel, bool showCrop)
    {
        _panelCrop.Visibility = activePanel == _panelCrop ? ViewStates.Visible : ViewStates.Gone;
        _panelRotate.Visibility = activePanel == _panelRotate ? ViewStates.Visible : ViewStates.Gone;
        _panelAdjust.Visibility = activePanel == _panelAdjust ? ViewStates.Visible : ViewStates.Gone;
        _panelFilters.Visibility = activePanel == _panelFilters ? ViewStates.Visible : ViewStates.Gone;

        _cropOverlay.Visibility = showCrop ? ViewStates.Visible : ViewStates.Gone;
        if (showCrop)
            _imgPreview.Post(UpdateCropBounds);
    }

    private void UpdateCropBounds()
    {
        if (_workingBitmap is null || _imgPreview.Width <= 0 || _imgPreview.Height <= 0)
            return;

        var viewW = (float)_imgPreview.Width;
        var viewH = (float)_imgPreview.Height;
        var imgRatio = (float)_workingBitmap.Width / _workingBitmap.Height;
        var viewRatio = viewW / viewH;

        float drawW, drawH;
        if (imgRatio > viewRatio)
        {
            drawW = viewW;
            drawH = viewW / imgRatio;
        }
        else
        {
            drawH = viewH;
            drawW = viewH * imgRatio;
        }

        var left = (viewW - drawW) / 2f;
        var top = (viewH - drawH) / 2f;
        _cropOverlay.SetImageBounds(new RectF(left, top, left + drawW, top + drawH));
    }

    private void ApplyCrop()
    {
        if (_workingBitmap is null) return;
        var norm = _cropOverlay.GetNormalizedCropRect();
        var x = Math.Clamp((int)(norm.Left * _workingBitmap.Width), 0, _workingBitmap.Width - 1);
        var y = Math.Clamp((int)(norm.Top * _workingBitmap.Height), 0, _workingBitmap.Height - 1);
        var w = Math.Clamp((int)(norm.Width() * _workingBitmap.Width), 1, _workingBitmap.Width - x);
        var h = Math.Clamp((int)(norm.Height() * _workingBitmap.Height), 1, _workingBitmap.Height - y);

        var cropped = Bitmap.CreateBitmap(_workingBitmap, x, y, w, h);
        if (cropped is not null)
        {
            if (_workingBitmap != _originalBitmap)
                _workingBitmap.Recycle();
            _workingBitmap = cropped;
            _imgPreview.SetImageBitmap(_workingBitmap);
            _imgPreview.Post(UpdateCropBounds);
            Toast.MakeText(this, "Zugeschnitten.", ToastLength.Short)?.Show();
        }
    }

    private void TransformWorking(Action<Matrix> apply)
    {
        if (_workingBitmap is null) return;
        var m = new Matrix();
        apply(m);
        var transformed = Bitmap.CreateBitmap(_workingBitmap, 0, 0, _workingBitmap.Width, _workingBitmap.Height, m, true);
        if (transformed is not null)
        {
            if (_workingBitmap != _originalBitmap)
                _workingBitmap.Recycle();
            _workingBitmap = transformed;
            _imgPreview.SetImageBitmap(_workingBitmap);
            _imgPreview.Post(UpdateCropBounds);
        }
    }

    private void ResetAll()
    {
        if (_originalBitmap is null) return;
        if (_workingBitmap is not null && _workingBitmap != _originalBitmap)
            _workingBitmap.Recycle();
        _workingBitmap = _originalBitmap.Copy(Bitmap.Config.Argb8888!, true);
        _imgPreview.SetImageBitmap(_workingBitmap);

        _seekBrightness.Progress = 100;
        _seekContrast.Progress = 100;
        _seekSaturation.Progress = 100;
        _activeFilter = FilterPreset.None;
        FindViewById<Chip>(Resource.Id.chipFilterNone)!.Checked = true;
        UpdatePreviewColorFilter();
        _imgPreview.Post(UpdateCropBounds);
    }

    private ColorMatrix BuildCombinedColorMatrix()
    {
        var combined = new ColorMatrix();

        // Preset filter matrix
        var preset = new ColorMatrix();
        switch (_activeFilter)
        {
            case FilterPreset.Vivid:
                preset.SetSaturation(1.45f);
                break;
            case FilterPreset.BlackAndWhite:
                preset.SetSaturation(0f);
                break;
            case FilterPreset.Sepia:
                preset.SetSaturation(0f);
                preset.PostConcat(new ColorMatrix([
                    1.0f, 0f, 0f, 0f, 35f,
                    0f, 0.9f, 0f, 0f, 18f,
                    0f, 0f, 0.7f, 0f, -15f,
                    0f, 0f, 0f, 1f, 0f
                ]));
                break;
            case FilterPreset.Cool:
                preset.Set([
                    0.95f, 0f, 0f, 0f, 0f,
                    0f, 1.0f, 0f, 0f, 6f,
                    0f, 0f, 1.15f, 0f, 18f,
                    0f, 0f, 0f, 1f, 0f
                ]);
                break;
            case FilterPreset.Warm:
                preset.Set([
                    1.12f, 0f, 0f, 0f, 14f,
                    0f, 1.02f, 0f, 0f, 4f,
                    0f, 0f, 0.88f, 0f, 0f,
                    0f, 0f, 0f, 1f, 0f
                ]);
                break;
            case FilterPreset.Drama:
                preset.SetSaturation(0.75f);
                preset.PostConcat(new ColorMatrix([
                    1.35f, 0f, 0f, 0f, -35f,
                    0f, 1.35f, 0f, 0f, -35f,
                    0f, 0f, 1.35f, 0f, -35f,
                    0f, 0f, 0f, 1f, 0f
                ]));
                break;
        }
        combined.PostConcat(preset);

        // Saturation
        var sat = new ColorMatrix();
        sat.SetSaturation(_saturation);
        combined.PostConcat(sat);

        // Contrast & Brightness
        var t = (1f - _contrast) * 128f + _brightness;
        var cb = new ColorMatrix([
            _contrast, 0f, 0f, 0f, t,
            0f, _contrast, 0f, 0f, t,
            0f, 0f, _contrast, 0f, t,
            0f, 0f, 0f, 1f, 0f
        ]);
        combined.PostConcat(cb);

        return combined;
    }

    private void UpdatePreviewColorFilter()
    {
        var matrix = BuildCombinedColorMatrix();
        _imgPreview.SetColorFilter(new ColorMatrixColorFilter(matrix));
    }

    private void ShowSaveDialog()
    {
        var builder = new MaterialAlertDialogBuilder(this)
            .SetTitle("Bild speichern")
            .SetMessage("Möchtest du eine bearbeitete Kopie erstellen oder das Original überschreiben?")
            .SetPositiveButton("Als Kopie speichern", (s, e) => _ = SaveAsync(overwrite: false))
            .SetNegativeButton("Abbrechen", (s, e) => { });

        if (!string.IsNullOrWhiteSpace(_contentUri))
            builder.SetNeutralButton("Überschreiben", (s, e) => _ = SaveAsync(overwrite: true));

        builder.Show();
    }

    private async Task SaveAsync(bool overwrite)
    {
        if (_workingBitmap is null) return;
        _progress.Visibility = ViewStates.Visible;
        try
        {
            var rendered = Bitmap.CreateBitmap(_workingBitmap.Width, _workingBitmap.Height, Bitmap.Config.Argb8888!)!;
            using (var canvas = new Canvas(rendered))
            using (var paint = new Paint())
            {
                paint.SetColorFilter(new ColorMatrixColorFilter(BuildCombinedColorMatrix()));
                canvas.DrawBitmap(_workingBitmap, 0f, 0f, paint);
            }

            var targetName = overwrite
                ? _fileName
                : MediaFileHelper.BuildEditedFileName(_fileName, "edit");

            var savedUri = await _state.LocalMedia.SaveBitmapToMediaStoreAsync(
                rendered,
                _directoryName,
                targetName,
                overwrite ? _contentUri : null);

            rendered.Recycle();
            await _state.RefreshCatalogAsync(includeRemote: false);

            RunOnUiThread(() =>
            {
                Toast.MakeText(this, savedUri is not null ? $"Gespeichert als {targetName}" : "Speichern fehlgeschlagen.", ToastLength.Short)?.Show();
                Finish();
            });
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

    protected override void OnDestroy()
    {
        base.OnDestroy();
        if (_workingBitmap is not null && !_workingBitmap.IsRecycled && _workingBitmap != _originalBitmap)
            _workingBitmap.Recycle();
        if (_originalBitmap is not null && !_originalBitmap.IsRecycled)
            _originalBitmap.Recycle();
    }

    private enum FilterPreset
    {
        None,
        Vivid,
        BlackAndWhite,
        Sepia,
        Cool,
        Warm,
        Drama
    }
}
