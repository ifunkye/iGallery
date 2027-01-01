using Android.App;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using Google.Android.Material.BottomSheet;
using Google.Android.Material.Button;
using Google.Android.Material.Chip;
using iGallery.Android.Activities;
using iGallery.Android.Services;
using iGallery.Core.Models;
using AndroidExif = AndroidX.ExifInterface.Media.ExifInterface;

namespace iGallery.Android.Services;

public static class MediaInfoSheetHelper
{
    public static void Show(Activity activity, GalleryAppState state, MediaItem item)
    {
        var dialog = new BottomSheetDialog(activity);
        var view = activity.LayoutInflater.Inflate(Resource.Layout.sheet_media_info, null)!;
        dialog.SetContentView(view);

        var imgThumb = view.FindViewById<ImageView>(Resource.Id.imgInfoThumb)!;
        var txtFileName = view.FindViewById<TextView>(Resource.Id.txtInfoFileName)!;
        var txtTypeBadge = view.FindViewById<TextView>(Resource.Id.txtInfoTypeBadge)!;
        var txtLocationBadge = view.FindViewById<TextView>(Resource.Id.txtInfoLocationBadge)!;
        var viewColorDot = view.FindViewById<View>(Resource.Id.viewInfoColorDot)!;
        var btnClose = view.FindViewById<ImageButton>(Resource.Id.btnInfoClose)!;

        var progressAi = view.FindViewById<ProgressBar>(Resource.Id.progressInfoAi)!;
        var btnAnalyze = view.FindViewById<MaterialButton>(Resource.Id.btnInfoAnalyze)!;
        var txtAiEmpty = view.FindViewById<TextView>(Resource.Id.txtInfoAiEmpty)!;
        var chipGroupTags = view.FindViewById<ChipGroup>(Resource.Id.chipGroupInfoTags)!;
        var txtAiHint = view.FindViewById<TextView>(Resource.Id.txtInfoAiHint)!;

        var detailsContainer = view.FindViewById<LinearLayout>(Resource.Id.containerInfoDetails)!;
        var cardExif = view.FindViewById<LinearLayout>(Resource.Id.cardInfoExif)!;
        var txtCameraModel = view.FindViewById<TextView>(Resource.Id.txtInfoCameraModel)!;
        var exifMetricsContainer = view.FindViewById<LinearLayout>(Resource.Id.containerInfoExifMetrics)!;
        var txtGps = view.FindViewById<TextView>(Resource.Id.txtInfoGps)!;

        btnClose.Click += (_, _) => dialog.Dismiss();

        txtFileName.Text = item.FileName;
        txtTypeBadge.Text = item.IsVideo ? "VIDEO" : "FOTO";
        txtTypeBadge.SetTextColor(Color.ParseColor(item.IsVideo ? "#F6AD55" : "#7C9BFF"));

        (string locText, string locColor) = item.LocationState switch
        {
            MediaLocationState.BothLocalAndRemote => ("Lokal + Server", "#4FD1C5"),
            MediaLocationState.RemoteOnly => ("Nur Server", "#60A5FA"),
            _ => ("Nur Lokal", "#CBD5E1")
        };
        txtLocationBadge.Text = locText;
        txtLocationBadge.SetTextColor(Color.ParseColor(locColor));

        // Thumbnail
        var memThumb = state.Thumbnails.TryGetMemoryCachedThumbnail(item, 240);
        if (memThumb is not null)
        {
            imgThumb.SetImageBitmap(memThumb);
        }
        else
        {
            _ = Task.Run(async () =>
            {
                var bmp = await state.Thumbnails.LoadThumbnailAsync(item, 240).ConfigureAwait(false);
                if (bmp is not null && !activity.IsFinishing)
                {
                    activity.RunOnUiThread(() =>
                    {
                        if (dialog.IsShowing)
                            imgThumb.SetImageBitmap(bmp);
                    });
                }
            });
        }

        // File & media detail rows
        AddDetailRow(activity, detailsContainer, "Datum", UiHelpers.FormatDateTime(item.DateTakenUtc));
        if (item.SizeBytes > 0)
            AddDetailRow(activity, detailsContainer, "Dateigröße", item.FormattedSize);
        if (item.Width > 0 && item.Height > 0)
        {
            var mp = (item.Width * (double)item.Height) / 1_000_000.0;
            var resText = mp >= 0.5
                ? $"{item.Width} × {item.Height} px ({mp:0.1} MP)"
                : $"{item.Width} × {item.Height} px";
            AddDetailRow(activity, detailsContainer, "Auflösung", resText);
        }
        if (item.IsVideo && item.DurationMs > 0)
            AddDetailRow(activity, detailsContainer, "Dauer", item.FormattedDuration);
        if (!string.IsNullOrWhiteSpace(item.MimeType))
            AddDetailRow(activity, detailsContainer, "Format", item.MimeType);
        AddDetailRow(activity, detailsContainer, "Verzeichnis", string.IsNullOrWhiteSpace(item.DirectoryName) ? "—" : item.DirectoryName);
        if (!string.IsNullOrWhiteSpace(item.LocalPath))
            AddDetailRow(activity, detailsContainer, "Lokaler Pfad", item.LocalPath, monospace: true);
        if (!string.IsNullOrWhiteSpace(item.RemotePath))
            AddDetailRow(activity, detailsContainer, "Server-Pfad", item.RemotePath, monospace: true, isLast: true);

        // AI Tag binding helper
        void BindAnalysis(MediaAiAnalysis? analysis)
        {
            chipGroupTags.RemoveAllViews();
            if (analysis is null)
            {
                txtAiEmpty.Text = state.Settings.AiAnalysisEnabled
                    ? "Noch nicht analysiert. Tippe auf „Analysieren“, um lokale KI-Tags zu erkennen."
                    : "Lokale KI-Analyse ist in den Einstellungen deaktiviert.";
                txtAiEmpty.Visibility = ViewStates.Visible;
                chipGroupTags.Visibility = ViewStates.Gone;
                txtAiHint.Visibility = ViewStates.Gone;
                btnAnalyze.Text = "Analysieren";
                btnAnalyze.Enabled = state.Settings.AiAnalysisEnabled;
                viewColorDot.Visibility = ViewStates.Gone;
                return;
            }

            btnAnalyze.Text = "Neu";
            btnAnalyze.Enabled = state.Settings.AiAnalysisEnabled;

            if (!string.IsNullOrWhiteSpace(analysis.DominantColorHex))
            {
                try
                {
                    var dot = new GradientDrawable();
                    dot.SetShape(ShapeType.Oval);
                    dot.SetColor(Color.ParseColor(analysis.DominantColorHex));
                    dot.SetStroke(UiHelpers.Dp(activity, 1), Color.ParseColor("#475569"));
                    viewColorDot.Background = dot;
                    viewColorDot.Visibility = ViewStates.Visible;
                }
                catch
                {
                    viewColorDot.Visibility = ViewStates.Gone;
                }
            }

            if (analysis.Tags.Count == 0)
            {
                txtAiEmpty.Text = "Keine eindeutigen Motive oberhalb der eingestellten Konfidenz erkannt.";
                txtAiEmpty.Visibility = ViewStates.Visible;
                chipGroupTags.Visibility = ViewStates.Gone;
                txtAiHint.Visibility = ViewStates.Gone;
                return;
            }

            txtAiEmpty.Visibility = ViewStates.Gone;
            chipGroupTags.Visibility = ViewStates.Visible;
            txtAiHint.Visibility = ViewStates.Visible;

            var addedLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var tag in analysis.Tags)
            {
                if (addedLabels.Add(tag.Label))
                {
                    var pct = (int)Math.Round(tag.Confidence * 100f);
                    var chip = CreateTagChip(activity, $"{tag.Label} · {pct}%", primary: true, () =>
                    {
                        dialog.Dismiss();
                        OpenSearch(activity, tag.Label);
                    });
                    chipGroupTags.AddView(chip);
                }
            }

            foreach (var tag in analysis.Tags)
            {
                if (!string.IsNullOrWhiteSpace(tag.Category) &&
                    !tag.Category.Equals("Objekt", StringComparison.OrdinalIgnoreCase) &&
                    !tag.Category.Equals("Sonstiges", StringComparison.OrdinalIgnoreCase) &&
                    addedLabels.Add(tag.Category))
                {
                    var chip = CreateTagChip(activity, tag.Category, primary: false, () =>
                    {
                        dialog.Dismiss();
                        OpenSearch(activity, tag.Category);
                    });
                    chipGroupTags.AddView(chip);
                }
            }
        }

        BindAnalysis(state.AiAnalyzer.GetAnalysis(item.Key));

        btnAnalyze.Click += async (_, _) =>
        {
            btnAnalyze.Enabled = false;
            progressAi.Visibility = ViewStates.Visible;
            try
            {
                var result = await state.AiAnalyzer.AnalyzeSingleAsync(item, forceReanalyze: true);
                if (!activity.IsFinishing && !activity.IsDestroyed && dialog.IsShowing)
                    BindAnalysis(result);
            }
            catch (Exception ex)
            {
                if (!activity.IsFinishing && !activity.IsDestroyed)
                    Toast.MakeText(activity, $"KI-Analyse fehlgeschlagen: {ex.Message}", ToastLength.Short)?.Show();
                if (!activity.IsFinishing && !activity.IsDestroyed && dialog.IsShowing)
                    btnAnalyze.Enabled = true;
            }
            finally
            {
                if (!activity.IsFinishing && !activity.IsDestroyed && dialog.IsShowing)
                    progressAi.Visibility = ViewStates.Gone;
            }
        };

        // Load EXIF asynchronously for local images (with MediaStore.SetRequireOriginal for GPS on Android 10+).
        if (item.IsImage && item.HasLocalCopy)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    Stream? exifStream = null;
                    if (!string.IsNullOrWhiteSpace(item.ContentUri) &&
                        global::Android.OS.Build.VERSION.SdkInt >= global::Android.OS.BuildVersionCodes.Q)
                    {
                        try
                        {
                            var origUri = global::Android.Provider.MediaStore.SetRequireOriginal(global::Android.Net.Uri.Parse(item.ContentUri)!);
                            exifStream = activity.ContentResolver?.OpenInputStream(origUri);
                        }
                        catch { }
                    }
                    exifStream ??= state.LocalMedia.OpenReadStream(item);
                    using var stream = exifStream;
                    var exif = new AndroidExif(stream);
                    var make = exif.GetAttribute(AndroidExif.TagMake)?.Trim();
                    var model = exif.GetAttribute(AndroidExif.TagModel)?.Trim();
                    var fnum = exif.GetAttribute(AndroidExif.TagFNumber)?.Trim();
                    var exp = exif.GetAttribute(AndroidExif.TagExposureTime)?.Trim();
                    var iso = exif.GetAttribute(AndroidExif.TagPhotographicSensitivity)?.Trim();
                    var focal = exif.GetAttribute(AndroidExif.TagFocalLength)?.Trim();
                    var latLong = exif.GetLatLong();

                    var camera = !string.IsNullOrWhiteSpace(make) && !string.IsNullOrWhiteSpace(model) &&
                                 model.StartsWith(make, StringComparison.OrdinalIgnoreCase)
                        ? model
                        : string.Join(" ", new[] { make, model }.Where(s => !string.IsNullOrWhiteSpace(s))).Trim();
                    var metrics = new List<(string Label, string Value)>();
                    if (!string.IsNullOrWhiteSpace(focal))
                        metrics.Add(("Brennweite", FormatFocal(focal)));
                    if (!string.IsNullOrWhiteSpace(fnum))
                        metrics.Add(("Blende", $"f/{fnum}"));
                    if (!string.IsNullOrWhiteSpace(exp))
                        metrics.Add(("Zeit", FormatExposure(exp)));
                    if (!string.IsNullOrWhiteSpace(iso))
                        metrics.Add(("ISO", iso));

                    if (string.IsNullOrWhiteSpace(camera) && metrics.Count == 0 && latLong is null)
                        return;

                    activity.RunOnUiThread(() =>
                    {
                        if (activity.IsFinishing || activity.IsDestroyed || !dialog.IsShowing) return;

                        cardExif.Visibility = ViewStates.Visible;
                        if (!string.IsNullOrWhiteSpace(camera))
                        {
                            txtCameraModel.Text = camera;
                            txtCameraModel.Visibility = ViewStates.Visible;
                        }

                        if (metrics.Count > 0)
                        {
                            exifMetricsContainer.RemoveAllViews();
                            exifMetricsContainer.Visibility = ViewStates.Visible;
                            foreach (var (label, value) in metrics)
                                AddExifTile(activity, exifMetricsContainer, label, value);
                        }

                        if (latLong is { Length: 2 })
                        {
                            txtGps.Text = $"GPS: {latLong[0]:0.00000}, {latLong[1]:0.00000}";
                            txtGps.Visibility = ViewStates.Visible;
                        }
                    });
                }
                catch
                {
                    // EXIF unavailable.
                }
            });
        }

        dialog.Show();
    }

    private static Chip CreateTagChip(Activity activity, string text, bool primary, Action onClick)
    {
        var chip = new Chip(activity)
        {
            Text = text,
            Checkable = false,
            Clickable = true
        };
        chip.TextSize = 12f;
        chip.ChipBackgroundColor = ColorStateList.ValueOf(
            Color.ParseColor(primary ? "#23325B" : "#1C222D"));
        chip.SetTextColor(Color.ParseColor(primary ? "#E2E8F0" : "#94A3B8"));
        chip.ChipStrokeWidth = UiHelpers.Dp(activity, 1);
        chip.ChipStrokeColor = ColorStateList.ValueOf(
            Color.ParseColor(primary ? "#4C6EF5" : "#2E3746"));
        chip.Click += (_, _) => onClick();
        return chip;
    }

    private static void AddDetailRow(
        Activity activity,
        LinearLayout parent,
        string label,
        string value,
        bool monospace = false,
        bool isLast = false)
    {
        var row = new LinearLayout(activity)
        {
            Orientation = global::Android.Widget.Orientation.Horizontal
        };
        var padV = UiHelpers.Dp(activity, 5);
        row.SetPadding(0, padV, 0, padV);

        var lbl = new TextView(activity)
        {
            Text = label,
            TextSize = 12f
        };
        lbl.SetTextColor(Color.ParseColor("#94A3B8"));
        var lblParams = new LinearLayout.LayoutParams(UiHelpers.Dp(activity, 96), ViewGroup.LayoutParams.WrapContent);
        row.AddView(lbl, lblParams);

        var val = new TextView(activity)
        {
            Text = value,
            TextSize = monospace ? 11f : 13f
        };
        val.SetTextColor(Color.ParseColor("#F1F5F9"));
        if (monospace)
            val.Typeface = Typeface.Monospace;
        var valParams = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);
        row.AddView(val, valParams);

        parent.AddView(row);

        if (!isLast)
        {
            var div = new View(activity);
            div.SetBackgroundColor(Color.ParseColor("#2A3342"));
            var divParams = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, UiHelpers.Dp(activity, 1));
            parent.AddView(div, divParams);
        }
    }

    private static void AddExifTile(Activity activity, LinearLayout parent, string label, string value)
    {
        var tile = new LinearLayout(activity)
        {
            Orientation = global::Android.Widget.Orientation.Vertical
        };
        tile.SetGravity(GravityFlags.Center);
        var bg = new GradientDrawable();
        bg.SetCornerRadius(UiHelpers.Dp(activity, 10));
        bg.SetColor(Color.ParseColor("#161B22"));
        bg.SetStroke(UiHelpers.Dp(activity, 1), Color.ParseColor("#2E3746"));
        tile.Background = bg;

        var pad = UiHelpers.Dp(activity, 8);
        tile.SetPadding(pad, pad, pad, pad);

        var valView = new TextView(activity)
        {
            Text = value,
            TextSize = 13f
        };
        valView.SetTextColor(Color.ParseColor("#F1F5F9"));
        valView.SetTypeface(null, TypefaceStyle.Bold);

        var lblView = new TextView(activity)
        {
            Text = label,
            TextSize = 10f
        };
        lblView.SetTextColor(Color.ParseColor("#94A3B8"));

        tile.AddView(valView);
        tile.AddView(lblView);

        var lp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);
        var margin = UiHelpers.Dp(activity, 3);
        lp.SetMargins(margin, 0, margin, 0);
        parent.AddView(tile, lp);
    }

    private static string FormatFocal(string raw)
    {
        var parts = raw.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var num) &&
            double.TryParse(parts[1], System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var den) &&
            den > 0)
        {
            return $"{num / den:0.#} mm";
        }
        return raw.EndsWith("mm", StringComparison.OrdinalIgnoreCase) ? raw : $"{raw} mm";
    }

    private static string FormatExposure(string raw)
    {
        if (double.TryParse(raw, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var sec) && sec > 0)
        {
            if (sec < 1.0)
                return $"1/{Math.Max(1, Math.Round(1.0 / sec)):0} s";
            return $"{sec:0.#} s";
        }
        return $"{raw} s";
    }

    private static void OpenSearch(Activity activity, string query)
    {
        var intent = new Intent(activity, typeof(SearchActivity));
        intent.PutExtra(SearchActivity.ExtraInitialQuery, query);
        activity.StartActivity(intent);
    }
}
