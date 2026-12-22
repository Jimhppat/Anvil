using System.Collections.Immutable;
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
    private const int SqliteConstraintForeignKey = 787;

    private const string SelectProjectMetaSql = """
        SELECT middle_levels AS MiddleLevels,
               control_groups_created AS ControlGroupsCreated,
               (SELECT COUNT(*) FROM project_topology_nodes WHERE project_id = @Id) AS NodeCount
        FROM projects
        WHERE id = @Id;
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
        SqliteTopologyDatabase.ValidateRequiredText(projectId, nameof(projectId));
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(groups);

        var result = BuildInMemoryOrThrow(projectId, tree, groups);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var meta = await connection.QuerySingleOrDefaultAsync<ProjectMetaRow>(
            new CommandDefinition(SelectProjectMetaSql, new { Id = projectId }, transaction, cancellationToken: cancellationToken))
            .ConfigureAwait(false)
            ?? throw new KeyNotFoundException(
                $"Project '{projectId}' does not exist. Create project topology before creating control groups.");

        if (meta.ControlGroupsCreated != 0)
        {
            throw new InvalidOperationException(
                $"Control groups for project '{projectId}' have already been created.");
        }

        if (meta.MiddleLevels != (int)tree.MiddleLevels || meta.NodeCount != tree.TotalNodeCount)
        {
            throw new ArgumentException(
                $"Provided TopologyTree does not match persisted topology of project '{projectId}'.",
                nameof(tree));
        }

        try
        {
            await PersistGroupsAndAllocationsAsync(
                connection,
                transaction,
                projectId,
                tree,
                result,
                cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == SqliteConstraintForeignKey)
        {
            throw new ArgumentException(
                $"Provided TopologyTree nodes do not match persisted topology of project '{projectId}'.",
                nameof(tree),
                ex);
        }

        _logger.LogInformation(
            "Created {GroupCount} static control group(s) for project {ProjectId} (assigned={Assigned}, unassigned={Unassigned}).",
            result.Groups.Length,
            projectId,
            result.GroupSet.AssignedNodeCount,
            result.GroupSet.UnassignedNodeCount);

        return result;
    }

    public async Task<ProjectControlGroups?> TryGetAsync(
        string projectId,
        TopologyTree tree,
        CancellationToken cancellationToken = default)
    {
        SqliteTopologyDatabase.ValidateRequiredText(projectId, nameof(projectId));
        ArgumentNullException.ThrowIfNull(tree);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var meta = await connection.QuerySingleOrDefaultAsync<ProjectMetaRow>(
            new CommandDefinition(SelectProjectMetaSql, new { Id = projectId }, cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        if (meta is null || meta.ControlGroupsCreated == 0)
        {
            return null;
        }

        if (meta.MiddleLevels != (int)tree.MiddleLevels || meta.NodeCount != tree.TotalNodeCount)
        {
            throw new ArgumentException(
                $"Provided TopologyTree does not match persisted topology of project '{projectId}'.",
                nameof(tree));
        }

        var groupRows = (await connection.QueryAsync<StoredControlGroupRow>(
            new CommandDefinition(SelectGroupsSql, new { ProjectId = projectId }, cancellationToken: cancellationToken))
            .ConfigureAwait(false)).AsList();

        var allocationRows = (await connection.QueryAsync<StoredNodeAllocationRow>(
            new CommandDefinition(SelectAllocationsSql, new { ProjectId = projectId }, cancellationToken: cancellationToken))
            .ConfigureAwait(false)).AsList();

        return ControlGroupSetRebuilder.Rebuild(projectId, tree, groupRows, allocationRows);
    }

    public async Task<ProjectControlGroups> GetAsync(
        string projectId,
        TopologyTree tree,
        CancellationToken cancellationToken = default) =>
        await TryGetAsync(projectId, tree, cancellationToken).ConfigureAwait(false)
        ?? throw new KeyNotFoundException(
            $"Control groups for project '{projectId}' do not exist.");

    private static ProjectControlGroups BuildInMemoryOrThrow(
        string projectId,
        TopologyTree tree,
        IReadOnlyList<Anvil.Application.Topology.ControlGroupDefinition> groups)
    {
        if (groups.Count == 0)
        {
            throw new ArgumentException(
                "At least one control group is required to commit control group allocation.",
                nameof(groups));
        }

        var builder = new ControlGroupSetBuilder(tree);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalizedNames = new string[groups.Count];

        for (var i = 0; i < groups.Count; i++)
        {
            var def = groups[i] ?? throw new ArgumentException("Group definition cannot be null.", nameof(groups));
            SqliteTopologyDatabase.ValidateRequiredText(def.Id, nameof(groups));
            SqliteTopologyDatabase.ValidateRequiredText(def.Name, nameof(groups));
            ArgumentNullException.ThrowIfNull(def.AssignedNodes, nameof(groups));

            var trimmedName = def.Name.Trim();
            if (!seenNames.Add(trimmedName))
            {
                throw new InvalidOperationException(
                    $"Control group name '{trimmedName}' already exists in project '{projectId}'.");
            }

            normalizedNames[i] = trimmedName;
            builder.AddGroup(def.Id, def.AssignedNodes);
        }

        var groupSet = builder.Build();
        var projectGroups = ImmutableArray.CreateBuilder<Anvil.Application.Topology.ProjectControlGroup>(groups.Count);
        for (var i = 0; i < groups.Count; i++)
        {
            var def = groups[i];
            projectGroups.Add(new Anvil.Application.Topology.ProjectControlGroup(
                def.Id,
                normalizedNames[i],
                groupSet.GetGroup(def.Id)));
        }

        return new Anvil.Application.Topology.ProjectControlGroups(projectId, projectGroups.MoveToImmutable(), groupSet);
    }

    private static async Task PersistGroupsAndAllocationsAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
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
        public int NodeCount { get; init; }
    }

    private sealed record InsertGroupParameter(string ProjectId, string Id, string Name, int SortOrder);

    private sealed record InsertAllocationParameter(
        string ProjectId,
        string Address,
        string AllocationKind,
        string? GroupId);
}
