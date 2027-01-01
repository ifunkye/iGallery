using Android.App;
using Android.Content.Res;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using Google.Android.Material.Button;
using Google.Android.Material.Chip;
using Google.Android.Material.Dialog;
using Google.Android.Material.TextField;
using iGallery.Core.Models;
using iGallery.Core.Services;

namespace iGallery.Android.Services;

public static class RemoteDownloadHelper
{
    public static void ShowDownloadFoldersDialog(
        Activity activity,
        GalleryAppState state,
        IReadOnlyList<MediaFolder> folders,
        Action? onCompleted = null)
    {
        if (folders.Count == 0)
            return;

        if (!state.Settings.Server.IsConfigured)
        {
            Toast.MakeText(activity, "Kein SFTP/FTP-Server konfiguriert.", ToastLength.Short)?.Show();
            return;
        }

        var remoteItems = folders
            .SelectMany(f => f.Items)
            .Where(i => i.HasRemoteCopy && !string.IsNullOrWhiteSpace(i.RemotePath))
            .GroupBy(i => i.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        if (remoteItems.Count == 0)
        {
            Toast.MakeText(activity, "Keine Server-Dateien in der Auswahl gefunden.", ToastLength.Short)?.Show();
            return;
        }

        var totalBytes = remoteItems.Sum(i => Math.Max(0, i.SizeBytes));
        var singleFolder = folders.Count == 1 ? folders[0] : null;
        var defaultSub = singleFolder is not null
            ? MediaFileHelper.NormalizeHierarchicalPath(
                string.IsNullOrWhiteSpace(singleFolder.FullPath) ? singleFolder.Name : singleFolder.FullPath,
                null)
            : "iGallery_Import";
        var hasVideosOnly = remoteItems.All(i => i.IsVideo);
        var defaultRoot = hasVideosOnly ? "Movies" : "Pictures";
        var initialPath = $"{defaultRoot}/{defaultSub}";

        var pad = UiHelpers.Dp(activity, 18);
        var container = new LinearLayout(activity)
        {
            Orientation = global::Android.Widget.Orientation.Vertical
        };
        container.SetPadding(pad, UiHelpers.Dp(activity, 10), pad, UiHelpers.Dp(activity, 4));

        var txtSummary = new TextView(activity)
        {
            Text = singleFolder is not null
                ? $"Ordner „{singleFolder.Name}“ · {remoteItems.Count} Server-Dateien ({MediaFileHelper.FormatBytes(totalBytes)})"
                : $"{folders.Count} Ordner · {remoteItems.Count} Server-Dateien ({MediaFileHelper.FormatBytes(totalBytes)})",
            TextSize = 13f
        };
        txtSummary.SetTextColor(Color.ParseColor("#94A3B8"));
        container.AddView(txtSummary);

        var lblRoot = new TextView(activity)
        {
            Text = "Schnellauswahl Basisordner",
            TextSize = 12f
        };
        lblRoot.SetTextColor(Color.ParseColor("#E2E8F0"));
        lblRoot.SetPadding(0, UiHelpers.Dp(activity, 12), 0, UiHelpers.Dp(activity, 4));
        container.AddView(lblRoot);

        var scrollRoots = new HorizontalScrollView(activity)
        {
            HorizontalScrollBarEnabled = false
        };
        var chipGroup = new ChipGroup(activity) { SingleLine = true };
        scrollRoots.AddView(chipGroup);
        container.AddView(scrollRoots);

        var inputLayout = new TextInputLayout(activity)
        {
            Hint = "Zielpfad auf dem Gerät (relativ)"
        };
        inputLayout.BoxBackgroundMode = TextInputLayout.BoxBackgroundOutline;
        var editPath = new TextInputEditText(inputLayout.Context!)
        {
            Text = initialPath
        };
        editPath.SetTextColor(Color.ParseColor("#F1F5F9"));
        editPath.SetSingleLine(true);
        inputLayout.AddView(editPath);
        var inputLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        inputLp.TopMargin = UiHelpers.Dp(activity, 10);
        container.AddView(inputLayout, inputLp);

        var txtPreview = new TextView(activity)
        {
            TextSize = 11f
        };
        txtPreview.SetTextColor(Color.ParseColor("#4FD1C5"));
        txtPreview.SetPadding(UiHelpers.Dp(activity, 4), UiHelpers.Dp(activity, 4), 0, UiHelpers.Dp(activity, 8));
        container.AddView(txtPreview);

        void UpdatePreview()
        {
            var norm = MediaFileHelper.NormalizeLocalTargetPath(editPath.Text, hasVideosOnly, defaultSub);
            txtPreview.Text = $"Speicherort: /storage/emulated/0/{norm}";
        }

        editPath.TextChanged += (_, _) => UpdatePreview();
        UpdatePreview();

        foreach (var root in new[] { "Pictures", "DCIM", "Download", "Movies" })
        {
            var chip = new Chip(activity)
            {
                Text = root,
                Checkable = false,
                Clickable = true
            };
            chip.TextSize = 12f;
            chip.ChipBackgroundColor = ColorStateList.ValueOf(Color.ParseColor("#1C222D"));
            chip.SetTextColor(Color.ParseColor("#E2E8F0"));
            chip.ChipStrokeWidth = UiHelpers.Dp(activity, 1);
            chip.ChipStrokeColor = ColorStateList.ValueOf(Color.ParseColor("#2E3746"));
            chip.Click += (_, _) =>
            {
                editPath.Text = $"{root}/{defaultSub}";
                editPath.SetSelection(editPath.Text.Length);
            };
            chipGroup.AddView(chip);
        }

        var btnPickExisting = new MaterialButton(activity, null, global::Android.Resource.Attribute.BorderlessButtonStyle)
        {
            Text = "Vorhandenen lokalen Ordner wählen…"
        };
        btnPickExisting.SetTextColor(Color.ParseColor("#7C9BFF"));
        btnPickExisting.Gravity = GravityFlags.Start | GravityFlags.CenterVertical;
        btnPickExisting.Click += (_, _) =>
        {
            var localDirs = state.Folders
                .Where(f => f.LocalCount > 0)
                .Select(f => string.IsNullOrWhiteSpace(f.FullPath) ? f.Name : f.FullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (localDirs.Length == 0)
            {
                Toast.MakeText(activity, "Keine lokalen Ordner gefunden.", ToastLength.Short)?.Show();
                return;
            }

            new MaterialAlertDialogBuilder(activity)
                .SetTitle("Vorhandenen Ordner wählen")
                .SetItems(localDirs, (_, e) =>
                {
                    var picked = localDirs[e.Which];
                    editPath.Text = $"{defaultRoot}/{picked}";
                    editPath.SetSelection(editPath.Text.Length);
                })
                .SetNegativeButton("Abbrechen", (_, _) => { })
                .Show();
        };
        container.AddView(btnPickExisting);

        var cbPreserveStructure = new CheckBox(activity)
        {
            Text = "Unterordner-Struktur beibehalten",
            Checked = true
        };
        cbPreserveStructure.SetTextColor(Color.ParseColor("#F1F5F9"));
        container.AddView(cbPreserveStructure);

        var cbSkipExisting = new CheckBox(activity)
        {
            Text = "Bereits lokal vorhandene Dateien überspringen",
            Checked = true
        };
        cbSkipExisting.SetTextColor(Color.ParseColor("#F1F5F9"));
        container.AddView(cbSkipExisting);

        var scroll = new ScrollView(activity);
        scroll.AddView(container);

        new MaterialAlertDialogBuilder(activity)
            .SetTitle("Server-Verzeichnis lokal speichern")
            .SetView(scroll)
            .SetPositiveButton("Herunterladen", (_, _) =>
            {
                var targetBase = editPath.Text?.Trim();
                var baseFolderPrefix = singleFolder is not null
                    ? MediaFileHelper.NormalizeHierarchicalPath(
                        string.IsNullOrWhiteSpace(singleFolder.FullPath) ? singleFolder.Name : singleFolder.FullPath,
                        null)
                    : string.Empty;

                var toDownload = cbSkipExisting.Checked
                    ? remoteItems.Where(i => !i.HasLocalCopy).ToList()
                    : remoteItems;

                if (toDownload.Count == 0)
                {
                    Toast.MakeText(activity, "Alle ausgewählten Dateien sind bereits lokal vorhanden.", ToastLength.Short)?.Show();
                    return;
                }

                StartBatchDownload(
                    activity,
                    state,
                    toDownload,
                    targetBase,
                    baseFolderPrefix,
                    cbPreserveStructure.Checked,
                    onCompleted);
            })
            .SetNegativeButton("Abbrechen", (_, _) => { })
            .Show();
    }

    private static void StartBatchDownload(
        Activity activity,
        GalleryAppState state,
        List<MediaItem> items,
        string? targetBaseInput,
        string singleFolderPrefix,
        bool preserveSubfolders,
        Action? onCompleted)
    {
        var cts = new CancellationTokenSource();

        var pad = UiHelpers.Dp(activity, 20);
        var wrap = new LinearLayout(activity) { Orientation = global::Android.Widget.Orientation.Vertical };
        wrap.SetPadding(pad, UiHelpers.Dp(activity, 14), pad, UiHelpers.Dp(activity, 8));

        var txtStatus = new TextView(activity)
        {
            Text = $"0 / {items.Count} Dateien…",
            TextSize = 13f
        };
        txtStatus.SetTextColor(Color.ParseColor("#F1F5F9"));

        var progressBar = new ProgressBar(activity, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal)
        {
            Indeterminate = false,
            Max = items.Count,
            Progress = 0
        };
        var pbLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        pbLp.TopMargin = UiHelpers.Dp(activity, 10);

        wrap.AddView(txtStatus);
        wrap.AddView(progressBar, pbLp);

        var progressDialog = new MaterialAlertDialogBuilder(activity)
            .SetTitle("Lade vom Server herunter…")
            .SetView(wrap)
            .SetCancelable(false)
            .SetNegativeButton("Abbrechen", (_, _) => cts.Cancel())
            .Create()!;
        progressDialog.Show();

        _ = Task.Run(async () =>
        {
            var saved = 0;
            var failed = 0;
            var tempDir = System.IO.Path.Combine(activity.CacheDir!.AbsolutePath, "folder_dl_tmp");
            Directory.CreateDirectory(tempDir);

            IRemoteStorageClient? client = null;
            try
            {
                client = RemoteStorageClientFactory.Create(state.Settings.Server);

                for (var i = 0; i < items.Count; i++)
                {
                    if (cts.IsCancellationRequested)
                        break;

                    var item = items[i];
                    var idxDisplay = i + 1;
                    activity.RunOnUiThread(() =>
                    {
                        if (!activity.IsFinishing && progressDialog.IsShowing)
                        {
                            txtStatus.Text = $"{idxDisplay} / {items.Count}: {item.FileName}";
                            progressBar.Progress = i;
                        }
                    });

                    var safeExt = System.IO.Path.GetExtension(item.FileName);
                    if (string.IsNullOrWhiteSpace(safeExt) || safeExt.Length > 10) safeExt = ".bin";
                    var tempFile = System.IO.Path.Combine(tempDir, $"{Guid.NewGuid():N}{safeExt}");
                    try
                    {
                        await using (var fs = File.Create(tempFile))
                        {
                            await client.DownloadFileAsync(item.RemotePath!, fs, null, cts.Token).ConfigureAwait(false);
                        }

                        var baseRel = MediaFileHelper.NormalizeLocalTargetPath(targetBaseInput, item.IsVideo, item.DirectoryName);
                        string targetRel;
                        if (preserveSubfolders)
                        {
                            var itemDir = MediaFileHelper.NormalizeHierarchicalPath(item.DirectoryName, null);
                            string? sub = itemDir;
                            if (!string.IsNullOrWhiteSpace(singleFolderPrefix))
                            {
                                if (itemDir.Equals(singleFolderPrefix, StringComparison.OrdinalIgnoreCase))
                                    sub = null;
                                else if (itemDir.StartsWith(singleFolderPrefix + "/", StringComparison.OrdinalIgnoreCase))
                                    sub = itemDir[(singleFolderPrefix.Length + 1)..];
                            }
                            targetRel = MediaFileHelper.CombineLocalRelativePath(baseRel, sub);
                        }
                        else
                        {
                            targetRel = baseRel;
                        }

                        var uri = await state.LocalMedia.CopyFileToMediaStoreAsync(tempFile, item, targetRel).ConfigureAwait(false);
                        if (uri is not null)
                            saved++;
                        else
                            failed++;
                    }
                    catch (System.OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        failed++;
                    }
                    finally
                    {
                        try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                activity.RunOnUiThread(() =>
                {
                    if (!activity.IsFinishing)
                        Toast.MakeText(activity, $"Download-Fehler: {ex.Message}", ToastLength.Long)?.Show();
                });
            }
            finally
            {
                if (client is not null)
                {
                    try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
                }

                await state.RefreshCatalogAsync(includeRemote: false).ConfigureAwait(false);

                activity.RunOnUiThread(() =>
                {
                    if (!activity.IsFinishing && !activity.IsDestroyed)
                    {
                        try
                        {
                            if (progressDialog.IsShowing)
                                progressDialog.Dismiss();
                        }
                        catch { }

                        var msg = cts.IsCancellationRequested
                            ? $"Abgebrochen: {saved} gespeichert."
                            : failed > 0
                                ? $"{saved} Dateien lokal gespeichert ({failed} Fehler)."
                                : $"{saved} Dateien lokal gespeichert.";
                        Toast.MakeText(activity, msg, ToastLength.Long)?.Show();
                        onCompleted?.Invoke();
                    }
                    cts.Dispose();
                });
            }
        });
    }
}
