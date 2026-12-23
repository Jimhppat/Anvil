using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Anvil.Kernel.Topology;

/// <summary>拓扑节点寻址坐标（适配全部中间层裁剪组合）。</summary>
public readonly record struct TopologyAddress : IComparable<TopologyAddress>, ISpanParsable<TopologyAddress>
{
    private readonly TopologyLevel _level;
    private readonly byte _cabinet;
    private readonly byte _layer;
    private readonly byte _slot;
    private readonly byte _fixture;
    private readonly byte _product;

    internal TopologyAddress(
        TopologyLevel level, byte cabinet, byte layer, byte slot, byte fixture, byte product)
    {
        _level = level;
        _cabinet = cabinet;
        _layer = layer;
        _slot = slot;
        _fixture = fixture;
        _product = product;
    }

    public static TopologyAddress Root => default;
    public TopologyLevel Level => _level;
    public bool IsRoot => _level == TopologyLevel.Project;
    public byte Cabinet => _cabinet;
    public byte Layer => _layer;
    public byte Slot => _slot;
    public byte Fixture => _fixture;
    public byte Product => _product;

    /// <summary>当前层级物理序号（1~128），根节点为 0。</summary>
    public byte Index => GetIndexAt(_level);

    /// <summary>父节点坐标（自动跳过被裁剪的中间层）。</summary>
    public TopologyAddress? Parent => _level switch
    {
        TopologyLevel.Project => null,
        TopologyLevel.Cabinet => Root,
        TopologyLevel.Layer => CreateFromValidated(_cabinet, 0, 0, 0, 0),
        TopologyLevel.Slot => CreateFromValidated(_cabinet, _layer, 0, 0, 0),
        TopologyLevel.Fixture => CreateFromValidated(_cabinet, _layer, _slot, 0, 0),
        TopologyLevel.Product => CreateFromValidated(_cabinet, _layer, _slot, _fixture, 0),
        _ => null,
    };

    internal byte PresentLevelsMask =>
        (byte)((1 << (int)TopologyLevel.Project)
            | (_cabinet != 0 ? 1 << (int)TopologyLevel.Cabinet : 0)
            | (_layer != 0 ? 1 << (int)TopologyLevel.Layer : 0)
            | (_slot != 0 ? 1 << (int)TopologyLevel.Slot : 0)
            | (_fixture != 0 ? 1 << (int)TopologyLevel.Fixture : 0)
            | (_product != 0 ? 1 << (int)TopologyLevel.Product : 0));

    // 40 位打包键，整数比较序等于树的前序遍历序。
    private ulong PackedKey =>
        ((ulong)_cabinet << 32)
        | ((ulong)_layer << 24)
        | ((ulong)_slot << 16)
        | ((ulong)_fixture << 8)
        | _product;

    /// <summary>按裁剪层级组合创建坐标（省略层传 0）。</summary>
    public static TopologyAddress Create(
        byte cabinet = 0,
        byte layer = 0,
        byte slot = 0,
        byte fixture = 0,
        byte product = 0)
    {
        TopologyRules.EnsureOptionalIndex(cabinet, nameof(cabinet));
        TopologyRules.EnsureOptionalIndex(layer, nameof(layer));
        TopologyRules.EnsureOptionalIndex(slot, nameof(slot));
        TopologyRules.EnsureOptionalIndex(fixture, nameof(fixture));
        TopologyRules.EnsureOptionalIndex(product, nameof(product));

        return CreateFromValidated(cabinet, layer, slot, fixture, product);
    }

    public static TopologyAddress ForCabinet(byte cabinet)
    {
        TopologyRules.EnsureValidIndex(cabinet, nameof(cabinet));
        return new TopologyAddress(TopologyLevel.Cabinet, cabinet, 0, 0, 0, 0);
    }

    public static TopologyAddress ForLayer(byte cabinet, byte layer)
    {
        TopologyRules.EnsureValidIndex(cabinet, nameof(cabinet));
        TopologyRules.EnsureValidIndex(layer, nameof(layer));
        return new TopologyAddress(TopologyLevel.Layer, cabinet, layer, 0, 0, 0);
    }

    public static TopologyAddress ForSlot(byte cabinet, byte layer, byte slot)
    {
        TopologyRules.EnsureValidIndex(cabinet, nameof(cabinet));
        TopologyRules.EnsureValidIndex(layer, nameof(layer));
        TopologyRules.EnsureValidIndex(slot, nameof(slot));
        return new TopologyAddress(TopologyLevel.Slot, cabinet, layer, slot, 0, 0);
    }

    public static TopologyAddress ForFixture(byte cabinet, byte layer, byte slot, byte fixture)
    {
        TopologyRules.EnsureValidIndex(cabinet, nameof(cabinet));
        TopologyRules.EnsureValidIndex(layer, nameof(layer));
        TopologyRules.EnsureValidIndex(slot, nameof(slot));
        TopologyRules.EnsureValidIndex(fixture, nameof(fixture));
        return new TopologyAddress(TopologyLevel.Fixture, cabinet, layer, slot, fixture, 0);
    }

    /// <summary>四层全禁用时直挂项目的产品位坐标。</summary>
    public static TopologyAddress ForProduct(byte product)
    {
        TopologyRules.EnsureValidIndex(product, nameof(product));
        return new TopologyAddress(TopologyLevel.Product, 0, 0, 0, 0, product);
    }

    public static TopologyAddress ForProduct(byte cabinet, byte layer, byte slot, byte fixture, byte product)
    {
        TopologyRules.EnsureValidIndex(cabinet, nameof(cabinet));
        TopologyRules.EnsureValidIndex(layer, nameof(layer));
        TopologyRules.EnsureValidIndex(slot, nameof(slot));
        TopologyRules.EnsureValidIndex(fixture, nameof(fixture));
        TopologyRules.EnsureValidIndex(product, nameof(product));
        return new TopologyAddress(TopologyLevel.Product, cabinet, layer, slot, fixture, product);
    }

    /// <summary>生成指定更深层级的子节点坐标。</summary>
    public TopologyAddress Child(TopologyLevel childLevel, byte index)
    {
        TopologyRules.EnsureDefined(childLevel, nameof(childLevel));
        if (childLevel <= _level)
        {
            throw new InvalidOperationException($"无法在坐标 {this}（层级 {_level}）下创建 {childLevel} 子节点。");
        }

        TopologyRules.EnsureValidIndex(index, nameof(index));
        return childLevel switch
        {
            TopologyLevel.Cabinet => new TopologyAddress(TopologyLevel.Cabinet, index, 0, 0, 0, 0),
            TopologyLevel.Layer => new TopologyAddress(TopologyLevel.Layer, _cabinet, index, 0, 0, 0),
            TopologyLevel.Slot => new TopologyAddress(TopologyLevel.Slot, _cabinet, _layer, index, 0, 0),
            TopologyLevel.Fixture => new TopologyAddress(TopologyLevel.Fixture, _cabinet, _layer, _slot, index, 0),
            TopologyLevel.Product => new TopologyAddress(TopologyLevel.Product, _cabinet, _layer, _slot, _fixture, index),
            _ => throw new InvalidOperationException($"不支持的子节点层级：{childLevel}。"),
        };
    }

    public bool HasLevel(TopologyLevel level)
    {
        TopologyRules.EnsureDefined(level, nameof(level));
        return level == TopologyLevel.Project || GetIndexAt(level) != 0;
    }

    /// <summary>校验坐标是否符合指定的中间层裁剪配置。</summary>
    public bool MatchesLevels(TopologyMiddleLevels middleLevels)
    {
        TopologyRules.EnsureValidMiddleLevels(middleLevels);
        var activeMask = middleLevels.GetActiveLevelsMask();
        var maskUpToSelf = (byte)((1 << ((int)_level + 1)) - 1);
        return (activeMask & (1 << (int)_level)) != 0
            && PresentLevelsMask == (byte)(activeMask & maskUpToSelf);
    }

    public byte GetIndexAt(TopologyLevel level)
    {
        TopologyRules.EnsureDefined(level, nameof(level));
        return level switch
        {
            TopologyLevel.Project => 0,
            TopologyLevel.Cabinet => _cabinet,
            TopologyLevel.Layer => _layer,
            TopologyLevel.Slot => _slot,
            TopologyLevel.Fixture => _fixture,
            TopologyLevel.Product => _product,
            _ => 0,
        };
    }

    public bool TryGetAncestor(TopologyLevel level, out TopologyAddress ancestor)
    {
        TopologyRules.EnsureDefined(level, nameof(level));
        if (level == TopologyLevel.Project)
        {
            ancestor = Root;
            return true;
        }

        if (level > _level || GetIndexAt(level) == 0)
        {
            ancestor = default;
            return false;
        }

        ancestor = level switch
        {
            TopologyLevel.Cabinet => new TopologyAddress(TopologyLevel.Cabinet, _cabinet, 0, 0, 0, 0),
            TopologyLevel.Layer => new TopologyAddress(TopologyLevel.Layer, _cabinet, _layer, 0, 0, 0),
            TopologyLevel.Slot => new TopologyAddress(TopologyLevel.Slot, _cabinet, _layer, _slot, 0, 0),
            TopologyLevel.Fixture => new TopologyAddress(TopologyLevel.Fixture, _cabinet, _layer, _slot, _fixture, 0),
            TopologyLevel.Product => this,
            _ => default,
        };
        return true;
    }

    public TopologyAddress GetAncestor(TopologyLevel level)
    {
        TopologyRules.EnsureDefined(level, nameof(level));
        if (level > _level)
        {
            throw new ArgumentOutOfRangeException(nameof(level), level, $"坐标 {this} 无法获取更深层级 {level} 的祖先。");
        }

        return TryGetAncestor(level, out var ancestor)
            ? ancestor
            : throw new InvalidOperationException($"坐标 {this} 不包含已裁剪的层级 {level}。");
    }

    public bool IsAncestorOf(TopologyAddress other)
    {
        if (_level >= other._level)
        {
            return false;
        }

        if (_level == TopologyLevel.Project)
        {
            return true;
        }

        var shift = (5 - (int)_level) * 8;
        return (PackedKey >> shift) == (other.PackedKey >> shift);
    }

    public bool IsDescendantOf(TopologyAddress other) => other.IsAncestorOf(this);

    public bool Equals(TopologyAddress other) => PackedKey == other.PackedKey;
    public override int GetHashCode() => PackedKey.GetHashCode();
    public int CompareTo(TopologyAddress other) => PackedKey.CompareTo(other.PackedKey);

    public static bool operator <(TopologyAddress left, TopologyAddress right) => left.CompareTo(right) < 0;
    public static bool operator <=(TopologyAddress left, TopologyAddress right) => left.CompareTo(right) <= 0;
    public static bool operator >(TopologyAddress left, TopologyAddress right) => left.CompareTo(right) > 0;
    public static bool operator >=(TopologyAddress left, TopologyAddress right) => left.CompareTo(right) >= 0;

    public override string ToString() => TopologyAddressFormat.Format(this);

    public static TopologyAddress Parse(string s) => Parse(s, CultureInfo.InvariantCulture);

    public static TopologyAddress Parse(string s, IFormatProvider? provider)
    {
        ArgumentNullException.ThrowIfNull(s);
        return Parse(s.AsSpan(), provider);
    }

    public static TopologyAddress Parse(ReadOnlySpan<char> s, IFormatProvider? provider = null) =>
        TopologyAddressFormat.TryParse(s, out var result)
            ? result
            : throw new FormatException($"非法的拓扑寻址坐标：{s}。");

    public static bool TryParse([NotNullWhen(true)] string? s, out TopologyAddress result) =>
        TryParse(s, CultureInfo.InvariantCulture, out result);

    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out TopologyAddress result)
    {
        if (s is null)
        {
            result = default;
            return false;
        }

        return TopologyAddressFormat.TryParse(s.AsSpan(), out result);
    }

    public static bool TryParse(ReadOnlySpan<char> s, out TopologyAddress result) =>
        TopologyAddressFormat.TryParse(s, out result);

    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out TopologyAddress result) =>
        TopologyAddressFormat.TryParse(s, out result);

    private static TopologyAddress CreateFromValidated(
        byte cabinet, byte layer, byte slot, byte fixture, byte product)
    {
        var level = product != 0 ? TopologyLevel.Product
            : fixture != 0 ? TopologyLevel.Fixture
            : slot != 0 ? TopologyLevel.Slot
            : layer != 0 ? TopologyLevel.Layer
            : cabinet != 0 ? TopologyLevel.Cabinet
            : TopologyLevel.Project;

        return new TopologyAddress(level, cabinet, layer, slot, fixture, product);
    }
}
