using Anvil.Kernel.Topology;
using Anvil.Persistence.Topology;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Anvil.Persistence.Sqlite;

/// <summary>基于 SQLite 的单节点动态禁用状态仓储。</summary>
public sealed class SqliteTopologyStateStore : ITopologyStateStore
{
    private const int SqliteConstraintForeignKey = 787;

    private const string InsertDisabledSql = """
        INSERT INTO project_disabled_nodes (project_id, address)
        VALUES (@ProjectId, @Address)
        ON CONFLICT(project_id, address) DO NOTHING;
        """;

    private const string DeleteDisabledSql = """
        DELETE FROM project_disabled_nodes
        WHERE project_id = @ProjectId AND address = @Address;
        """;

    private const string NodeExistsSql = """
        SELECT EXISTS(
            SELECT 1 FROM project_topology_nodes
            WHERE project_id = @ProjectId AND address = @Address
        );
        """;

    // 串行化落盘与内存同步，确保并发时两者一致。
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SqliteTopologyDatabase _database;
    private readonly ILogger _logger;

    public SqliteTopologyStateStore(SqliteTopologyDatabase database, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
        _logger = logger ?? database.Logger;
    }

    public async Task<TopologyState> LoadStateAsync(
        string projectId,
        TopologyTree tree,
        CancellationToken cancellationToken = default)
    {
        SqliteTopologyDatabase.ValidateRequiredText(projectId, nameof(projectId));
        ArgumentNullException.ThrowIfNull(tree);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var projectExists = await connection.ExecuteScalarAsync<long>(
            new CommandDefinition(
                "SELECT EXISTS(SELECT 1 FROM projects WHERE id = @Id);",
                new { Id = projectId },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        if (projectExists == 0)
        {
            throw new KeyNotFoundException($"Project '{projectId}' does not exist.");
        }

        var rawAddresses = await connection.QueryAsync<string>(
            new CommandDefinition(
                "SELECT address FROM project_disabled_nodes WHERE project_id = @ProjectId ORDER BY address;",
                new { ProjectId = projectId },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        var disabled = ParseValidatedDisabledAddresses(projectId, tree, rawAddresses);
        return new TopologyState(tree, disabled, _logger);
    }

    public async Task<bool> SetNodeEnabledAsync(
        string projectId,
        TopologyState state,
        TopologyAddress address,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        SqliteTopologyDatabase.ValidateRequiredText(projectId, nameof(projectId));
        ArgumentNullException.ThrowIfNull(state);

        if (!address.Level.CanDisableNode())
        {
            throw new InvalidOperationException(
                $"Node '{address}' at level '{address.Level}' cannot be enabled or disabled.");
        }

        if (!state.Tree.Contains(address))
        {
            throw new KeyNotFoundException($"Node '{address}' does not exist in topology tree.");
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await PersistNodeStateAsync(projectId, address, enabled, cancellationToken).ConfigureAwait(false);
            return state.SetEnabled(address, enabled);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task PersistNodeStateAsync(
        string projectId,
        TopologyAddress address,
        bool enabled,
        CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var parameters = new { ProjectId = projectId, Address = address };

        if (!enabled)
        {
            try
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(InsertDisabledSql, parameters, cancellationToken: cancellationToken))
                    .ConfigureAwait(false);
            }
            catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == SqliteConstraintForeignKey)
            {
                throw new KeyNotFoundException(
                    $"Node '{address}' does not exist in persisted project '{projectId}'.",
                    ex);
            }

            return;
        }

        var deleted = await connection.ExecuteAsync(
            new CommandDefinition(DeleteDisabledSql, parameters, cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        if (deleted == 0)
        {
            var exists = await connection.ExecuteScalarAsync<long>(
                new CommandDefinition(NodeExistsSql, parameters, cancellationToken: cancellationToken))
                .ConfigureAwait(false);

            if (exists == 0)
            {
                throw new KeyNotFoundException(
                    $"Node '{address}' does not exist in persisted project '{projectId}'.");
            }
        }
    }

    private static List<TopologyAddress> ParseValidatedDisabledAddresses(
        string projectId,
        TopologyTree tree,
        IEnumerable<string> rawAddresses)
    {
        var list = new List<TopologyAddress>();
        foreach (var raw in rawAddresses)
        {
            if (!TopologyAddress.TryParse(raw, out var address)
                || !address.Level.CanDisableNode()
                || !tree.Contains(address))
            {
                throw new InvalidDataException(
                    $"Project '{projectId}' contains invalid disabled node address '{raw}'.");
            }

            list.Add(address);
        }

        return list;
    }
}
