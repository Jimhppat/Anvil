using System.Data;
using Anvil.Kernel.Topology;
using Dapper;

namespace Anvil.Persistence.Sqlite;

/// <summary>TopologyAddress 的文本映射处理器。</summary>
internal sealed class TopologyAddressTypeHandler : SqlMapper.TypeHandler<TopologyAddress>
{
    private static int _registered;

    internal static TopologyAddressTypeHandler Instance { get; } = new();

    internal static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 0)
        {
            SqlMapper.AddTypeHandler(Instance);
        }
    }

    public override void SetValue(IDbDataParameter parameter, TopologyAddress value)
    {
        parameter.DbType = DbType.String;
        parameter.Value = value.ToString();
    }

    public override TopologyAddress Parse(object value)
    {
        if (value is string text && TopologyAddress.TryParse(text, out var address))
        {
            return address;
        }

        throw new InvalidDataException($"Invalid topology address '{value}' in database.");
    }
}
