using Anvil.Application.Topology;
using Anvil.Kernel.Topology;
using Anvil.Persistence.Topology;
using Microsoft.Extensions.Logging;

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
            logger ?? database?.Logger!)
    {
    }

    public SqliteProjectTopologyService(
        IProjectTopologyStore projectStore,
        IProjectControlGroupStore groupStore,
        ITopologyStateStore stateStore,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(projectStore);
        ArgumentNullException.ThrowIfNull(groupStore);
        ArgumentNullException.ThrowIfNull(stateStore);
        ArgumentNullException.ThrowIfNull(logger);

        _projectStore = projectStore;
        _groupStore = groupStore;
        _stateStore = stateStore;
        _logger = logger;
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
        SqliteTopologyDatabase.ValidateRequiredText(name, nameof(name));
        ArgumentNullException.ThrowIfNull(tree);

        var trimmedName = name.Trim();
        var resolvedId = string.IsNullOrWhiteSpace(projectId)
            ? Guid.CreateVersion7().ToString()
            : projectId.Trim();

        await _projectStore.CreateAsync(resolvedId, trimmedName, tree, cancellationToken)
            .ConfigureAwait(false);

        var initialState = new TopologyState(tree, logger: _logger);
        return new ProjectWorkspace(resolvedId, trimmedName, tree, initialState);
    }

    public async Task<ProjectWorkspace> OpenProjectAsync(
        string projectId,
        CancellationToken cancellationToken = default)
    {
        SqliteTopologyDatabase.ValidateRequiredText(projectId, nameof(projectId));

        var project = await _projectStore.GetAsync(projectId, cancellationToken).ConfigureAwait(false);
        var groups = await _groupStore.TryGetAsync(project.Id, project.Tree, cancellationToken).ConfigureAwait(false);
        var state = await _stateStore.LoadStateAsync(project.Id, project.Tree, cancellationToken).ConfigureAwait(false);

        return new ProjectWorkspace(project.Id, project.Name, project.Tree, state, groups);
    }

    public ControlGroupAllocationDraft CreateAllocationDraft(ProjectWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (workspace.IsControlGroupsLocked)
        {
            throw new InvalidOperationException(
                $"Control groups for project '{workspace.Id}' are already locked and cannot be edited.");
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
            throw new InvalidOperationException(
                $"Control groups for project '{workspace.Id}' are already locked.");
        }

        if (!string.Equals(workspace.Id, draft.ProjectId, StringComparison.Ordinal)
            || !ReferenceEquals(workspace.Tree, draft.Tree))
        {
            throw new ArgumentException("Allocation draft does not belong to the specified project workspace.", nameof(draft));
        }

        var definitions = draft.ToDefinitions();
        var committed = await _groupStore.CreateAsync(workspace.Id, workspace.Tree, definitions, cancellationToken)
            .ConfigureAwait(false);

        workspace.AttachLockedControlGroups(committed);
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
