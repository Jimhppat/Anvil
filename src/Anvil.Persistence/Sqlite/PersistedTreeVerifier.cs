using System.Data.Common;
using Anvil.Kernel.Topology;
using Dapper;
using Microsoft.Data.Sqlite;

namespace Anvil.Persistence.Sqlite;

/// <summary>校验内存拓扑树与持久化项目节点表一致。</summary>
internal static class PersistedTreeVerifier
{
    private const string SelectNodeAddressesSql = """
        SELECT address
        FROM project_topology_nodes
        WHERE project_id = @ProjectId;
        """;

    internal static async Task VerifyAsync(
        SqliteConnection connection,
        DbTransaction? transaction,
        string projectId,
        int persistedMiddleLevels,
        TopologyTree tree,
        CancellationToken cancellationToken)
    {
        if (persistedMiddleLevels != (int)tree.MiddleLevels)
        {
            throw new ArgumentException($"传入的拓扑树与项目 {projectId} 已持久化的拓扑结构不一致。", nameof(tree));
        }

        var storedAddresses = (await connection.QueryAsync<string>(
            new CommandDefinition(
                SelectNodeAddressesSql,
                new { ProjectId = projectId },
                transaction,
                cancellationToken: cancellationToken))
            .ConfigureAwait(false)).AsList();

        if (storedAddresses.Count != tree.TotalNodeCount)
        {
            throw new ArgumentException($"传入的拓扑树与项目 {projectId} 已持久化的节点总数不一致。", nameof(tree));
        }

        foreach (var rawAddress in storedAddresses)
        {
            if (!TopologyAddress.TryParse(rawAddress, out var parsed))
            {
                throw new InvalidDataException($"项目 {projectId} 包含非法节点坐标 {rawAddress}。");
            }

            if (!tree.Contains(parsed))
            {
                throw new ArgumentException(
                    $"传入的拓扑树缺少项目 {projectId} 已持久化的节点 {parsed}。",
                    nameof(tree));
            }
        }
    }
}
