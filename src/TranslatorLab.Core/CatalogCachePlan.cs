namespace TranslatorLab.App;

// These are working-set targets, not hardware allocations. Keep headroom
// for the rest of the application and other users of a shared cache.
internal readonly record struct CatalogCachePlan(int Workers, int L2BlockBytes, int L3WindowBytes)
{
    private const int KiB = 1024, MiB = KiB * KiB;
    internal static CatalogCachePlan Current { get; } = Create(ProcessorCacheTopology.Current,
        Environment.ProcessorCount, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);

    internal static CatalogCachePlan Create(ProcessorCacheTopology caches, int processors, long availableBytes)
    {
        // ArrayPool and the JSON reader rent power-of-two buckets.
        int block = 64 * KiB;
        while (block < 512 * KiB && block * 2 <= caches.L2Bytes / 4) block *= 2;
        long memoryLimit = availableBytes > 0 ? availableBytes / 128 : MiB;
        int window = (int)Math.Clamp(Math.Min(caches.L3Bytes / 4, memoryLimit), MiB, 32 * MiB);
        int workers = Math.Clamp(Math.Min(processors / 2, window / (3 * MiB)), 1, 6);
        return new(workers, block, window);
    }

    // Initial capacity only. Small inputs stay small and larger ones grow
    // normally, including when the system has no usable topology information.
    internal int Capacity(int count, int bytesPerRow) =>
        Math.Min(count, Math.Max(0, L3WindowBytes / bytesPerRow));
}
