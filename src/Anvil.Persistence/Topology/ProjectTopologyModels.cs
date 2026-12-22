using Anvil.Kernel.Topology;

namespace Anvil.Persistence.Topology;

/// <summary>项目轻量摘要信息（仅含 Id 与 Name）。</summary>
public sealed record ProjectSummary(string Id, string Name);

/// <summary>项目的完整静态拓扑资源。</summary>
public sealed record ProjectTopology(string Id, string Name, TopologyTree Tree);

/// <summary>项目静态拓扑资源仓储（创建后只读，不支持修改结构）。</summary>
public interface IProjectTopologyStore
{
    Task CreateAsync(
        string id,
        string name,
        TopologyTree tree,
        CancellationToken cancellationToken = default);

    Task<ProjectTopology?> TryGetAsync(
        string id,
        CancellationToken cancellationToken = default);

    Task<ProjectTopology> GetAsync(
        string id,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ProjectSummary>> ListAsync(
        CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(
        string id,
        CancellationToken cancellationToken = default);
}

/// <summary>单节点动态禁用状态仓储（与静态拓扑表物理隔离）。</summary>
public interface ITopologyStateStore
{
    /// <summary>加载项目已持久化的禁用节点并构建动态状态。</summary>
    Task<TopologyState> LoadStateAsync(
        string projectId,
        TopologyTree tree,
        CancellationToken cancellationToken = default);

    /// <summary>持久化单节点启停变更并同步更新内存状态。</summary>
    Task<bool> SetNodeEnabledAsync(
        string projectId,
        TopologyState state,
        TopologyAddress address,
        bool enabled,
        CancellationToken cancellationToken = default);
}
