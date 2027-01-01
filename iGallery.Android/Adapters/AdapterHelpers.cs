namespace iGallery.Android.Adapters;

public static class AdapterHelpers
{
    public static readonly Java.Lang.String PayloadSelection = new("selection");
    public static readonly Java.Lang.String PayloadSyncState = new("sync_state");
    public static readonly Java.Lang.String PayloadFavorite = new("favorite");

    /// <summary>
    /// Deterministic 64-bit FNV-1a hash for collision-resistant RecyclerView stable IDs.
    /// </summary>
    public static long ComputeStableId64(string? key)
    {
        if (string.IsNullOrEmpty(key)) return 0L;
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;

        var hash = offsetBasis;
        foreach (var ch in key)
        {
            var c = char.ToLowerInvariant(ch);
            hash ^= (byte)(c & 0xFF);
            hash *= prime;
            hash ^= (byte)((c >> 8) & 0xFF);
            hash *= prime;
        }
        return unchecked((long)hash);
    }
}
