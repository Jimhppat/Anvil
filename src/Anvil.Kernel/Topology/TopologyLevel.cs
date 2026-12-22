using System.Collections.Immutable;

namespace Anvil.Kernel.Topology;

/// <summary>物理拓扑六层结构：项目根与五层物理位置。</summary>
public enum TopologyLevel : byte
{
    Project = 0,
    Cabinet = 1,
    Layer = 2,
    Slot = 3,
    Fixture = 4,
    Product = 5,
}

/// <summary>构建期可选启用的中间四层掩码。</summary>
[Flags]
public enum TopologyMiddleLevels : byte
{
    None = 0,
    Cabinet = 1 << 0,
    Layer = 1 << 1,
    Slot = 1 << 2,
    Fixture = 1 << 3,
    All = Cabinet | Layer | Slot | Fixture,
}

/// <summary>六层物理拓扑约束规则。</summary>
public static class TopologyRules
{
    public const byte MinIndex = 1;
    public const byte MaxIndex = 128;
    public const int MaxChildrenPerNode = 128;
    public const int LevelCount = 6;

    private static readonly ImmutableArray<TopologyLevel>[] ActiveLevelsCache = BuildActiveLevelsCache();

    public static bool IsDefined(TopologyLevel level) =>
        level is >= TopologyLevel.Project and <= TopologyLevel.Product;

    public static bool IsValidMiddleLevels(TopologyMiddleLevels middleLevels) =>
        (middleLevels & ~TopologyMiddleLevels.All) == 0;

    public static bool IsPhysical(this TopologyLevel level)
    {
        EnsureDefined(level);
        return level != TopologyLevel.Project;
    }

    public static bool IsOptionalMiddleLevel(this TopologyLevel level)
    {
        EnsureDefined(level);
        return level is >= TopologyLevel.Cabinet and <= TopologyLevel.Fixture;
    }

    /// <summary>单节点是否支持动态启停（五层物理节点均支持）。</summary>
    public static bool CanDisableNode(this TopologyLevel level) => level.IsPhysical();

    public static bool CanHaveChildren(this TopologyLevel level)
    {
        EnsureDefined(level);
        return level != TopologyLevel.Product;
    }

    public static int GetMaxChildren(this TopologyLevel level)
    {
        EnsureDefined(level);
        return level == TopologyLevel.Product ? 0 : MaxChildrenPerNode;
    }

    public static bool IsLevelEnabled(this TopologyMiddleLevels middleLevels, TopologyLevel level)
    {
        EnsureValidMiddleLevels(middleLevels);
        EnsureDefined(level);

        return level switch
        {
            TopologyLevel.Project => true,
            TopologyLevel.Cabinet => (middleLevels & TopologyMiddleLevels.Cabinet) != 0,
            TopologyLevel.Layer => (middleLevels & TopologyMiddleLevels.Layer) != 0,
            TopologyLevel.Slot => (middleLevels & TopologyMiddleLevels.Slot) != 0,
            TopologyLevel.Fixture => (middleLevels & TopologyMiddleLevels.Fixture) != 0,
            TopologyLevel.Product => true,
            _ => false,
        };
    }

    /// <summary>获取从根到叶的启用层级序列。</summary>
    public static ImmutableArray<TopologyLevel> GetActiveLevels(this TopologyMiddleLevels middleLevels)
    {
        EnsureValidMiddleLevels(middleLevels);
        return ActiveLevelsCache[(int)middleLevels];
    }

    internal static byte GetActiveLevelsMask(this TopologyMiddleLevels middleLevels) =>
        (byte)((1 << (int)TopologyLevel.Project)
            | ((byte)middleLevels << 1)
            | (1 << (int)TopologyLevel.Product));

    internal static void EnsureDefined(TopologyLevel level, string? paramName = null)
    {
        if (!IsDefined(level))
        {
            throw new ArgumentOutOfRangeException(
                paramName ?? nameof(level),
                level,
                $"Unknown topology level '{level}'.");
        }
    }

    internal static void EnsureValidMiddleLevels(TopologyMiddleLevels middleLevels, string? paramName = null)
    {
        if (!IsValidMiddleLevels(middleLevels))
        {
            throw new ArgumentOutOfRangeException(
                paramName ?? nameof(middleLevels),
                middleLevels,
                $"Invalid topology middle levels '{middleLevels}'.");
        }
    }

    internal static void EnsureValidIndex(byte index, string? paramName = null)
    {
        if (index is < MinIndex or > MaxIndex)
        {
            throw new ArgumentOutOfRangeException(
                paramName ?? nameof(index),
                index,
                $"Topology index must be between {MinIndex} and {MaxIndex}.");
        }
    }

    internal static void EnsureOptionalIndex(byte index, string paramName)
    {
        if (index > MaxIndex)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                index,
                $"Optional topology index must be 0 or between {MinIndex} and {MaxIndex}.");
        }
    }

    private static ImmutableArray<TopologyLevel>[] BuildActiveLevelsCache()
    {
        var cache = new ImmutableArray<TopologyLevel>[16];
        ReadOnlySpan<(TopologyMiddleLevels Flag, TopologyLevel Level)> optional =
        [
            (TopologyMiddleLevels.Cabinet, TopologyLevel.Cabinet),
            (TopologyMiddleLevels.Layer, TopologyLevel.Layer),
            (TopologyMiddleLevels.Slot, TopologyLevel.Slot),
            (TopologyMiddleLevels.Fixture, TopologyLevel.Fixture),
        ];

        for (var mask = 0; mask < cache.Length; mask++)
        {
            var flags = (TopologyMiddleLevels)mask;
            var builder = ImmutableArray.CreateBuilder<TopologyLevel>(LevelCount);
            builder.Add(TopologyLevel.Project);

            foreach (var (flag, level) in optional)
            {
                if ((flags & flag) != 0)
                {
                    builder.Add(level);
                }
            }

            builder.Add(TopologyLevel.Product);
            cache[mask] = builder.ToImmutable();
        }

        return cache;
    }
}
