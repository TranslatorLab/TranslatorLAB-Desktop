using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace TranslatorLab.App;

/// <summary>Capacity of one data or unified cache per level. Zero means unknown.</summary>
internal readonly record struct ProcessorCacheTopology(int L2Bytes, int L3Bytes)
{
    private const int RelationCache = 2;
    private const int CacheUnified = 0;
    private const int CacheData = 2;

    internal static ProcessorCacheTopology Current { get; } = Detect();

    private static ProcessorCacheTopology Detect()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) return default;
        try
        {
            // A single process mask cannot describe scheduling across Windows groups.
            if (GetActiveProcessorGroupCount() != 1 ||
                !GetProcessAffinityMask(GetCurrentProcess(), out var allowed, out var active) ||
                allowed == 0 || (allowed & active) != allowed) return default;

            const int InsufficientBuffer = 122;
            uint bytes = 0;
            if (GetLogicalProcessorInformationEx(RelationCache, null, ref bytes) ||
                Marshal.GetLastPInvokeError() != InsufficientBuffer || bytes is 0 or > 1024 * 1024)
                return default;

            var buffer = new byte[bytes];
            if (!GetLogicalProcessorInformationEx(RelationCache, buffer, ref bytes) || bytes > buffer.Length)
                return default;
            return ReadSingleGroup(buffer.AsSpan(0, (int)bytes), allowed);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException
                                      or BadImageFormatException)
        {
            return default;
        }
    }

    internal static ProcessorCacheTopology ReadSingleGroup(ReadOnlySpan<byte> records, ulong allowed)
    {
        if (allowed == 0) return default;
        ulong l2Mask = 0, l3Mask = 0;
        int l2 = int.MaxValue, l3 = int.MaxValue;
        while (!records.IsEmpty)
        {
            // Win64 SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX has an 8-byte header,
            // then CACHE_RELATIONSHIP with GROUP_AFFINITY at offset 32 of its payload.
            const int MinimumRecordSize = 8 + 32 + 16;
            if (records.Length < MinimumRecordSize ||
                BinaryPrimitives.ReadInt32LittleEndian(records) != RelationCache) return default;
            var size = BinaryPrimitives.ReadInt32LittleEndian(records[4..]);
            if (size < MinimumRecordSize || size > records.Length) return default;
            var cache = records[8..size];
            records = records[size..];

            var level = cache[0];
            var type = BinaryPrimitives.ReadInt32LittleEndian(cache[8..]);
            if (level is not (2 or 3) || type is not (CacheUnified or CacheData)) continue;

            // Older systems report a single mask with GroupCount reserved (zero).
            if (BinaryPrimitives.ReadUInt16LittleEndian(cache[30..]) > 1 ||
                BinaryPrimitives.ReadUInt16LittleEndian(cache[40..]) != 0) return default;
            var mask = BinaryPrimitives.ReadUInt64LittleEndian(cache[32..]) & allowed;
            if (mask == 0) continue;

            // A worker can migrate between CCDs. Only count the smallest domain
            // available across the allowed processors, independently for L2 and L3.
            var capacity = Math.Max(0, BinaryPrimitives.ReadInt32LittleEndian(cache[4..]));
            if (level == 2)
            {
                l2Mask |= mask;
                l2 = Math.Min(l2, capacity);
            }
            else
            {
                l3Mask |= mask;
                l3 = Math.Min(l3, capacity);
            }
        }
        return new(l2Mask == allowed ? l2 : 0, l3Mask == allowed ? l3 : 0);
    }

    [DllImport("kernel32.dll")]
    private static extern ushort GetActiveProcessorGroupCount();

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessAffinityMask(nint process, out nuint processMask, out nuint systemMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(int relationship, [Out] byte[]? data, ref uint bytes);
}
