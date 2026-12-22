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
            id            TEXT    NOT NULL PRIMARY KEY,
            name          TEXT    NOT NULL,
            middle_levels INTEGER NOT NULL CHECK (middle_levels BETWEEN 0 AND 15)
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

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(
            new CommandDefinition(SchemaSql, transaction: transaction, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("SQLite topology schema initialized.");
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

    internal static void ValidateRequiredText(string value, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);
    }
}
