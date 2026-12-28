using System.Buffers.Binary;

namespace TranslatorLab.App.Tests;

public sealed class ProcessorCacheTopologyTests
{
    private const int MiB = 1024 * 1024;

    private static byte[] Cache(byte level, int bytes, ulong mask, int type = 0,
        ushort groups = 1, ushort group = 0, int size = 56)
    {
        var record = new byte[size];
        BinaryPrimitives.WriteInt32LittleEndian(record, 2);
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(4), size);
        record[8] = level;
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(12), bytes);
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(16), type);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(38), groups);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(40), mask);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(48), group);
        return record;
    }

    [Fact]
    public void PrivateL2AndSharedL3AreCountedOnce()
    {
        byte[] records = [
            .. Cache(1, 48 * 1024, 3, type: 2),
            .. Cache(2, MiB, 3, size: 64),
            .. Cache(2, MiB, 12),
            .. Cache(3, 96 * MiB, 15),
            .. Cache(3, MiB, 15, type: 1)
        ];
        Assert.Equal(new ProcessorCacheTopology(MiB, 96 * MiB),
            ProcessorCacheTopology.ReadSingleGroup(records, 15));
    }

    [Theory]
    [InlineData(15, 1, 32)]
    [InlineData(9, 1, 32)]
    [InlineData(3, 2, 96)]
    [InlineData(4, 1, 32)]
    [InlineData(0, 0, 0)]
    public void UnequalDomainsUseOnlyTheSmallestReachableCache(int mask, int l2, int l3)
    {
        byte[] records = [
            .. Cache(3, 32 * MiB, 12),
            .. Cache(2, 2 * MiB, 3),
            .. Cache(3, 96 * MiB, 3),
            .. Cache(2, MiB, 12)
        ];
        Assert.Equal(new ProcessorCacheTopology(l2 * MiB, l3 * MiB),
            ProcessorCacheTopology.ReadSingleGroup(records, (ulong)mask));
    }

    [Fact]
    public void LegacyMasksAndTheHighestLogicalProcessorAreSupported()
    {
        const ulong high = 1UL << 63;
        var cache = Cache(2, MiB, high, type: 2, groups: 0);
        Assert.Equal(new ProcessorCacheTopology(MiB, 0),
            ProcessorCacheTopology.ReadSingleGroup(cache, high));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void MissingCoverageOrInvalidCapacityDisablesOnlyThatLevel(int unknown)
    {
        byte[] partial = [.. Cache(2, MiB, 15), .. Cache(3, 96 * MiB, 3)];
        byte[] invalid = [.. partial, .. Cache(3, unknown, 12)];
        Assert.Equal(new ProcessorCacheTopology(MiB, 0),
            ProcessorCacheTopology.ReadSingleGroup(partial, 15));
        Assert.Equal(new ProcessorCacheTopology(MiB, 0),
            ProcessorCacheTopology.ReadSingleGroup(invalid, 15));
    }

    [Fact]
    public void MalformedRecordsAndAmbiguousGroupsFallBack()
    {
        var cache = Cache(3, 96 * MiB, 3);
        foreach (int bytes in new[] { -1, 0, 55, 57, int.MaxValue })
        {
            var broken = (byte[])cache.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(broken.AsSpan(4), bytes);
            Assert.Equal(default, ProcessorCacheTopology.ReadSingleGroup(broken, 3));
        }
        Assert.Equal(default, ProcessorCacheTopology.ReadSingleGroup([], 3));
        Assert.Equal(default, ProcessorCacheTopology.ReadSingleGroup([.. cache, 2], 3));
        Assert.Equal(default, ProcessorCacheTopology.ReadSingleGroup(Cache(3, MiB, 3, groups: 2), 3));
        Assert.Equal(default, ProcessorCacheTopology.ReadSingleGroup(Cache(3, MiB, 3, group: 1), 3));
        cache[0] = 0;
        Assert.Equal(default, ProcessorCacheTopology.ReadSingleGroup(cache, 3));
    }

    [Fact]
    public void NativeProbeIsStableAndCanFallBackOnUnknownHardware()
    {
        var topology = ProcessorCacheTopology.Current;
        Assert.True(topology.L2Bytes >= 0 && topology.L3Bytes >= 0);
        Assert.Equal(topology, ProcessorCacheTopology.Current);
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            Assert.Equal(default, topology);
    }
}
