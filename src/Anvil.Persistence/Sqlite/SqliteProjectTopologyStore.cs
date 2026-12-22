using Anvil.Application.Topology;
using Anvil.Kernel.Topology;
using Anvil.Persistence.Topology;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Anvil.Persistence.Sqlite;

/// <summary>基于 SQLite + Dapper 的项目静态拓扑仓储。</summary>
public sealed class SqliteProjectTopologyStore : IProjectTopologyStore
{
    private const int SqliteConstraintPrimaryKey = 1555;
    private const int SqliteConstraintUnique = 2067;

    private const string InsertProjectSql = """
        INSERT INTO projects (id, name, middle_levels)
        VALUES (@Id, @Name, @MiddleLevels);
        """;

    private const string InsertNodeSql = """
        INSERT INTO project_topology_nodes (project_id, address, parent_address, level, local_index)
        VALUES (@ProjectId, @Address, @ParentAddress, @Level, @LocalIndex);
        """;

    private const string SelectProjectSql = """
        SELECT id AS Id, name AS Name, middle_levels AS MiddleLevels
        FROM projects
        WHERE id = @Id;
        """;

    private const string SelectNodesSql = """
        SELECT address AS Address,
               parent_address AS ParentAddress,
               level AS Level,
               local_index AS LocalIndex
        FROM project_topology_nodes
        WHERE project_id = @ProjectId
        ORDER BY level, local_index;
        """;

    private readonly SqliteTopologyDatabase _database;
    private readonly ILogger _logger;

    public SqliteProjectTopologyStore(SqliteTopologyDatabase database, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
        _logger = logger ?? database.Logger;
    }

    public async Task CreateAsync(
        string id,
        string name,
        TopologyTree tree,
        CancellationToken cancellationToken = default)
    {
        var normalizedId = SqliteTopologyDatabase.NormalizeRequiredText(id, nameof(id));
        var normalizedName = SqliteTopologyDatabase.NormalizeRequiredText(name, nameof(name));
        ArgumentNullException.ThrowIfNull(tree);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = SqliteTopologyDatabase.BeginWriteTransaction(connection);

        try
        {
            await connection.ExecuteAsync(
                new CommandDefinition(
                    InsertProjectSql,
                    new { Id = normalizedId, Name = normalizedName, MiddleLevels = (int)tree.MiddleLevels },
                    transaction,
                    cancellationToken: cancellationToken))
                .ConfigureAwait(false);

            var nodeRows = BuildNodeParameters(normalizedId, tree);
            await connection.ExecuteAsync(
                new CommandDefinition(
                    InsertNodeSql,
                    nodeRows,
                    transaction,
                    cancellationToken: cancellationToken))
                .ConfigureAwait(false);

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.SqliteExtendedErrorCode is SqliteConstraintPrimaryKey or SqliteConstraintUnique)
        {
            throw new InvalidOperationException($"项目 {normalizedId} 已存在。", ex);
        }

        _logger.LogInformation(
            "已创建项目 {ProjectId}（{Name}）的静态拓扑，共 {NodeCount} 个节点。",
            normalizedId,
            normalizedName,
            tree.TotalNodeCount);
    }

    public async Task<ProjectTopology?> TryGetAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        var normalizedId = SqliteTopologyDatabase.NormalizeRequiredText(id, nameof(id));

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var project = await connection.QuerySingleOrDefaultAsync<StoredProjectRow>(
            new CommandDefinition(SelectProjectSql, new { Id = normalizedId }, cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        if (project is null)
        {
            return null;
        }

        var nodeRows = (await connection.QueryAsync<StoredTopologyNodeRow>(
            new CommandDefinition(SelectNodesSql, new { ProjectId = normalizedId }, cancellationToken: cancellationToken))
            .ConfigureAwait(false)).AsList();

        var tree = TopologyTreeRebuilder.Rebuild(project.Id, project.MiddleLevels, nodeRows);
        return new ProjectTopology(project.Id, project.Name, tree);
    }

    public async Task<ProjectTopology> GetAsync(
        string id,
        CancellationToken cancellationToken = default) =>
        await TryGetAsync(id, cancellationToken).ConfigureAwait(false)
        ?? throw new KeyNotFoundException($"项目 {id.Trim()} 不存在。");

    public async Task<IReadOnlyList<ProjectListItem>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await connection.QueryAsync<StoredListProjectRow>(
            new CommandDefinition(
                """
                SELECT id AS Id,
                       name AS Name,
                       middle_levels AS MiddleLevels,
                       control_groups_created AS ControlGroupsCreated
                FROM projects
                ORDER BY id;
                """,
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        var list = new List<ProjectListItem>();
        foreach (var row in rows)
        {
            var middleLevels = (TopologyMiddleLevels)row.MiddleLevels;
            if (row.MiddleLevels is < 0 or > 15 || !TopologyRules.IsValidMiddleLevels(middleLevels))
            {
                throw new InvalidDataException($"项目 {row.Id} 的 middle_levels 值 {row.MiddleLevels} 非法。");
            }

            list.Add(new ProjectListItem(
                row.Id,
                row.Name,
                middleLevels,
                row.ControlGroupsCreated != 0));
        }

        return list;
    }

    public async Task<bool> DeleteAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        var normalizedId = SqliteTopologyDatabase.NormalizeRequiredText(id, nameof(id));

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var affected = await connection.ExecuteAsync(
            new CommandDefinition(
                "DELETE FROM projects WHERE id = @Id;",
                new { Id = normalizedId },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        if (affected > 0)
        {
            _logger.LogInformation("已删除项目 {ProjectId} 及其全部拓扑数据。", normalizedId);
            return true;
        }

        return false;
    }

    private static List<InsertNodeParameter> BuildNodeParameters(string projectId, TopologyTree tree)
    {
        var list = new List<InsertNodeParameter>(tree.TotalNodeCount);
        foreach (var node in tree.GetAllNodes())
        {
            list.Add(new InsertNodeParameter(
                projectId,
                node.Address.ToString(),
                node.Parent?.Address.ToString(),
                (int)node.Level,
                node.Index));
        }

        return list;
    }

    private sealed class StoredProjectRow
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public int MiddleLevels { get; init; }
    }

    private sealed class StoredListProjectRow
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public int MiddleLevels { get; init; }
        public int ControlGroupsCreated { get; init; }
    }

    private sealed record InsertNodeParameter(
        string ProjectId,
        string Address,
        string? ParentAddress,
        int Level,
        int LocalIndex);
}
