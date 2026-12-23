using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Anvil.Persistence.Sqlite;

/// <summary>SQLite 拓扑数据库连接与表结构初始化器。</summary>
public sealed class SqliteTopologyDatabase
{
    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS projects (
            id                     TEXT    NOT NULL PRIMARY KEY,
            name                   TEXT    NOT NULL,
            middle_levels          INTEGER NOT NULL CHECK (middle_levels BETWEEN 0 AND 15),
            control_groups_created INTEGER NOT NULL DEFAULT 0 CHECK (control_groups_created IN (0, 1))
        );

        CREATE TABLE IF NOT EXISTS project_topology_nodes (
            project_id     TEXT    NOT NULL,
            address        TEXT    NOT NULL,
            parent_address TEXT    NULL,
            level          INTEGER NOT NULL CHECK (level BETWEEN 0 AND 5),
            local_index    INTEGER NOT NULL CHECK (
                (level = 0 AND local_index = 0 AND parent_address IS NULL AND address = 'ROOT')
                OR (level BETWEEN 1 AND 5 AND local_index BETWEEN 1 AND 128 AND parent_address IS NOT NULL)
            ),
            PRIMARY KEY (project_id, address),
            FOREIGN KEY (project_id)
                REFERENCES projects(id) ON DELETE CASCADE,
            FOREIGN KEY (project_id, parent_address)
                REFERENCES project_topology_nodes(project_id, address) ON DELETE CASCADE
        );

        CREATE INDEX IF NOT EXISTS ix_project_topology_nodes_parent
            ON project_topology_nodes (project_id, parent_address, local_index);

        CREATE TABLE IF NOT EXISTS project_disabled_nodes (
            project_id TEXT NOT NULL,
            address    TEXT NOT NULL CHECK (address <> 'ROOT'),
            PRIMARY KEY (project_id, address),
            FOREIGN KEY (project_id, address)
                REFERENCES project_topology_nodes(project_id, address) ON DELETE CASCADE
        );

        CREATE TABLE IF NOT EXISTS project_control_groups (
            project_id TEXT    NOT NULL,
            id         TEXT    NOT NULL,
            name       TEXT    NOT NULL,
            sort_order INTEGER NOT NULL,
            PRIMARY KEY (project_id, id),
            UNIQUE (project_id, name COLLATE NOCASE),
            FOREIGN KEY (project_id)
                REFERENCES projects(id) ON DELETE CASCADE
        );

        CREATE TABLE IF NOT EXISTS project_node_allocations (
            project_id      TEXT NOT NULL,
            address         TEXT NOT NULL CHECK (address <> 'ROOT'),
            allocation_kind TEXT NOT NULL CHECK (
                allocation_kind IN ('Unassigned', 'AssignedRoot', 'AssignedInherited')
            ),
            group_id        TEXT NULL,
            CHECK (
                (allocation_kind = 'Unassigned' AND group_id IS NULL)
                OR (allocation_kind IN ('AssignedRoot', 'AssignedInherited') AND group_id IS NOT NULL)
            ),
            PRIMARY KEY (project_id, address),
            FOREIGN KEY (project_id, address)
                REFERENCES project_topology_nodes(project_id, address) ON DELETE CASCADE,
            FOREIGN KEY (project_id, group_id)
                REFERENCES project_control_groups(project_id, id) ON DELETE CASCADE
        );

        CREATE INDEX IF NOT EXISTS ix_project_node_allocations_group
            ON project_node_allocations (project_id, group_id);

        CREATE TABLE IF NOT EXISTS project_channels (
            project_id  TEXT    NOT NULL,
            id          TEXT    NOT NULL,
            name        TEXT    NOT NULL,
            kind        TEXT    NOT NULL,
            config_json TEXT    NOT NULL DEFAULT '{}',
            sort_order  INTEGER NOT NULL,
            PRIMARY KEY (project_id, id),
            UNIQUE (project_id, name COLLATE NOCASE),
            FOREIGN KEY (project_id)
                REFERENCES projects(id) ON DELETE CASCADE
        );

        CREATE TABLE IF NOT EXISTS project_channel_mappings (
            project_id TEXT    NOT NULL,
            address    TEXT    NOT NULL CHECK (address <> 'ROOT'),
            channel_id TEXT    NOT NULL,
            sort_order INTEGER NOT NULL CHECK (sort_order BETWEEN 0 AND 255),
            PRIMARY KEY (project_id, address, channel_id),
            UNIQUE (project_id, address, sort_order),
            FOREIGN KEY (project_id, address)
                REFERENCES project_topology_nodes(project_id, address) ON DELETE CASCADE,
            FOREIGN KEY (project_id, channel_id)
                REFERENCES project_channels(project_id, id) ON DELETE CASCADE
        );

        CREATE INDEX IF NOT EXISTS ix_project_channel_mappings_channel
            ON project_channel_mappings (project_id, channel_id);
        """;

    private readonly string _connectionString;
    private readonly ILogger _logger;

    public SqliteTopologyDatabase(string connectionString, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
        _logger = logger ?? NullLogger.Instance;
        TopologyAddressTypeHandler.EnsureRegistered();
    }

    internal ILogger Logger => _logger;

    /// <summary>初始化 WAL 模式及静态与动态表结构（幂等）。</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(
            new CommandDefinition("PRAGMA journal_mode = WAL;", cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        await using var transaction = BeginWriteTransaction(connection);
        await connection.ExecuteAsync(
            new CommandDefinition(SchemaSql, transaction: transaction, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("SQLite 拓扑数据库表结构初始化完成。");
    }

    /// <summary>打开已开启外键约束和忙等待超时的 SQLite 连接。</summary>
    internal async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await connection.ExecuteAsync(
                new CommandDefinition(
                    "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;",
                    cancellationToken: cancellationToken))
                .ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>开启 IMMEDIATE 写事务，避免并发升级冲突。</summary>
    internal static SqliteTransaction BeginWriteTransaction(SqliteConnection connection) =>
        connection.BeginTransaction(deferred: false);

    internal static string NormalizeRequiredText(string value, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);
        return value.Trim();
    }
}
