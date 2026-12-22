using System.Collections.Immutable;
using Anvil.Kernel.Topology;

namespace Anvil.Application.Topology;

/// <summary>面向 UI 控制组分配可视化页面的交互式草稿器。</summary>
public sealed class ControlGroupAllocationDraft
{
    private readonly List<DraftMutableGroup> _groups = [];
    private readonly Dictionary<string, DraftMutableGroup> _groupsById = new(StringComparer.Ordinal);
    private readonly HashSet<string> _groupNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly DraftNodeOwnership _ownership = new();
    private readonly TopologyNode[] _allNodes;

    public ControlGroupAllocationDraft(string projectId, TopologyTree tree)
    {
        ProjectId = NormalizeRequiredText(projectId, nameof(projectId));
        ArgumentNullException.ThrowIfNull(tree);

        Tree = tree;
        _allNodes = [.. tree.GetAllNodes()];
    }

    public string ProjectId { get; }
    public TopologyTree Tree { get; }
    public bool IsCommitted { get; private set; }
    public int GroupCount => _groups.Count;

    public int AssignedNodeCount => _ownership.AssignedCount;
    public int UnassignedNodeCount => Tree.TotalNodeCount - 1 - _ownership.AssignedCount;
    public int AssignedProductCount { get; private set; }
    public int UnassignedProductCount => Tree.GetNodeCount(TopologyLevel.Product) - AssignedProductCount;

    /// <summary>草稿内任意组或节点分配变化后触发。</summary>
    public event Action<ControlGroupAllocationDraft>? Changed;

    public IReadOnlyList<DraftControlGroup> GetGroups() =>
        _groups.ConvertAll(static g => g.ToSnapshot());

    public DraftControlGroup GetGroup(string groupId) =>
        GetMutableGroup(groupId).ToSnapshot();

    /// <summary>新建草稿控制组（自动拦截空名与同项目重名）。</summary>
    public DraftControlGroup CreateGroup(string name, string? groupId = null)
    {
        EnsureEditable();
        var trimmedName = NormalizeRequiredText(name, nameof(name));
        if (_groupNames.Contains(trimmedName))
        {
            throw new InvalidOperationException($"控制组名称「{trimmedName}」已存在。");
        }

        var resolvedId = groupId is null
            ? Guid.CreateVersion7().ToString()
            : NormalizeRequiredText(groupId, nameof(groupId));

        if (_groupsById.ContainsKey(resolvedId))
        {
            throw new InvalidOperationException($"控制组标识 {resolvedId} 已存在。");
        }

        var created = new DraftMutableGroup(resolvedId, trimmedName);
        _groups.Add(created);
        _groupsById.Add(resolvedId, created);
        _groupNames.Add(trimmedName);

        Changed?.Invoke(this);
        return created.ToSnapshot();
    }

    /// <summary>修改草稿控制组名称（自动拦截空名与同项目重名）。</summary>
    public DraftControlGroup RenameGroup(string groupId, string newName)
    {
        EnsureEditable();
        var group = GetMutableGroup(groupId);
        var trimmedName = NormalizeRequiredText(newName, nameof(newName));

        if (!string.Equals(group.Name, trimmedName, StringComparison.OrdinalIgnoreCase)
            && _groupNames.Contains(trimmedName))
        {
            throw new InvalidOperationException($"控制组名称「{trimmedName}」已存在。");
        }

        _groupNames.Remove(group.Name);
        group.Name = trimmedName;
        _groupNames.Add(trimmedName);

        Changed?.Invoke(this);
        return group.ToSnapshot();
    }

    /// <summary>删除草稿控制组，并将其占用的全部节点释放回未分配。</summary>
    public bool RemoveGroup(string groupId)
    {
        EnsureEditable();
        var normalizedId = NormalizeRequiredText(groupId, nameof(groupId));
        if (!_groupsById.Remove(normalizedId, out var group))
        {
            return false;
        }

        _groups.Remove(group);
        _groupNames.Remove(group.Name);
        _ownership.ReleaseGroup(Tree, group);
        RecalculateProductCount();

        Changed?.Invoke(this);
        return true;
    }

    /// <summary>清空指定草稿控制组内已选的全部节点。</summary>
    public void ClearGroupNodes(string groupId)
    {
        EnsureEditable();
        var group = GetMutableGroup(groupId);
        if (group.Roots.Count == 0)
        {
            return;
        }

        _ownership.ReleaseGroup(Tree, group);
        group.ClearRoots();
        RecalculateProductCount();

        Changed?.Invoke(this);
    }

    /// <summary>将节点分配进草稿组（自动升级整包合并本组零散节点）。</summary>
    public bool AssignNode(string groupId, TopologyAddress address)
    {
        EnsureEditable();
        var group = GetMutableGroup(groupId);
        var targetNode = ValidatePhysicalTreeNode(address);
        _ownership.EnsureSubtreeAvailableFor(group, targetNode);

        if (_ownership.TryGetOwner(address, out var existing) && ReferenceEquals(existing, group))
        {
            return false;
        }

        // 移除本组在该父节点下原有的零散子根，升级为父节点整包分配。
        group.Roots.RemoveWhere(r => address.IsAncestorOf(r));
        group.Roots.Add(address);
        _ownership.MarkSubtree(targetNode, group);
        group.RecalculateCounts(Tree);
        RecalculateProductCount();

        Changed?.Invoke(this);
        return true;
    }

    /// <summary>取消勾选草稿组的顶层分配节点（继承子节点禁止单独抠除）。</summary>
    public bool UnassignNode(string groupId, TopologyAddress address)
    {
        EnsureEditable();
        var group = GetMutableGroup(groupId);
        var targetNode = ValidatePhysicalTreeNode(address);

        if (group.Roots.Remove(address))
        {
            _ownership.MarkSubtree(targetNode, null);
            group.RecalculateCounts(Tree);
            RecalculateProductCount();
            Changed?.Invoke(this);
            return true;
        }

        if (_ownership.TryGetOwner(address, out var existing) && ReferenceEquals(existing, group))
        {
            var inheritedRoot = DraftTreeUiProjector.FindOwningRoot(group, address);
            throw new InvalidOperationException($"节点 {address} 由父节点 {inheritedRoot} 整包继承，不能单独取消。");
        }

        return false;
    }

    /// <summary>计算单个节点在当前编辑组视角下的界面交互状态。</summary>
    public DraftNodeUiState GetNodeUiState(TopologyAddress address, string? activeGroupId = null)
    {
        var activeGroup = activeGroupId is null ? null : GetMutableGroup(activeGroupId);
        return DraftTreeUiProjector.ProjectNode(Tree.GetNode(address), _ownership, _groups, activeGroup);
    }

    /// <summary>导出整棵树所有节点在当前编辑组视角下的界面状态。</summary>
    public IReadOnlyList<DraftNodeUiState> GetTreeUiStates(string? activeGroupId = null)
    {
        var activeGroup = activeGroupId is null ? null : GetMutableGroup(activeGroupId);
        return Array.ConvertAll(
            _allNodes,
            node => DraftTreeUiProjector.ProjectNode(node, _ownership, _groups, activeGroup));
    }

    /// <summary>预览当前所有尚未分配进任何草稿组的物理节点。</summary>
    public IEnumerable<TopologyNode> GetUnassignedNodes(TopologyLevel? level = null)
    {
        if (level.HasValue)
        {
            if (level.Value == TopologyLevel.Project || !Tree.IsLevelEnabled(level.Value))
            {
                return [];
            }

            return Tree.GetNodes(level.Value).Where(n => !_ownership.IsAssigned(n.Address));
        }

        return _allNodes.Where(n => !n.IsRoot && !_ownership.IsAssigned(n.Address));
    }

    /// <summary>校验当前草稿是否满足提交锁定条件（至少一组且每组非空）。</summary>
    public DraftValidationResult Validate()
    {
        var errors = ImmutableArray.CreateBuilder<string>();
        if (_groups.Count == 0)
        {
            errors.Add("至少需要创建 1 个控制组后才能保存锁定。");
        }

        foreach (var group in _groups)
        {
            if (group.Roots.Count == 0)
            {
                errors.Add($"控制组「{group.Name}」至少需要分配 1 个物理节点。");
            }
        }

        return new DraftValidationResult(errors.Count == 0, errors.ToImmutable());
    }

    /// <summary>导出供持久化层一次性写入的控制组定义列表。</summary>
    public IReadOnlyList<ControlGroupDefinition> ToDefinitions()
    {
        var validation = Validate();
        if (!validation.CanCommit)
        {
            throw new InvalidOperationException(string.Join(" ", validation.Errors));
        }

        return _groups.ConvertAll(static g =>
            new ControlGroupDefinition(g.Id, g.Name, [.. g.Roots]));
    }

    /// <summary>持久化成功后将草稿冻结为已提交只读态。</summary>
    public void MarkCommitted()
    {
        if (IsCommitted)
        {
            return;
        }

        var validation = Validate();
        if (!validation.CanCommit)
        {
            throw new InvalidOperationException(string.Join(" ", validation.Errors));
        }

        IsCommitted = true;
    }

    private void EnsureEditable()
    {
        if (IsCommitted)
        {
            throw new InvalidOperationException("控制组分配草稿已提交锁定，不可继续修改。");
        }
    }

    private void RecalculateProductCount()
    {
        var products = 0;
        foreach (var g in _groups)
        {
            products += g.ProductCount;
        }

        AssignedProductCount = products;
    }

    private TopologyNode ValidatePhysicalTreeNode(TopologyAddress address) =>
        address.Level.IsPhysical()
            ? Tree.GetNode(address)
            : throw new InvalidOperationException("禁止将项目根节点 ROOT 分配进控制组。");

    private DraftMutableGroup GetMutableGroup(string groupId)
    {
        var normalizedId = NormalizeRequiredText(groupId, nameof(groupId));
        return _groupsById.TryGetValue(normalizedId, out var group)
            ? group
            : throw new KeyNotFoundException($"草稿控制组 {normalizedId} 不存在。");
    }

    private static string NormalizeRequiredText(string value, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);
        return value.Trim();
    }
}
