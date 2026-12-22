using System.Globalization;

namespace Anvil.Kernel.Topology;

/// <summary>拓扑坐标文本格式化与解析。</summary>
internal static class TopologyAddressFormat
{
    private const string RootToken = "ROOT";

    internal static string Format(TopologyAddress address)
    {
        if (address.IsRoot)
        {
            return RootToken;
        }

        Span<char> buffer = stackalloc char[24];
        var pos = 0;
        AppendSegment(buffer, ref pos, 'C', address.Cabinet);
        AppendSegment(buffer, ref pos, 'L', address.Layer);
        AppendSegment(buffer, ref pos, 'S', address.Slot);
        AppendSegment(buffer, ref pos, 'F', address.Fixture);
        AppendSegment(buffer, ref pos, 'P', address.Product);
        return new string(buffer[..pos]);
    }

    internal static bool TryParse(ReadOnlySpan<char> s, out TopologyAddress result)
    {
        result = default;
        if (s.IsEmpty)
        {
            return false;
        }

        if (s.Equals(RootToken, StringComparison.OrdinalIgnoreCase))
        {
            result = TopologyAddress.Root;
            return true;
        }

        Span<byte> indices = stackalloc byte[5];
        var remaining = s;
        var lastLevel = TopologyLevel.Project;

        while (true)
        {
            var dotIndex = remaining.IndexOf('.');
            var segment = dotIndex < 0 ? remaining : remaining[..dotIndex];

            // 各段层级必须严格递增，禁止重复或倒挂。
            if (!TryParseSegment(segment, out var level, out var index) || level <= lastLevel)
            {
                return false;
            }

            indices[(int)level - 1] = index;
            lastLevel = level;

            if (dotIndex < 0)
            {
                break;
            }

            remaining = remaining[(dotIndex + 1)..];
            if (remaining.IsEmpty)
            {
                return false;
            }
        }

        result = new TopologyAddress(lastLevel, indices[0], indices[1], indices[2], indices[3], indices[4]);
        return true;
    }

    private static void AppendSegment(Span<char> buffer, ref int pos, char prefix, byte index)
    {
        if (index == 0)
        {
            return;
        }

        if (pos > 0)
        {
            buffer[pos++] = '.';
        }

        buffer[pos++] = prefix;
        index.TryFormat(buffer[pos..], out var written, provider: CultureInfo.InvariantCulture);
        pos += written;
    }

    private static bool TryParseSegment(ReadOnlySpan<char> segment, out TopologyLevel level, out byte value)
    {
        level = default;
        value = 0;

        if (segment.Length < 2)
        {
            return false;
        }

        level = char.ToUpperInvariant(segment[0]) switch
        {
            'C' => TopologyLevel.Cabinet,
            'L' => TopologyLevel.Layer,
            'S' => TopologyLevel.Slot,
            'F' => TopologyLevel.Fixture,
            'P' => TopologyLevel.Product,
            _ => TopologyLevel.Project,
        };

        if (level == TopologyLevel.Project)
        {
            return false;
        }

        if (!byte.TryParse(segment[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            || parsed is < TopologyRules.MinIndex or > TopologyRules.MaxIndex)
        {
            return false;
        }

        value = parsed;
        return true;
    }
}
