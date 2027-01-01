using Android.Animation;
using Android.App;
using Android.Content;
using Android.Views;
using Android.Widget;
using AndroidX.Core.View;
using Google.Android.Material.Dialog;
using Google.Android.Material.ProgressIndicator;
using iGallery.Android.Services;
using iGallery.Core.Models;
using iGallery.Core.Services;

namespace iGallery.Android.Services;

public static class UiHelpers
{
    public static int Dp(Context context, int dp) =>
        (int)(dp * context.Resources!.DisplayMetrics!.Density);

    public static void ApplyRootSystemBarInsets(Activity activity)
    {
        var content = activity.FindViewById<ViewGroup>(global::Android.Resource.Id.Content);
        var root = content?.GetChildAt(0);
        if (root is not null)
            ApplySystemBarInsets(root);
    }

    public static void ApplySystemBarInsets(View target, bool applyTop = true, bool applyBottom = true, bool applyHorizontal = true)
    {
        var initialLeft = target.PaddingLeft;
        var initialTop = target.PaddingTop;
        var initialRight = target.PaddingRight;
        var initialBottom = target.PaddingBottom;

        ViewCompat.SetOnApplyWindowInsetsListener(
            target,
            new InsetsListener((v, insets) =>
            {
                var bars = insets.GetInsets(WindowInsetsCompat.Type.SystemBars() | WindowInsetsCompat.Type.DisplayCutout());
                if (bars is not null)
                {
                    var left = initialLeft + (applyHorizontal ? bars.Left : 0);
                    var top = initialTop + (applyTop ? bars.Top : 0);
                    var right = initialRight + (applyHorizontal ? bars.Right : 0);
                    var bottom = initialBottom + (applyBottom ? bars.Bottom : 0);
                    v.SetPadding(left, top, right, bottom);
                }
                return insets;
            }));

        ViewCompat.RequestApplyInsets(target);
    }

    private sealed class InsetsListener : Java.Lang.Object, IOnApplyWindowInsetsListener
    {
        private readonly Func<View, WindowInsetsCompat, WindowInsetsCompat> _handler;
        public InsetsListener(Func<View, WindowInsetsCompat, WindowInsetsCompat> handler) => _handler = handler;

        public WindowInsetsCompat? OnApplyWindowInsets(View? v, WindowInsetsCompat? insets)
        {
            if (v is null || insets is null)
                return insets;
            return _handler(v, insets);
        }
    }

    public static string FormatDate(DateTime utc)
    {
        if (utc <= DateTime.MinValue.AddYears(1))
            return "Unbekanntes Datum";
        var local = utc.ToLocalTime();
        return local.ToString("dd.MM.yyyy");
    }

    public static string FormatDateTime(DateTime utc)
    {
        if (utc <= DateTime.MinValue.AddYears(1))
            return "Unbekannt";
        return utc.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
    }

    public static string GetSortOrderLabel(SortOrder order) => order switch
    {
        SortOrder.DateDescending => "Datum (Neueste zuerst)",
        SortOrder.DateAscending => "Datum (Älteste zuerst)",
        SortOrder.NameAscending => "Name (A–Z)",
        SortOrder.NameDescending => "Name (Z–A)",
        SortOrder.SizeDescending => "Größe (Größte zuerst)",
        _ => order.ToString()
    };

    public static void ShowSortDialog(Activity activity, SortOrder current, Action<SortOrder> onSelected)
    {
        var values = new[]
        {
            SortOrder.DateDescending,
            SortOrder.DateAscending,
            SortOrder.NameAscending,
            SortOrder.NameDescending,
            SortOrder.SizeDescending
        };
        var labels = values.Select(GetSortOrderLabel).ToArray();
        var checkedIndex = Array.IndexOf(values, current);

        new MaterialAlertDialogBuilder(activity)
            .SetTitle("Sortieren nach")
            .SetSingleChoiceItems(labels, checkedIndex, (s, e) =>
            {
                if (e.Which >= 0 && e.Which < values.Length)
                    onSelected(values[e.Which]);
                (s as Dialog)?.Dismiss();
            })
            .SetNegativeButton("Abbrechen", (s, e) => { })
            .Show();
    }

    public static void StartUploadPulseAnimation(View view)
    {
        if (view.GetTag(Resource.Id.imgUploadAnim) is AnimatorSet)
            return;

        var alpha = ObjectAnimator.OfFloat(view, "alpha", 1f, 0.3f, 1f)!;
        alpha.SetDuration(1100);
        alpha.RepeatCount = ValueAnimator.Infinite;

        var shiftPx = Dp(view.Context!, 3);
        var translateY = ObjectAnimator.OfFloat(view, "translationY", 0f, -shiftPx, 0f)!;
        translateY.SetDuration(1100);
        translateY.RepeatCount = ValueAnimator.Infinite;

        var set = new AnimatorSet();
        set.PlayTogether(alpha, translateY);
        set.Start();
        view.SetTag(Resource.Id.imgUploadAnim, set);
    }

    public static void StopUploadPulseAnimation(View view)
    {
        if (view.GetTag(Resource.Id.imgUploadAnim) is AnimatorSet set)
        {
            set.Cancel();
            set.Dispose();
            view.SetTag(Resource.Id.imgUploadAnim, null);
        }
        view.Alpha = 1f;
        view.TranslationY = 0f;
    }

    public static async Task<bool> StartBackgroundUploadAsync(
        Activity activity,
        IReadOnlyList<MediaItem> items,
        UploadBehavior behavior,
        string? folderName = null)
    {
        var state = GalleryAppState.Get(activity);
        if (!state.Settings.Server.IsConfigured)
        {
            new MaterialAlertDialogBuilder(activity)
                .SetTitle("Server nicht eingerichtet")
                .SetMessage("Bitte aktiviere und konfiguriere zuerst deinen SFTP- oder FTP(S)-Server in den Einstellungen.")
                .SetPositiveButton("OK", (s, e) => { })
                .Show();
            return false;
        }

        if (state.Settings.WifiOnlyUpload && !NetworkHelper.IsWifiConnected(activity))
        {
            new MaterialAlertDialogBuilder(activity)
                .SetTitle("Kein WLAN aktiv")
                .SetMessage("In den Einstellungen ist 'Nur über WLAN hochladen' aktiviert. Bitte verbinde dich mit einem WLAN oder ändere die Option.")
                .SetPositiveButton("OK", (s, e) => { })
                .Show();
            return false;
        }

        var localItems = items.Where(i => i.HasLocalCopy).ToList();
        if (localItems.Count == 0)
        {
            Toast.MakeText(activity, "Keine lokalen Dateien zum Hochladen vorhanden.", ToastLength.Short)?.Show();
            return false;
        }

        if (behavior == UploadBehavior.DeleteLocalAfterUpload && state.Settings.ConfirmBeforeLocalDelete)
        {
            var tcs = new TaskCompletionSource<bool>();
            new MaterialAlertDialogBuilder(activity)
                .SetTitle("Hochladen & lokal löschen?")
                .SetMessage($"{localItems.Count} lokale Datei(en) werden im Hintergrund hochgeladen, verifiziert und anschließend vom Gerät gelöscht.")
                .SetPositiveButton("Im Hintergrund starten", (s, e) => tcs.TrySetResult(true))
                .SetNegativeButton("Abbrechen", (s, e) => tcs.TrySetResult(false))
                .SetOnCancelListener(new CancelListener(() => tcs.TrySetResult(false)))
                .Show();

            if (!await tcs.Task)
                return false;
        }

        BackgroundBackupManager.Instance.EnqueueUpload(activity, localItems, behavior, folderName);
        Toast.MakeText(activity, $"Sicherung von {localItems.Count} Datei(en) läuft im Hintergrund.", ToastLength.Short)?.Show();
        return true;
    }

    public static async Task<BackupSummary?> RunUploadWithDialogAsync(
        Activity activity,
        IReadOnlyList<MediaItem> items,
        UploadBehavior behavior,
        Action<IntentSender>? requestDeleteIntent = null)
    {
        var state = GalleryAppState.Get(activity);
        if (!state.Settings.Server.IsConfigured)
        {
            new MaterialAlertDialogBuilder(activity)
                .SetTitle("Server nicht eingerichtet")
                .SetMessage("Bitte aktiviere und konfiguriere zuerst deinen SFTP- oder FTP(S)-Server in den Einstellungen.")
                .SetPositiveButton("OK", (s, e) => { })
                .Show();
            return null;
        }

        if (state.Settings.WifiOnlyUpload && !NetworkHelper.IsWifiConnected(activity))
        {
            new MaterialAlertDialogBuilder(activity)
                .SetTitle("Kein WLAN aktiv")
                .SetMessage("In den Einstellungen ist 'Nur über WLAN hochladen' aktiviert. Bitte verbinde dich mit einem WLAN oder ändere die Option.")
                .SetPositiveButton("OK", (s, e) => { })
                .Show();
            return null;
        }

        var localItems = items.Where(i => i.HasLocalCopy).ToList();
        if (localItems.Count == 0)
        {
            Toast.MakeText(activity, "Keine lokalen Dateien zum Hochladen vorhanden.", ToastLength.Short)?.Show();
            return null;
        }

        if (behavior == UploadBehavior.DeleteLocalAfterUpload && state.Settings.ConfirmBeforeLocalDelete)
        {
            var tcs = new TaskCompletionSource<bool>();
            new MaterialAlertDialogBuilder(activity)
                .SetTitle("Hochladen & lokal löschen?")
                .SetMessage($"{localItems.Count} lokale Datei(en) werden auf den Server hochgeladen, verifiziert und anschließend vom Gerät gelöscht.")
                .SetPositiveButton("Fortfahren", (s, e) => tcs.TrySetResult(true))
                .SetNegativeButton("Abbrechen", (s, e) => tcs.TrySetResult(false))
                .SetOnCancelListener(new CancelListener(() => tcs.TrySetResult(false)))
                .Show();

            if (!await tcs.Task)
                return null;
        }

        var cts = new CancellationTokenSource();
        var container = new LinearLayout(activity)
        {
            Orientation = Orientation.Vertical
        };
        var pad = Dp(activity, 20);
        container.SetPadding(pad, pad, pad, pad / 2);

        var statusView = new TextView(activity)
        {
            Text = "Verbinde mit Server…",
            TextSize = 14f
        };
        statusView.SetTextColor(global::Android.Graphics.Color.ParseColor("#F1F5F9"));

        var progressBar = new LinearProgressIndicator(activity)
        {
            Indeterminate = false,
            Max = 100
        };
        var barParams = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = Dp(activity, 12)
        };
        container.AddView(statusView);
        container.AddView(progressBar, barParams);

        var dialog = new MaterialAlertDialogBuilder(activity)
            .SetTitle(behavior == UploadBehavior.DeleteLocalAfterUpload ? "Upload & Bereinigung" : "Sicherung auf Server")
            .SetView(container)
            .SetCancelable(false)
            .SetNegativeButton("Abbrechen", (s, e) => cts.Cancel())
            .Create()!;
        dialog.Show();

        BackupSummary? summary = null;
        try
        {
            await using var client = RemoteStorageClientFactory.Create(state.Settings.Server);
            var progress = new Progress<BackupProgress>(p =>
            {
                activity.RunOnUiThread(() =>
                {
                    statusView.Text = p.StatusMessage;
                    progressBar.Progress = p.CurrentFilePercent;
                });
            });

            summary = await state.BackupService.UploadItemsAsync(
                client,
                localItems,
                item => Task.FromResult(state.LocalMedia.OpenReadStream(item)),
                behavior,
                item => state.LocalMedia.TryDeleteLocalDirectAsync(item),
                state.Settings.VerifyUploadBeforeLocalDelete,
                progress,
                cts.Token);

            var uploadedInfos = localItems
                .Where(i => !string.IsNullOrWhiteSpace(i.RemotePath) && i.HasRemoteCopy)
                .Select(i => new RemoteFileInfo
                {
                    DirectoryName = i.DirectoryName,
                    FileName = i.FileName,
                    RemotePath = i.RemotePath!,
                    SizeBytes = i.SizeBytes,
                    LastModifiedUtc = i.DateTakenUtc,
                    MediaType = i.MediaType
                })
                .ToList();
            if (uploadedInfos.Count > 0)
                state.UpsertRemoteFiles(uploadedInfos);

            var directlyDeleted = localItems
                .Where(i => i.LocationState == MediaLocationState.RemoteOnly)
                .ToList();
            if (directlyDeleted.Count > 0)
                state.MarkLocalDeleted(directlyDeleted);
        }
        catch (OperationCanceledException)
        {
            if (!activity.IsFinishing && !activity.IsDestroyed)
                Toast.MakeText(activity, "Upload abgebrochen.", ToastLength.Short)?.Show();
        }
        catch (Exception ex)
        {
            if (!activity.IsFinishing && !activity.IsDestroyed)
            {
                new MaterialAlertDialogBuilder(activity)
                    .SetTitle("Upload-Fehler")
                    .SetMessage(ex.Message)
                    .SetPositiveButton("OK", (s, e) => { })
                    .Show();
            }
        }
        finally
        {
            dialog.Dismiss();
        }

        if (summary is null)
            return null;

        if (summary.PendingLocalDeleteItems.Count > 0 && requestDeleteIntent is not null)
        {
            var intentSender = state.LocalMedia.CreateDeleteIntentSender(summary.PendingLocalDeleteItems);
            if (intentSender is not null)
            {
                requestDeleteIntent(intentSender);
            }
        }

        var msg = $"Hochgeladen: {summary.UploadedCount}\nÜbersprungen (bereits gesichert): {summary.SkippedAlreadySyncedCount}\nLokal gelöscht: {summary.LocalDeletedCount}\nFehlgeschlagen: {summary.FailedCount}";
        if (summary.PendingLocalDeleteItems.Count > 0)
            msg += $"\nZur lokalen Löschung bereit: {summary.PendingLocalDeleteItems.Count}";
        if (summary.Errors.Count > 0)
            msg += "\n\nFehler:\n• " + string.Join("\n• ", summary.Errors.Take(5));

        new MaterialAlertDialogBuilder(activity)
            .SetTitle(summary.HasErrors ? "Sicherung mit Hinweisen" : "Sicherung abgeschlossen")
            .SetMessage(msg)
            .SetPositiveButton("OK", (s, e) => { })
            .Show();

        return summary;
    }

    private sealed class CancelListener : Java.Lang.Object, IDialogInterfaceOnCancelListener
    {
        private readonly Action _onCancel;
        public CancelListener(Action onCancel) => _onCancel = onCancel;
        public void OnCancel(IDialogInterface? dialog) => _onCancel();
    }
}
