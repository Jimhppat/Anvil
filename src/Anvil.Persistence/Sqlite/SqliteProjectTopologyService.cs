using Anvil.Application.Topology;
using Anvil.Kernel.Topology;
using Anvil.Persistence.Topology;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Anvil.Persistence.Sqlite;

/// <summary>面向 UI 层的项目拓扑与控制组总门面 SQLite 实现。</summary>
public sealed class SqliteProjectTopologyService : IProjectTopologyService
{
    private readonly IProjectTopologyStore _projectStore;
    private readonly IProjectControlGroupStore _groupStore;
    private readonly ITopologyStateStore _stateStore;
    private readonly ILogger _logger;

    public SqliteProjectTopologyService(SqliteTopologyDatabase database, ILogger? logger = null)
        : this(
            new SqliteProjectTopologyStore(database, logger),
            new SqliteProjectControlGroupStore(database, logger),
            new SqliteTopologyStateStore(database, logger),
            logger ?? database?.Logger)
    {
    }

    public SqliteProjectTopologyService(
        IProjectTopologyStore projectStore,
        IProjectControlGroupStore groupStore,
        ITopologyStateStore stateStore,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(projectStore);
        ArgumentNullException.ThrowIfNull(groupStore);
        ArgumentNullException.ThrowIfNull(stateStore);

        _projectStore = projectStore;
        _groupStore = groupStore;
        _stateStore = stateStore;
        _logger = logger ?? NullLogger.Instance;
    }

    public Task<IReadOnlyList<ProjectListItem>> ListProjectsAsync(
        CancellationToken cancellationToken = default) =>
        _projectStore.ListAsync(cancellationToken);

    public async Task<ProjectWorkspace> CreateProjectAsync(
        string name,
        TopologyTree tree,
        string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        var trimmedName = SqliteTopologyDatabase.NormalizeRequiredText(name, nameof(name));
        ArgumentNullException.ThrowIfNull(tree);

        var resolvedId = projectId is null
            ? Guid.CreateVersion7().ToString()
            : SqliteTopologyDatabase.NormalizeRequiredText(projectId, nameof(projectId));

        await _projectStore.CreateAsync(resolvedId, trimmedName, tree, cancellationToken)
            .ConfigureAwait(false);

        var initialState = new TopologyState(tree, logger: _logger);
        return new ProjectWorkspace(resolvedId, trimmedName, tree, initialState);
    }

    public async Task<ProjectWorkspace> OpenProjectAsync(
        string projectId,
        CancellationToken cancellationToken = default)
    {
        var normalizedId = SqliteTopologyDatabase.NormalizeRequiredText(projectId, nameof(projectId));

        var project = await _projectStore.GetAsync(normalizedId, cancellationToken).ConfigureAwait(false);
        var groups = await _groupStore.TryGetAsync(project.Id, project.Tree, cancellationToken).ConfigureAwait(false);
        var state = await _stateStore.LoadStateAsync(project.Id, project.Tree, cancellationToken).ConfigureAwait(false);

        return new ProjectWorkspace(project.Id, project.Name, project.Tree, state, groups);
    }

    public ControlGroupAllocationDraft CreateAllocationDraft(ProjectWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (workspace.IsControlGroupsLocked)
        {
            throw new InvalidOperationException($"项目 {workspace.Id} 的控制组已锁定，不可再次编辑。");
        }

        return new ControlGroupAllocationDraft(workspace.Id, workspace.Tree);
    }

    public async Task<ProjectControlGroups> CommitAllocationDraftAsync(
        ProjectWorkspace workspace,
        ControlGroupAllocationDraft draft,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(draft);

        if (workspace.IsControlGroupsLocked)
        {
            throw new InvalidOperationException($"项目 {workspace.Id} 的控制组已锁定。");
        }

        if (!string.Equals(workspace.Id, draft.ProjectId, StringComparison.Ordinal)
            || !ReferenceEquals(workspace.Tree, draft.Tree))
        {
            throw new ArgumentException("传入的分配草稿不属于指定的项目工作区。", nameof(draft));
        }

        var definitions = draft.ToDefinitions();
        var committed = await _groupStore.CreateAsync(workspace.Id, workspace.Tree, definitions, cancellationToken)
            .ConfigureAwait(false);

        workspace.AttachLockedControlGroups(committed);
        draft.MarkCommitted();
        return committed;
    }

    public Task<bool> SetNodeEnabledAsync(
        ProjectWorkspace workspace,
        TopologyAddress address,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return _stateStore.SetNodeEnabledAsync(
            workspace.Id,
            workspace.State,
            address,
            enabled,
            cancellationToken);
    }

    public Task<bool> DeleteProjectAsync(
        string projectId,
        CancellationToken cancellationToken = default) =>
        _projectStore.DeleteAsync(projectId, cancellationToken);
}
