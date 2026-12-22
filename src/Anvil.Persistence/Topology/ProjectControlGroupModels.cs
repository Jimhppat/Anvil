using Anvil.Application.Topology;
using Anvil.Kernel.Topology;

namespace Anvil.Persistence.Topology;

/// <summary>项目静态控制组仓储（须在项目拓扑创建后一次性写入）。</summary>
public interface IProjectControlGroupStore
{
    Task<ProjectControlGroups> CreateAsync(
        string projectId,
        TopologyTree tree,
        IReadOnlyList<ControlGroupDefinition> groups,
        CancellationToken cancellationToken = default);

    Task<ProjectControlGroups?> TryGetAsync(
        string projectId,
        TopologyTree tree,
        CancellationToken cancellationToken = default);

    Task<ProjectControlGroups> GetAsync(
        string projectId,
        TopologyTree tree,
        CancellationToken cancellationToken = default);
}
