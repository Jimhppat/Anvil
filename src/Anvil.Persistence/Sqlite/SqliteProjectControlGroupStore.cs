using System.Data.Common;
using Anvil.Application.Topology;
using Anvil.Kernel.Topology;
using Anvil.Persistence.Topology;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Anvil.Persistence.Sqlite;

/// <summary>项目静态控制组仓储（建树后一次性写入）。</summary>
public sealed class SqliteProjectControlGroupStore : IProjectControlGroupStore
{
    private const string SelectProjectMetaSql = """
        SELECT middle_levels AS MiddleLevels,
               control_groups_created AS ControlGroupsCreated
        FROM projects
        WHERE id = @Id;
        """;

    private const string SelectNodeAddressesSql = """
        SELECT address
        FROM project_topology_nodes
        WHERE project_id = @ProjectId;
        """;

    private const string InsertGroupSql = """
        INSERT INTO project_control_groups (project_id, id, name, sort_order)
        VALUES (@ProjectId, @Id, @Name, @SortOrder);
        """;

    private const string InsertAllocationSql = """
        INSERT INTO project_node_allocations (project_id, address, allocation_kind, group_id)
        VALUES (@ProjectId, @Address, @AllocationKind, @GroupId);
        """;

    private const string MarkGroupsCreatedSql = """
        UPDATE projects
        SET control_groups_created = 1
        WHERE id = @Id;
        """;

    private const string SelectGroupsSql = """
        SELECT id AS Id, name AS Name
        FROM project_control_groups
        WHERE project_id = @ProjectId
        ORDER BY sort_order, id;
        """;

    private const string SelectAllocationsSql = """
        SELECT address AS Address,
               allocation_kind AS AllocationKind,
               group_id AS GroupId
        FROM project_node_allocations
        WHERE project_id = @ProjectId;
        """;

    private readonly SqliteTopologyDatabase _database;
    private readonly ILogger _logger;

    public SqliteProjectControlGroupStore(SqliteTopologyDatabase database, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
        _logger = logger ?? database.Logger;
    }

    public async Task<ProjectControlGroups> CreateAsync(
        string projectId,
        TopologyTree tree,
        IReadOnlyList<ControlGroupDefinition> groups,
        CancellationToken cancellationToken = default)
    {
        var normalizedProjectId = SqliteTopologyDatabase.NormalizeRequiredText(projectId, nameof(projectId));
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(groups);

        var result = ControlGroupSetRebuilder.BuildFromDefinitions(normalizedProjectId, tree, groups);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = SqliteTopologyDatabase.BeginWriteTransaction(connection);

        var meta = await connection.QuerySingleOrDefaultAsync<ProjectMetaRow>(
            new CommandDefinition(SelectProjectMetaSql, new { Id = normalizedProjectId }, transaction, cancellationToken: cancellationToken))
            .ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"项目 {normalizedProjectId} 不存在，请先创建静态拓扑树。");

        if (meta.ControlGroupsCreated != 0)
        {
            throw new InvalidOperationException($"项目 {normalizedProjectId} 的控制组已创建并锁定。");
        }

        await VerifyTreeMatchesPersistedNodesAsync(
            connection,
            transaction,
            normalizedProjectId,
            meta.MiddleLevels,
            tree,
            cancellationToken).ConfigureAwait(false);

        await PersistGroupsAndAllocationsAsync(
            connection,
            transaction,
            normalizedProjectId,
            tree,
            result,
            cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "已创建项目 {ProjectId} 的 {GroupCount} 个静态控制组（已分配={Assigned}，未分配={Unassigned}）。",
            normalizedProjectId,
            result.Groups.Length,
            result.GroupSet.AssignedNodeCount,
            result.GroupSet.UnassignedNodeCount);

        return result;
    }

    public async Task<ProjectControlGroups?> TryGetAsync(
        string projectId,
        TopologyTree tree,
        CancellationToken cancellationToken = default)
    {
        var normalizedProjectId = SqliteTopologyDatabase.NormalizeRequiredText(projectId, nameof(projectId));
        ArgumentNullException.ThrowIfNull(tree);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var meta = await connection.QuerySingleOrDefaultAsync<ProjectMetaRow>(
            new CommandDefinition(SelectProjectMetaSql, new { Id = normalizedProjectId }, cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        if (meta is null || meta.ControlGroupsCreated == 0)
        {
            return null;
        }

        await VerifyTreeMatchesPersistedNodesAsync(
            connection,
            transaction: null,
            normalizedProjectId,
            meta.MiddleLevels,
            tree,
            cancellationToken).ConfigureAwait(false);

        var groupRows = (await connection.QueryAsync<StoredControlGroupRow>(
            new CommandDefinition(SelectGroupsSql, new { ProjectId = normalizedProjectId }, cancellationToken: cancellationToken))
            .ConfigureAwait(false)).AsList();

        var allocationRows = (await connection.QueryAsync<StoredNodeAllocationRow>(
            new CommandDefinition(SelectAllocationsSql, new { ProjectId = normalizedProjectId }, cancellationToken: cancellationToken))
            .ConfigureAwait(false)).AsList();

        return ControlGroupSetRebuilder.Rebuild(normalizedProjectId, tree, groupRows, allocationRows);
    }

    public async Task<ProjectControlGroups> GetAsync(
        string projectId,
        TopologyTree tree,
        CancellationToken cancellationToken = default) =>
        await TryGetAsync(projectId, tree, cancellationToken).ConfigureAwait(false)
        ?? throw new KeyNotFoundException($"项目 {projectId.Trim()} 尚未创建静态控制组。");

    private static async Task VerifyTreeMatchesPersistedNodesAsync(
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

    private static async Task PersistGroupsAndAllocationsAsync(
        SqliteConnection connection,
        DbTransaction transaction,
        string projectId,
        TopologyTree tree,
        ProjectControlGroups built,
        CancellationToken cancellationToken)
    {
        var groupParams = new List<InsertGroupParameter>(built.Groups.Length);
        for (var i = 0; i < built.Groups.Length; i++)
        {
            var g = built.Groups[i];
            groupParams.Add(new InsertGroupParameter(projectId, g.Id, g.Name, i));
        }

        if (groupParams.Count > 0)
        {
            await connection.ExecuteAsync(
                new CommandDefinition(InsertGroupSql, groupParams, transaction, cancellationToken: cancellationToken))
                .ConfigureAwait(false);
        }

        var allocParams = new List<InsertAllocationParameter>(Math.Max(0, tree.TotalNodeCount - 1));
        foreach (var node in tree.GetAllNodes())
        {
            if (node.IsRoot)
            {
                continue;
            }

            var alloc = built.GroupSet.GetAllocation(node);
            allocParams.Add(new InsertAllocationParameter(
                projectId,
                node.Address.ToString(),
                alloc.Kind.ToString(),
                alloc.Group?.Id));
        }

        if (allocParams.Count > 0)
        {
            await connection.ExecuteAsync(
                new CommandDefinition(InsertAllocationSql, allocParams, transaction, cancellationToken: cancellationToken))
                .ConfigureAwait(false);
        }

        await connection.ExecuteAsync(
            new CommandDefinition(MarkGroupsCreatedSql, new { Id = projectId }, transaction, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    private sealed class ProjectMetaRow
    {
        public int MiddleLevels { get; init; }
        public int ControlGroupsCreated { get; init; }
    }

    private sealed record InsertGroupParameter(string ProjectId, string Id, string Name, int SortOrder);

    private sealed record InsertAllocationParameter(
        string ProjectId,
        string Address,
        string AllocationKind,
        string? GroupId);
}
