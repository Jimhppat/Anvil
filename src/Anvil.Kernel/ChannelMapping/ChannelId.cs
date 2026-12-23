namespace Anvil.Kernel.ChannelMapping;

/// <summary>通道映射静态约束规则。</summary>
public static class ChannelMappingRules
{
    public const int MaxChannelsPerNode = 256;
}

/// <summary>核心层使用的不透明逻辑通道标识。</summary>
public readonly record struct ChannelId : IComparable<ChannelId>
{
    private readonly string? _value;

    public ChannelId(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        _value = value.Trim();
    }

    public string Value => _value ?? string.Empty;

    public bool IsEmpty => string.IsNullOrEmpty(_value);

    public bool Equals(ChannelId other) =>
        string.Equals(Value, other.Value, StringComparison.Ordinal);

    public override int GetHashCode() =>
        StringComparer.Ordinal.GetHashCode(Value);

    public int CompareTo(ChannelId other) =>
        StringComparer.Ordinal.Compare(Value, other.Value);

    public static bool operator <(ChannelId left, ChannelId right) => left.CompareTo(right) < 0;
    public static bool operator <=(ChannelId left, ChannelId right) => left.CompareTo(right) <= 0;
    public static bool operator >(ChannelId left, ChannelId right) => left.CompareTo(right) > 0;
    public static bool operator >=(ChannelId left, ChannelId right) => left.CompareTo(right) >= 0;

    public override string ToString() => Value;

    internal static void EnsureNotEmpty(ChannelId channelId, string paramName)
    {
        if (channelId.IsEmpty)
        {
            throw new ArgumentException("通道标识不能为空。", paramName);
        }
    }
}
