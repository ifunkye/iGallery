using Android.Content;
using Android.Net;

namespace iGallery.Android.Services;

public static class NetworkHelper
{
    public static bool IsConnected(Context context)
    {
        var cm = context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;
        if (cm is null) return false;

        var active = cm.ActiveNetwork;
        if (active is null) return false;

        var caps = cm.GetNetworkCapabilities(active);
        return caps is not null && caps.HasCapability(NetCapability.Internet);
    }

    public static bool IsWifiConnected(Context context)
    {
        var cm = context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;
        if (cm is null) return false;

        var active = cm.ActiveNetwork;
        if (active is null) return false;

        var caps = cm.GetNetworkCapabilities(active);
        return caps is not null && caps.HasTransport(TransportType.Wifi);
    }
}
