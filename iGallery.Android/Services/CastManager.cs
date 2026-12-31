using System.Text;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Net.Nsd;
using Android.OS;
using Android.Views;
using Android.Widget;
using Google.Android.Material.Button;
using Google.Android.Material.Dialog;
using iGallery.Core.Models;
using iGallery.Core.Services;
using AndroidSettings = Android.Provider.Settings;

namespace iGallery.Android.Services;

public sealed record CastDeviceInfo(string Name, string Host, int Port);

public sealed class CastManager
{
    private const string CastServiceType = "_googlecast._tcp.";

    private readonly Context _context;
    private readonly GalleryAppState _state;
    private readonly LocalCastMediaServer _mediaServer;
    private readonly List<CastDeviceInfo> _discoveredDevices = new();
    private readonly object _devicesLock = new();

    private NsdManager? _nsdManager;
    private DiscoveryListener? _discoveryListener;
    private CastV2Session? _activeSession;
    private CastDeviceInfo? _connectedDevice;
    private bool _isPlaying = true;

    public bool IsConnected => _activeSession?.IsConnected == true && _connectedDevice is not null;
    public CastDeviceInfo? ConnectedDevice => _connectedDevice;
    public event Action? StateChanged;

    public CastManager(Context context, GalleryAppState state)
    {
        _context = context.ApplicationContext!;
        _state = state;
        _mediaServer = new LocalCastMediaServer(_context);
    }

    public async Task ConnectAndCastAsync(CastDeviceInfo device, MediaItem? initialItem)
    {
        await DisconnectAsync().ConfigureAwait(false);

        var session = new CastV2Session(device.Host, device.Port);
        session.Disconnected += () =>
        {
            if (ReferenceEquals(_activeSession, session))
            {
                _activeSession = null;
                _connectedDevice = null;
                StateChanged?.Invoke();
            }
        };

        await session.ConnectAndLaunchAsync().ConfigureAwait(false);
        _activeSession = session;
        _connectedDevice = device;
        _isPlaying = true;
        StateChanged?.Invoke();

        if (initialItem is not null)
            await CastMediaAsync(initialItem).ConfigureAwait(false);
    }

    public async Task CastMediaAsync(MediaItem item)
    {
        if (_activeSession is null || !_activeSession.IsConnected)
            return;

        string? filePath = item.LocalPath;
        string? contentUri = item.ContentUri;

        if (!item.HasLocalCopy && item.HasRemoteCopy)
        {
            filePath = await _state.Thumbnails.GetOrDownloadRemoteFullFileAsync(item).ConfigureAwait(false);
            contentUri = null;
        }

        var url = _mediaServer.RegisterMedia(filePath, contentUri, item.MimeType);
        await _activeSession.LoadMediaAsync(url, item.MimeType, item.FileName, item.IsVideo).ConfigureAwait(false);
        _isPlaying = true;
    }

    public async Task TogglePlayPauseAsync()
    {
        if (_activeSession is null || !_activeSession.IsConnected)
            return;

        if (_isPlaying)
        {
            await _activeSession.PauseAsync().ConfigureAwait(false);
            _isPlaying = false;
        }
        else
        {
            await _activeSession.PlayAsync().ConfigureAwait(false);
            _isPlaying = true;
        }
    }

    public async Task DisconnectAsync()
    {
        var session = _activeSession;
        _activeSession = null;
        _connectedDevice = null;
        _isPlaying = false;
        if (session is not null)
        {
            try { await session.StopAsync().ConfigureAwait(false); } catch { }
            try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        StateChanged?.Invoke();
    }

    public void ShowCastDialog(Activity activity, MediaItem? currentItem)
    {
        var pad = UiHelpers.Dp(activity, 18);
        var container = new LinearLayout(activity)
        {
            Orientation = global::Android.Widget.Orientation.Vertical
        };
        container.SetPadding(pad, UiHelpers.Dp(activity, 10), pad, UiHelpers.Dp(activity, 4));

        if (IsConnected && _connectedDevice is not null)
        {
            var txtConnected = new TextView(activity)
            {
                Text = $"Verbunden mit: {_connectedDevice.Name}\n({_connectedDevice.Host}:{_connectedDevice.Port})",
                TextSize = 14f
            };
            txtConnected.SetTextColor(Color.ParseColor("#4FD1C5"));
            container.AddView(txtConnected);

            var dialogConnected = new MaterialAlertDialogBuilder(activity)
                .SetTitle("Chromecast / Übertragung")
                .SetView(container)
                .SetPositiveButton("Aktuelles senden", async (_, _) =>
                {
                    if (currentItem is null) return;
                    try
                    {
                        await CastMediaAsync(currentItem);
                        RunSafeOnUi(activity, () =>
                            Toast.MakeText(activity, $"„{currentItem.FileName}“ wird übertragen.", ToastLength.Short)?.Show());
                    }
                    catch (Exception ex)
                    {
                        RunSafeOnUi(activity, () =>
                            Toast.MakeText(activity, $"Cast-Fehler: {ex.Message}", ToastLength.Long)?.Show());
                    }
                })
                .SetNeutralButton(_isPlaying ? "Pause" : "Wiedergabe", async (_, _) =>
                {
                    try { await TogglePlayPauseAsync(); } catch { }
                })
                .SetNegativeButton("Trennen", async (_, _) =>
                {
                    try
                    {
                        await DisconnectAsync();
                        RunSafeOnUi(activity, () =>
                            Toast.MakeText(activity, "Verbindung getrennt.", ToastLength.Short)?.Show());
                    }
                    catch { }
                })
                .Create()!;
            dialogConnected.Show();
            return;
        }

        var statusRow = new LinearLayout(activity)
        {
            Orientation = global::Android.Widget.Orientation.Horizontal
        };
        statusRow.SetGravity(GravityFlags.CenterVertical);
        var progress = new ProgressBar(activity)
        {
            Indeterminate = true
        };
        var pbLp = new LinearLayout.LayoutParams(UiHelpers.Dp(activity, 22), UiHelpers.Dp(activity, 22));
        var txtScan = new TextView(activity)
        {
            Text = "Suche Chromecast-/TV-Geräte im WLAN…",
            TextSize = 12f
        };
        txtScan.SetTextColor(Color.ParseColor("#94A3B8"));
        txtScan.SetPadding(UiHelpers.Dp(activity, 10), 0, 0, 0);
        statusRow.AddView(progress, pbLp);
        statusRow.AddView(txtScan);
        container.AddView(statusRow);

        var listView = new ListView(activity);
        var displayNames = new List<string>();
        var listDevices = new List<CastDeviceInfo>();
        var adapter = new ArrayAdapter<string>(activity, global::Android.Resource.Layout.SimpleListItem1, displayNames);
        listView.Adapter = adapter;
        var listLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, UiHelpers.Dp(activity, 180));
        listLp.TopMargin = UiHelpers.Dp(activity, 10);
        container.AddView(listView, listLp);

        var btnManual = new MaterialButton(activity, null, global::Android.Resource.Attribute.BorderlessButtonStyle)
        {
            Text = "Gerät per IP-Adresse verbinden…"
        };
        btnManual.SetTextColor(Color.ParseColor("#7C9BFF"));
        container.AddView(btnManual);

        var btnSystemCast = new MaterialButton(activity, null, global::Android.Resource.Attribute.BorderlessButtonStyle)
        {
            Text = "Android Bildschirm-Übertragung öffnen…"
        };
        btnSystemCast.SetTextColor(Color.ParseColor("#94A3B8"));
        container.AddView(btnSystemCast);

        void RefreshList()
        {
            activity.RunOnUiThread(() =>
            {
                if (activity.IsFinishing || activity.IsDestroyed) return;
                lock (_devicesLock)
                {
                    listDevices.Clear();
                    listDevices.AddRange(_discoveredDevices);
                }
                displayNames.Clear();
                foreach (var d in listDevices)
                    displayNames.Add($"📺  {d.Name}  ({d.Host})");
                adapter.NotifyDataSetChanged();
                txtScan.Text = listDevices.Count == 0
                    ? "Suche Chromecast-/TV-Geräte im WLAN…"
                    : $"{listDevices.Count} Gerät(e) gefunden – tippe zum Verbinden";
            });
        }

        var dialog = new MaterialAlertDialogBuilder(activity)
            .SetTitle("Auf Gerät streamen (Chromecast)")
            .SetView(container)
            .SetNegativeButton("Schließen", (_, _) => { })
            .Create()!;

        dialog.DismissEvent += (_, _) => StopDiscovery();

        listView.ItemClick += async (_, e) =>
        {
            if (e.Position < 0 || e.Position >= listDevices.Count) return;
            var dev = listDevices[e.Position];
            dialog.Dismiss();
            await ConnectWithToastAsync(activity, dev, currentItem);
        };

        btnManual.Click += (_, _) =>
        {
            dialog.Dismiss();
            ShowManualIpDialog(activity, currentItem);
        };

        btnSystemCast.Click += (_, _) =>
        {
            dialog.Dismiss();
            try
            {
                activity.StartActivity(new Intent(AndroidSettings.ActionCastSettings));
            }
            catch
            {
                Toast.MakeText(activity, "System-Übertragungseinstellungen nicht verfügbar.", ToastLength.Short)?.Show();
            }
        };

        RefreshList();
        dialog.Show();
        StartDiscovery(RefreshList);
    }

    private void ShowManualIpDialog(Activity activity, MediaItem? currentItem)
    {
        var input = new EditText(activity) { Hint = "z. B. 192.168.178.42" };
        input.SetTextColor(Color.ParseColor("#F1F5F9"));
        input.SetHintTextColor(Color.ParseColor("#94A3B8"));
        var wrap = new FrameLayout(activity);
        wrap.SetPadding(UiHelpers.Dp(activity, 20), UiHelpers.Dp(activity, 8), UiHelpers.Dp(activity, 20), 0);
        wrap.AddView(input);

        new MaterialAlertDialogBuilder(activity)
            .SetTitle("Chromecast-IP eingeben")
            .SetView(wrap)
            .SetPositiveButton("Verbinden", async (_, _) =>
            {
                var ip = input.Text?.Trim();
                if (string.IsNullOrWhiteSpace(ip)) return;
                await ConnectWithToastAsync(activity, new CastDeviceInfo(ip, ip, 8009), currentItem);
            })
            .SetNegativeButton("Abbrechen", (_, _) => { })
            .Show();
    }

    private async Task ConnectWithToastAsync(Activity activity, CastDeviceInfo device, MediaItem? item)
    {
        RunSafeOnUi(activity, () =>
            Toast.MakeText(activity, $"Verbinde mit {device.Name}…", ToastLength.Short)?.Show());
        try
        {
            await ConnectAndCastAsync(device, item).ConfigureAwait(false);
            RunSafeOnUi(activity, () =>
                Toast.MakeText(activity, $"Verbunden mit {device.Name}.", ToastLength.Short)?.Show());
        }
        catch (Exception ex)
        {
            RunSafeOnUi(activity, () =>
                Toast.MakeText(activity, $"Cast-Verbindung fehlgeschlagen: {ex.Message}", ToastLength.Long)?.Show());
        }
    }

    private static void RunSafeOnUi(Activity activity, Action action)
    {
        if (activity.IsFinishing || activity.IsDestroyed) return;
        activity.RunOnUiThread(() =>
        {
            if (activity.IsFinishing || activity.IsDestroyed) return;
            action();
        });
    }

    private void StartDiscovery(Action onUpdated)
    {
        StopDiscovery();
        lock (_devicesLock)
            _discoveredDevices.Clear();

        try
        {
            _nsdManager = (NsdManager?)_context.GetSystemService(Context.NsdService);
            if (_nsdManager is null) return;

            _discoveryListener = new DiscoveryListener(_nsdManager, info =>
            {
                var host = info.Host?.HostAddress;
                if (string.IsNullOrWhiteSpace(host)) return;
                var port = info.Port > 0 ? info.Port : 8009;
                var friendly = ExtractFriendlyName(info);

                lock (_devicesLock)
                {
                    _discoveredDevices.RemoveAll(d => d.Host == host && d.Port == port);
                    _discoveredDevices.Add(new CastDeviceInfo(friendly, host, port));
                }
                onUpdated();
            });

            _nsdManager.DiscoverServices(CastServiceType, NsdProtocol.DnsSd, _discoveryListener);
        }
        catch
        {
            // Ignore discovery failures; manual IP & system cast remain available.
        }
    }

    private void StopDiscovery()
    {
        if (_nsdManager is not null && _discoveryListener is not null)
        {
            try { _nsdManager.StopServiceDiscovery(_discoveryListener); } catch { }
        }
        _discoveryListener = null;
    }

    private static string ExtractFriendlyName(NsdServiceInfo info)
    {
        try
        {
            var attrs = info.Attributes;
            if (attrs is not null && attrs.TryGetValue("fn", out var fnBytes) && fnBytes is { Length: > 0 })
                return Encoding.UTF8.GetString(fnBytes);
        }
        catch { }
        return info.ServiceName ?? info.Host?.HostAddress ?? "Cast-Gerät";
    }

    private sealed class DiscoveryListener : Java.Lang.Object, NsdManager.IDiscoveryListener
    {
        private readonly NsdManager _nsd;
        private readonly Action<NsdServiceInfo> _onResolved;
        private readonly object _resolveLock = new();
        private readonly Queue<NsdServiceInfo> _pendingResolves = new();
        private bool _isResolving;

        public DiscoveryListener(NsdManager nsd, Action<NsdServiceInfo> onResolved)
        {
            _nsd = nsd;
            _onResolved = onResolved;
        }

        public void OnDiscoveryStarted(string? regType) { }
        public void OnDiscoveryStopped(string? serviceType) { }
        public void OnStartDiscoveryFailed(string? serviceType, NsdFailure errorCode) { }
        public void OnStopDiscoveryFailed(string? serviceType, NsdFailure errorCode) { }

        public void OnServiceFound(NsdServiceInfo? service)
        {
            if (service is null) return;
            lock (_resolveLock)
            {
                _pendingResolves.Enqueue(service);
                if (_isResolving)
                    return;
                _isResolving = true;
            }
            ResolveNext();
        }

        private void ResolveNext()
        {
            NsdServiceInfo? next;
            lock (_resolveLock)
            {
                if (_pendingResolves.Count == 0)
                {
                    _isResolving = false;
                    return;
                }
                next = _pendingResolves.Dequeue();
            }

            try
            {
#pragma warning disable CA1422
                _nsd.ResolveService(next, new ResolveListener(info =>
                {
                    _onResolved(info);
                    ResolveNext();
                }, ResolveNext));
#pragma warning restore CA1422
            }
            catch
            {
                ResolveNext();
            }
        }

        public void OnServiceLost(NsdServiceInfo? service) { }
    }

    private sealed class ResolveListener : Java.Lang.Object, NsdManager.IResolveListener
    {
        private readonly Action<NsdServiceInfo> _onResolved;
        private readonly Action _onFailed;
        public ResolveListener(Action<NsdServiceInfo> onResolved, Action onFailed)
        {
            _onResolved = onResolved;
            _onFailed = onFailed;
        }
        public void OnResolveFailed(NsdServiceInfo? serviceInfo, NsdFailure errorCode) => _onFailed();
        public void OnServiceResolved(NsdServiceInfo? serviceInfo)
        {
            if (serviceInfo is not null)
                _onResolved(serviceInfo);
            else
                _onFailed();
        }
    }
}
