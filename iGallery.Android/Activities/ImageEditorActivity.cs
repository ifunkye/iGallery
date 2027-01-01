using Android.App;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.Activity;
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

    private sealed record EditorSnapshot(
        int BrightnessProgress,
        int ContrastProgress,
        int SaturationProgress,
        int WarmthProgress,
        int VignetteProgress,
        int StraightenProgress,
        FilterPreset Filter,
        Bitmap? BitmapCopy);

    private GalleryAppState _state = null!;
    private string? _contentUri;
    private string? _localPath;
    private string _directoryName = "iGallery";
    private string _fileName = "photo.jpg";

    private Bitmap? _originalBitmap;
    private Bitmap? _workingBitmap;

    private readonly Stack<EditorSnapshot> _undoStack = new();
    private readonly Stack<EditorSnapshot> _redoStack = new();
    private bool _suppressAdjustCallbacks;
    private bool _isDirty;

    private ImageView _imgPreview = null!;
    private CropOverlayView _cropOverlay = null!;
    private ProgressBar _progress = null!;
    private TextView _txtCompareBadge = null!;
    private ImageButton _btnUndo = null!;
    private ImageButton _btnRedo = null!;
    private View _panelCrop = null!;
    private View _panelRotate = null!;
    private View _panelAdjust = null!;
    private View _panelFilters = null!;

    private MaterialButton _btnTabCrop = null!;
    private MaterialButton _btnTabAdjust = null!;
    private MaterialButton _btnTabFilter = null!;
    private MaterialButton _btnTabRotate = null!;

    private SeekBar _seekBrightness = null!;
    private SeekBar _seekContrast = null!;
    private SeekBar _seekSaturation = null!;
    private SeekBar _seekWarmth = null!;
    private SeekBar _seekVignette = null!;
    private SeekBar _seekStraighten = null!;
    private TextView _txtBrightness = null!;
    private TextView _txtContrast = null!;
    private TextView _txtSaturation = null!;
    private TextView _txtWarmth = null!;
    private TextView _txtVignette = null!;
    private TextView _txtStraighten = null!;

    private float _brightness;
    private float _contrast = 1f;
    private float _saturation = 1f;
    private float _warmth;
    private float _vignette;
    private float _straightenDeg;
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
        toolbar.NavigationClick += (_, _) => HandleBack();
        OnBackPressedDispatcher.AddCallback(this, new BackCallback(HandleBack));

        _imgPreview = FindViewById<ImageView>(Resource.Id.imgPreview)!;
        _cropOverlay = FindViewById<CropOverlayView>(Resource.Id.cropOverlay)!;
        _progress = FindViewById<ProgressBar>(Resource.Id.progressEditor)!;
        _txtCompareBadge = FindViewById<TextView>(Resource.Id.txtCompareBadge)!;
        _btnUndo = FindViewById<ImageButton>(Resource.Id.btnUndo)!;
        _btnRedo = FindViewById<ImageButton>(Resource.Id.btnRedo)!;

        _panelCrop = FindViewById<View>(Resource.Id.panelCrop)!;
        _panelRotate = FindViewById<View>(Resource.Id.panelRotate)!;
        _panelAdjust = FindViewById<View>(Resource.Id.panelAdjust)!;
        _panelFilters = FindViewById<View>(Resource.Id.panelFilters)!;

        _btnTabCrop = FindViewById<MaterialButton>(Resource.Id.btnTabCrop)!;
        _btnTabAdjust = FindViewById<MaterialButton>(Resource.Id.btnTabAdjust)!;
        _btnTabFilter = FindViewById<MaterialButton>(Resource.Id.btnTabFilter)!;
        _btnTabRotate = FindViewById<MaterialButton>(Resource.Id.btnTabRotate)!;

        _seekBrightness = FindViewById<SeekBar>(Resource.Id.seekBrightness)!;
        _seekContrast = FindViewById<SeekBar>(Resource.Id.seekContrast)!;
        _seekSaturation = FindViewById<SeekBar>(Resource.Id.seekSaturation)!;
        _seekWarmth = FindViewById<SeekBar>(Resource.Id.seekWarmth)!;
        _seekVignette = FindViewById<SeekBar>(Resource.Id.seekVignette)!;
        _seekStraighten = FindViewById<SeekBar>(Resource.Id.seekStraighten)!;
        _txtBrightness = FindViewById<TextView>(Resource.Id.txtBrightness)!;
        _txtContrast = FindViewById<TextView>(Resource.Id.txtContrast)!;
        _txtSaturation = FindViewById<TextView>(Resource.Id.txtSaturation)!;
        _txtWarmth = FindViewById<TextView>(Resource.Id.txtWarmth)!;
        _txtVignette = FindViewById<TextView>(Resource.Id.txtVignette)!;
        _txtStraighten = FindViewById<TextView>(Resource.Id.txtStraighten)!;

        _btnTabAdjust.Click += (_, _) => SwitchTab(_panelAdjust, false);
        _btnTabFilter.Click += (_, _) => SwitchTab(_panelFilters, false);
        _btnTabCrop.Click += (_, _) => SwitchTab(_panelCrop, true);
        _btnTabRotate.Click += (_, _) => SwitchTab(_panelRotate, false);

        _btnUndo.Click += (_, _) => Undo();
        _btnRedo.Click += (_, _) => Redo();

        var btnCompare = FindViewById<ImageButton>(Resource.Id.btnCompare)!;
        btnCompare.Touch += (_, e) =>
        {
            if (_originalBitmap is null || e.Event is null) return;
            switch (e.Event.ActionMasked)
            {
                case MotionEventActions.Down:
                    _imgPreview.ClearColorFilter();
                    _imgPreview.SetImageBitmap(_originalBitmap);
                    _txtCompareBadge.Visibility = ViewStates.Visible;
                    break;
                case MotionEventActions.Up:
                case MotionEventActions.Cancel:
                    _imgPreview.SetImageBitmap(_workingBitmap);
                    UpdatePreviewColorFilter();
                    _txtCompareBadge.Visibility = ViewStates.Gone;
                    break;
            }
            e.Handled = true;
        };

        FindViewById<MaterialButton>(Resource.Id.btnRatioFree)!.Click += (_, _) => _cropOverlay.SetAspectRatio(0f);
        FindViewById<MaterialButton>(Resource.Id.btnRatioOriginal)!.Click += (_, _) =>
        {
            if (_workingBitmap is not null && _workingBitmap.Height > 0)
                _cropOverlay.SetAspectRatio((float)_workingBitmap.Width / _workingBitmap.Height);
        };
        FindViewById<MaterialButton>(Resource.Id.btnRatio11)!.Click += (_, _) => _cropOverlay.SetAspectRatio(1f);
        FindViewById<MaterialButton>(Resource.Id.btnRatio45)!.Click += (_, _) => _cropOverlay.SetAspectRatio(4f / 5f);
        FindViewById<MaterialButton>(Resource.Id.btnRatio43)!.Click += (_, _) => _cropOverlay.SetAspectRatio(4f / 3f);
        FindViewById<MaterialButton>(Resource.Id.btnRatio32)!.Click += (_, _) => _cropOverlay.SetAspectRatio(3f / 2f);
        FindViewById<MaterialButton>(Resource.Id.btnRatio169)!.Click += (_, _) => _cropOverlay.SetAspectRatio(16f / 9f);
        FindViewById<MaterialButton>(Resource.Id.btnRatio916)!.Click += (_, _) => _cropOverlay.SetAspectRatio(9f / 16f);
        FindViewById<MaterialButton>(Resource.Id.btnApplyCrop)!.Click += (_, _) => ApplyCrop();

        FindViewById<MaterialButton>(Resource.Id.btnRotateLeft)!.Click += (_, _) => { PushUndo(includeBitmap: true); TransformWorking(m => m.PostRotate(-90f)); };
        FindViewById<MaterialButton>(Resource.Id.btnRotateRight)!.Click += (_, _) => { PushUndo(includeBitmap: true); TransformWorking(m => m.PostRotate(90f)); };
        FindViewById<MaterialButton>(Resource.Id.btnFlipH)!.Click += (_, _) => { PushUndo(includeBitmap: true); TransformWorking(m => m.PostScale(-1f, 1f)); };
        FindViewById<MaterialButton>(Resource.Id.btnFlipV)!.Click += (_, _) => { PushUndo(includeBitmap: true); TransformWorking(m => m.PostScale(1f, -1f)); };

        FindViewById<MaterialButton>(Resource.Id.btnAutoEnhance)!.Click += (_, _) =>
        {
            PushUndo(includeBitmap: false);
            _suppressAdjustCallbacks = true;
            _seekBrightness.Progress = 108;
            _seekContrast.Progress = 116;
            _seekSaturation.Progress = 114;
            _seekWarmth.Progress = 104;
            _suppressAdjustCallbacks = false;
            SyncAdjustmentsFromSeekBars();
            _isDirty = true;
        };

        FindViewById<MaterialButton>(Resource.Id.btnReset)!.Click += (_, _) => ResetAll();
        FindViewById<MaterialButton>(Resource.Id.btnSave)!.Click += (_, _) => ShowSaveDialog();

        _seekBrightness.ProgressChanged += (_, e) => { if (!_suppressAdjustCallbacks && e.FromUser) { _isDirty = true; SyncAdjustmentsFromSeekBars(); } };
        _seekContrast.ProgressChanged += (_, e) => { if (!_suppressAdjustCallbacks && e.FromUser) { _isDirty = true; SyncAdjustmentsFromSeekBars(); } };
        _seekSaturation.ProgressChanged += (_, e) => { if (!_suppressAdjustCallbacks && e.FromUser) { _isDirty = true; SyncAdjustmentsFromSeekBars(); } };
        _seekWarmth.ProgressChanged += (_, e) => { if (!_suppressAdjustCallbacks && e.FromUser) { _isDirty = true; SyncAdjustmentsFromSeekBars(); } };
        _seekVignette.ProgressChanged += (_, e) => { if (!_suppressAdjustCallbacks && e.FromUser) { _isDirty = true; SyncAdjustmentsFromSeekBars(); } };
        _seekStraighten.ProgressChanged += (_, e) =>
        {
            if (_suppressAdjustCallbacks || !e.FromUser) return;
            _straightenDeg = e.Progress - 45;
            _txtStraighten.Text = $"Begradigen: {_straightenDeg:0}°";
            _imgPreview.Rotation = _straightenDeg;
            _isDirty = true;
        };

        var filterGroup = FindViewById<ChipGroup>(Resource.Id.filterChipGroup)!;
        filterGroup.CheckedStateChange += (_, _) =>
        {
            if (_suppressAdjustCallbacks) return;
            _activeFilter = filterGroup.CheckedChipId switch
            {
                Resource.Id.chipFilterVivid => FilterPreset.Vivid,
                Resource.Id.chipFilterFilm => FilterPreset.Film,
                Resource.Id.chipFilterMatte => FilterPreset.Matte,
                Resource.Id.chipFilterGold => FilterPreset.Gold,
                Resource.Id.chipFilterBw => FilterPreset.BlackAndWhite,
                Resource.Id.chipFilterSepia => FilterPreset.Sepia,
                Resource.Id.chipFilterCool => FilterPreset.Cool,
                Resource.Id.chipFilterWarm => FilterPreset.Warm,
                Resource.Id.chipFilterDrama => FilterPreset.Drama,
                _ => FilterPreset.None
            };
            _isDirty = true;
            UpdatePreviewColorFilter();
        };

        SwitchTab(_panelCrop, true);
        UpdateUndoRedoButtons();
        _ = LoadSourceBitmapAsync();
    }

    private void SyncAdjustmentsFromSeekBars()
    {
        _brightness = (_seekBrightness.Progress - 100) * 1.2f;
        _contrast = Math.Max(0.2f, _seekContrast.Progress / 100f);
        _saturation = _seekSaturation.Progress / 100f;
        _warmth = (_seekWarmth.Progress - 100) * 0.35f;
        _vignette = _seekVignette.Progress / 100f;

        _txtBrightness.Text = $"Helligkeit: {_seekBrightness.Progress - 100}";
        _txtContrast.Text = $"Kontrast: {_seekContrast.Progress}%";
        _txtSaturation.Text = $"Sättigung: {_seekSaturation.Progress}%";
        _txtWarmth.Text = $"Wärme: {_seekWarmth.Progress - 100}";
        _txtVignette.Text = $"Vignette: {_seekVignette.Progress}%";
        UpdatePreviewColorFilter();
    }

    private void PushUndo(bool includeBitmap)
    {
        var snap = new EditorSnapshot(
            _seekBrightness.Progress,
            _seekContrast.Progress,
            _seekSaturation.Progress,
            _seekWarmth.Progress,
            _seekVignette.Progress,
            _seekStraighten.Progress,
            _activeFilter,
            includeBitmap && _workingBitmap is not null ? _workingBitmap.Copy(Bitmap.Config.Argb8888!, true) : null);
        _undoStack.Push(snap);
        ClearStack(_redoStack);
        UpdateUndoRedoButtons();
    }

    private void Undo()
    {
        if (_undoStack.Count == 0) return;
        var prev = _undoStack.Pop();
        _redoStack.Push(new EditorSnapshot(
            _seekBrightness.Progress, _seekContrast.Progress, _seekSaturation.Progress,
            _seekWarmth.Progress, _seekVignette.Progress, _seekStraighten.Progress, _activeFilter,
            prev.BitmapCopy is not null && _workingBitmap is not null ? _workingBitmap.Copy(Bitmap.Config.Argb8888!, true) : null));
        ApplySnapshot(prev);
        UpdateUndoRedoButtons();
    }

    private void Redo()
    {
        if (_redoStack.Count == 0) return;
        var next = _redoStack.Pop();
        _undoStack.Push(new EditorSnapshot(
            _seekBrightness.Progress, _seekContrast.Progress, _seekSaturation.Progress,
            _seekWarmth.Progress, _seekVignette.Progress, _seekStraighten.Progress, _activeFilter,
            next.BitmapCopy is not null && _workingBitmap is not null ? _workingBitmap.Copy(Bitmap.Config.Argb8888!, true) : null));
        ApplySnapshot(next);
        UpdateUndoRedoButtons();
    }

    private void ApplySnapshot(EditorSnapshot snap)
    {
        if (snap.BitmapCopy is not null)
            SwapWorkingBitmap(snap.BitmapCopy);

        _suppressAdjustCallbacks = true;
        _seekBrightness.Progress = snap.BrightnessProgress;
        _seekContrast.Progress = snap.ContrastProgress;
        _seekSaturation.Progress = snap.SaturationProgress;
        _seekWarmth.Progress = snap.WarmthProgress;
        _seekVignette.Progress = snap.VignetteProgress;
        _seekStraighten.Progress = snap.StraightenProgress;
        _straightenDeg = snap.StraightenProgress - 45;
        _txtStraighten.Text = $"Begradigen: {_straightenDeg:0}°";
        _imgPreview.Rotation = _straightenDeg;
        _activeFilter = snap.Filter;
        _suppressAdjustCallbacks = false;
        SyncAdjustmentsFromSeekBars();
    }

    private void UpdateUndoRedoButtons()
    {
        _btnUndo.Enabled = _undoStack.Count > 0;
        _btnUndo.Alpha = _undoStack.Count > 0 ? 1f : 0.35f;
        _btnRedo.Enabled = _redoStack.Count > 0;
        _btnRedo.Alpha = _redoStack.Count > 0 ? 1f : 0.35f;
    }

    private void SwapWorkingBitmap(Bitmap nextBitmap)
    {
        var old = _workingBitmap;
        _workingBitmap = nextBitmap;
        _imgPreview.SetImageBitmap(_workingBitmap);
        if (old is not null && old != _originalBitmap && !old.IsRecycled)
            old.Recycle();
        _imgPreview.Post(UpdateCropBounds);
    }

    private void HandleBack()
    {
        if (!_isDirty)
        {
            Finish();
            return;
        }

        new MaterialAlertDialogBuilder(this)
            .SetTitle("Änderungen verwerfen?")
            .SetMessage("Du hast ungespeicherte Bearbeitungen. Möchtest du wirklich beenden?")
            .SetPositiveButton("Verwerfen", (_, _) => Finish())
            .SetNegativeButton("Weiter bearbeiten", (_, _) => { })
            .Show();
    }

    private async Task LoadSourceBitmapAsync()
    {
        _progress.Visibility = ViewStates.Visible;
        try
        {
            var bmp = await Task.Run(DecodeSourceBitmap);
            if (IsFinishing || IsDestroyed)
            {
                bmp?.Recycle();
                return;
            }
            if (bmp is null)
            {
                Toast.MakeText(this, "Bild konnte nicht geladen werden.", ToastLength.Long)?.Show();
                Finish();
                return;
            }

            _originalBitmap = bmp;
            var copy = bmp.Copy(Bitmap.Config.Argb8888!, true);
            _workingBitmap = copy ?? bmp;
            _imgPreview.SetImageBitmap(_workingBitmap);
            _cropOverlay.SetAspectRatio(0f);
            _imgPreview.Post(UpdateCropBounds);
        }
        finally
        {
            if (!IsFinishing && !IsDestroyed)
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
        using var m = new Matrix();
        switch (orientation)
        {
            case AndroidExif.OrientationRotate90: m.PostRotate(90); break;
            case AndroidExif.OrientationRotate180: m.PostRotate(180); break;
            case AndroidExif.OrientationRotate270: m.PostRotate(270); break;
            case AndroidExif.OrientationFlipHorizontal: m.PostScale(-1, 1); break;
            case AndroidExif.OrientationFlipVertical: m.PostScale(1, -1); break;
            case AndroidExif.OrientationTranspose: m.PostRotate(90); m.PostScale(-1, 1); break;
            case AndroidExif.OrientationTransverse: m.PostRotate(270); m.PostScale(-1, 1); break;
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

        SetTabHighlight(_btnTabCrop, activePanel == _panelCrop);
        SetTabHighlight(_btnTabAdjust, activePanel == _panelAdjust);
        SetTabHighlight(_btnTabFilter, activePanel == _panelFilters);
        SetTabHighlight(_btnTabRotate, activePanel == _panelRotate);

        _cropOverlay.Visibility = showCrop ? ViewStates.Visible : ViewStates.Gone;
        if (showCrop)
            _imgPreview.Post(UpdateCropBounds);
    }

    private static void SetTabHighlight(MaterialButton btn, bool active)
    {
        btn.SetTextColor(active ? Color.ParseColor("#7C9BFF") : Color.ParseColor("#94A3B8"));
        btn.SetBackgroundResource(active ? Resource.Drawable.bg_tab_active : 0);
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
        PushUndo(includeBitmap: true);
        var norm = _cropOverlay.GetNormalizedCropRect();
        var x = Math.Clamp((int)(norm.Left * _workingBitmap.Width), 0, _workingBitmap.Width - 1);
        var y = Math.Clamp((int)(norm.Top * _workingBitmap.Height), 0, _workingBitmap.Height - 1);
        var w = Math.Clamp((int)(norm.Width() * _workingBitmap.Width), 1, _workingBitmap.Width - x);
        var h = Math.Clamp((int)(norm.Height() * _workingBitmap.Height), 1, _workingBitmap.Height - y);

        var cropped = Bitmap.CreateBitmap(_workingBitmap, x, y, w, h);
        if (cropped is not null)
        {
            _isDirty = true;
            SwapWorkingBitmap(cropped);
            Toast.MakeText(this, "Zugeschnitten.", ToastLength.Short)?.Show();
        }
    }

    private void TransformWorking(Action<Matrix> apply)
    {
        if (_workingBitmap is null) return;
        using var m = new Matrix();
        apply(m);
        var transformed = Bitmap.CreateBitmap(_workingBitmap, 0, 0, _workingBitmap.Width, _workingBitmap.Height, m, true);
        if (transformed is not null)
        {
            _isDirty = true;
            SwapWorkingBitmap(transformed);
        }
    }

    private void ResetAll()
    {
        if (_originalBitmap is null) return;
        PushUndo(includeBitmap: true);
        var copy = _originalBitmap.Copy(Bitmap.Config.Argb8888!, true);
        if (copy is not null)
            SwapWorkingBitmap(copy);

        _suppressAdjustCallbacks = true;
        _seekBrightness.Progress = 100;
        _seekContrast.Progress = 100;
        _seekSaturation.Progress = 100;
        _seekWarmth.Progress = 100;
        _seekVignette.Progress = 0;
        _seekStraighten.Progress = 45;
        _straightenDeg = 0f;
        _txtStraighten.Text = "Begradigen: 0°";
        _imgPreview.Rotation = 0f;
        _activeFilter = FilterPreset.None;
        FindViewById<Chip>(Resource.Id.chipFilterNone)!.Checked = true;
        _suppressAdjustCallbacks = false;

        _cropOverlay.SetAspectRatio(0f);
        SyncAdjustmentsFromSeekBars();
        _isDirty = false;
    }

    private ColorMatrix BuildCombinedColorMatrix()
    {
        var combined = new ColorMatrix();
        var preset = new ColorMatrix();
        switch (_activeFilter)
        {
            case FilterPreset.Vivid:
                preset.SetSaturation(1.45f);
                break;
            case FilterPreset.Film:
                preset.SetSaturation(0.88f);
                preset.PostConcat(new ColorMatrix([
                    1.08f, 0f, 0f, 0f, 8f,
                    0f, 1.04f, 0f, 0f, 6f,
                    0f, 0f, 0.92f, 0f, 10f,
                    0f, 0f, 0f, 1f, 0f
                ]));
                break;
            case FilterPreset.Matte:
                preset.SetSaturation(0.85f);
                preset.PostConcat(new ColorMatrix([
                    0.92f, 0f, 0f, 0f, 18f,
                    0f, 0.92f, 0f, 0f, 18f,
                    0f, 0f, 0.95f, 0f, 22f,
                    0f, 0f, 0f, 1f, 0f
                ]));
                break;
            case FilterPreset.Gold:
                preset.SetSaturation(1.18f);
                preset.PostConcat(new ColorMatrix([
                    1.18f, 0f, 0f, 0f, 12f,
                    0f, 1.05f, 0f, 0f, 5f,
                    0f, 0f, 0.78f, 0f, -10f,
                    0f, 0f, 0f, 1f, 0f
                ]));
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

        var sat = new ColorMatrix();
        sat.SetSaturation(_saturation);
        combined.PostConcat(sat);

        var t = (1f - _contrast) * 128f + _brightness;
        var cb = new ColorMatrix([
            _contrast, 0f, 0f, 0f, t + _warmth,
            0f, _contrast, 0f, 0f, t + _warmth * 0.2f,
            0f, 0f, _contrast, 0f, t - _warmth,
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
            .SetPositiveButton("Als Kopie speichern", (_, _) => _ = SaveAsync(overwrite: false))
            .SetNegativeButton("Abbrechen", (_, _) => { });

        if (!string.IsNullOrWhiteSpace(_contentUri))
            builder.SetNeutralButton("Überschreiben", (_, _) => _ = SaveAsync(overwrite: true));

        builder.Show();
    }

    private async Task SaveAsync(bool overwrite)
    {
        if (_workingBitmap is null) return;
        _progress.Visibility = ViewStates.Visible;
        try
        {
            var colorMatrix = BuildCombinedColorMatrix();
            var straighten = _straightenDeg;
            var vignette = _vignette;

            var rendered = await Task.Run(() =>
            {
                var source = _workingBitmap;
                var tempRotated = false;
                if (Math.Abs(straighten) > 0.2f)
                {
                    using var rm = new Matrix();
                    rm.PostRotate(straighten);
                    var r = Bitmap.CreateBitmap(source, 0, 0, source.Width, source.Height, rm, true);
                    if (r is not null && r != source)
                    {
                        source = r;
                        tempRotated = true;
                    }
                }

                var output = Bitmap.CreateBitmap(source.Width, source.Height, Bitmap.Config.Argb8888!)!;
                using (var canvas = new Canvas(output))
                using (var paint = new Paint { AntiAlias = true, FilterBitmap = true })
                {
                    paint.SetColorFilter(new ColorMatrixColorFilter(colorMatrix));
                    canvas.DrawBitmap(source, 0f, 0f, paint);

                    if (vignette > 0.01f)
                    {
                        var cx = output.Width / 2f;
                        var cy = output.Height / 2f;
                        var radius = MathF.Sqrt(cx * cx + cy * cy);
                        using var vPaint = new Paint();
                        using var grad = new RadialGradient(
                            cx, cy, radius,
                            new int[] { Color.Transparent.ToArgb(), Color.Argb((int)(vignette * 190), 0, 0, 0).ToArgb() },
                            [0.45f, 1f],
                            Shader.TileMode.Clamp!);
                        vPaint.SetShader(grad);
                        canvas.DrawRect(0, 0, output.Width, output.Height, vPaint);
                    }
                }

                if (tempRotated) source.Recycle();
                return output;
            });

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
                if (IsFinishing || IsDestroyed) return;
                _isDirty = false;
                Toast.MakeText(this, savedUri is not null ? $"Gespeichert als {targetName}" : "Speichern fehlgeschlagen.", ToastLength.Short)?.Show();
                if (savedUri is not null) Finish();
            });
        }
        catch (Exception ex)
        {
            RunOnUiThread(() =>
            {
                if (!IsFinishing && !IsDestroyed)
                    Toast.MakeText(this, $"Fehler: {ex.Message}", ToastLength.Long)?.Show();
            });
        }
        finally
        {
            RunOnUiThread(() =>
            {
                if (!IsFinishing && !IsDestroyed)
                    _progress.Visibility = ViewStates.Gone;
            });
        }
    }

    private static void ClearStack(Stack<EditorSnapshot> stack)
    {
        while (stack.Count > 0)
        {
            var s = stack.Pop();
            if (s.BitmapCopy is not null && !s.BitmapCopy.IsRecycled)
                s.BitmapCopy.Recycle();
        }
    }

    protected override void OnDestroy()
    {
        _imgPreview.SetImageDrawable(null);
        ClearStack(_undoStack);
        ClearStack(_redoStack);
        if (_workingBitmap is not null && !_workingBitmap.IsRecycled && _workingBitmap != _originalBitmap)
            _workingBitmap.Recycle();
        if (_originalBitmap is not null && !_originalBitmap.IsRecycled)
            _originalBitmap.Recycle();
        base.OnDestroy();
    }

    private sealed class BackCallback(Action onBack) : OnBackPressedCallback(true)
    {
        public override void HandleOnBackPressed() => onBack();
    }

    private enum FilterPreset
    {
        None,
        Vivid,
        Film,
        Matte,
        Gold,
        BlackAndWhite,
        Sepia,
        Cool,
        Warm,
        Drama
    }
}
