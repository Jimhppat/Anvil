using System.Collections.Immutable;
using Anvil.Kernel.Topology;

namespace Anvil.Application.Topology;

/// <summary>面向 UI 控制组分配可视化页面的交互式草稿器。</summary>
public sealed class ControlGroupAllocationDraft
{
    private readonly List<DraftMutableGroup> _groups = [];
    private readonly Dictionary<string, DraftMutableGroup> _groupsById = new(StringComparer.Ordinal);
    private readonly HashSet<string> _groupNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<TopologyAddress, DraftMutableGroup> _ownerByAddress = [];
    private readonly TopologyNode[] _allNodes;

    public ControlGroupAllocationDraft(string projectId, TopologyTree tree)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentNullException.ThrowIfNull(tree);

        ProjectId = projectId;
        Tree = tree;
        _allNodes = [.. tree.GetAllNodes()];
    }

    public string ProjectId { get; }
    public TopologyTree Tree { get; }
    public int GroupCount => _groups.Count;

    public int AssignedNodeCount => _ownerByAddress.Count;
    public int UnassignedNodeCount => Tree.TotalNodeCount - 1 - _ownerByAddress.Count;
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
        var trimmedName = NormalizeRequiredName(name, nameof(name));
        if (_groupNames.Contains(trimmedName))
        {
            throw new InvalidOperationException($"Control group name '{trimmedName}' already exists.");
        }

        var resolvedId = string.IsNullOrWhiteSpace(groupId)
            ? Guid.CreateVersion7().ToString()
            : groupId.Trim();

        if (_groupsById.ContainsKey(resolvedId))
        {
            throw new InvalidOperationException($"Control group id '{resolvedId}' already exists.");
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
        var group = GetMutableGroup(groupId);
        var trimmedName = NormalizeRequiredName(newName, nameof(newName));

        if (!string.Equals(group.Name, trimmedName, StringComparison.OrdinalIgnoreCase)
            && _groupNames.Contains(trimmedName))
        {
            throw new InvalidOperationException($"Control group name '{trimmedName}' already exists.");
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
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        if (!_groupsById.Remove(groupId, out var group))
        {
            return false;
        }

        _groups.Remove(group);
        _groupNames.Remove(group.Name);
        ReleaseGroupNodes(group);
        RecalculateProductCount();

        Changed?.Invoke(this);
        return true;
    }

    /// <summary>清空指定草稿控制组内已选的全部节点。</summary>
    public void ClearGroupNodes(string groupId)
    {
        var group = GetMutableGroup(groupId);
        if (group.Roots.Count == 0)
        {
            return;
        }

        ReleaseGroupNodes(group);
        group.Roots.Clear();
        group.UpdateCounts(0, 0);
        RecalculateProductCount();

        Changed?.Invoke(this);
    }

    /// <summary>将节点分配进草稿组（自动升级整包合并本组零散节点）。</summary>
    public bool AssignNode(string groupId, TopologyAddress address)
    {
        var group = GetMutableGroup(groupId);
        var targetNode = ValidatePhysicalTreeNode(address);
        EnsureSubtreeNotOwnedByOtherGroup(group, targetNode);

        if (_ownerByAddress.TryGetValue(address, out var existing) && ReferenceEquals(existing, group))
        {
            return false;
        }

        // 移除本组在该父节点下原有的零散子根，升级为父节点整包分配。
        group.Roots.RemoveWhere(r => address.IsAncestorOf(r));
        group.Roots.Add(address);
        MarkSubtreeOwner(targetNode, group);
        RecalculateGroupCounts(group);

        Changed?.Invoke(this);
        return true;
    }

    /// <summary>取消勾选草稿组的顶层分配节点（继承子节点禁止单独抠除）。</summary>
    public bool UnassignNode(string groupId, TopologyAddress address)
    {
        var group = GetMutableGroup(groupId);
        var targetNode = ValidatePhysicalTreeNode(address);

        if (group.Roots.Remove(address))
        {
            MarkSubtreeOwner(targetNode, null);
            RecalculateGroupCounts(group);
            Changed?.Invoke(this);
            return true;
        }

        if (_ownerByAddress.TryGetValue(address, out var existing) && ReferenceEquals(existing, group))
        {
            var inheritedRoot = DraftTreeUiProjector.FindOwningRoot(group, address);
            throw new InvalidOperationException(
                $"Node '{address}' is inherited from '{inheritedRoot}' and cannot be unassigned individually.");
        }

        return false;
    }

    /// <summary>计算单个节点在当前编辑组视角下的界面交互状态。</summary>
    public DraftNodeUiState GetNodeUiState(TopologyAddress address, string? activeGroupId = null)
    {
        var activeGroup = activeGroupId is null ? null : GetMutableGroup(activeGroupId);
        return DraftTreeUiProjector.ProjectNode(Tree.GetNode(address), _ownerByAddress, _groups, activeGroup);
    }

    /// <summary>导出整棵树所有节点在当前编辑组视角下的界面状态。</summary>
    public IReadOnlyList<DraftNodeUiState> GetTreeUiStates(string? activeGroupId = null)
    {
        var activeGroup = activeGroupId is null ? null : GetMutableGroup(activeGroupId);
        return Array.ConvertAll(
            _allNodes,
            node => DraftTreeUiProjector.ProjectNode(node, _ownerByAddress, _groups, activeGroup));
    }

    /// <summary>预览当前所有尚未分配进任何草稿组的物理节点。</summary>
    public IEnumerable<TopologyNode> GetUnassignedNodes(TopologyLevel? level = null)
    {
        if (level.HasValue)
        {
            if (!Tree.IsLevelEnabled(level.Value) || level.Value == TopologyLevel.Project)
            {
                return [];
            }

            return Tree.GetNodes(level.Value).Where(n => !_ownerByAddress.ContainsKey(n.Address));
        }

        return _allNodes.Where(n => !n.IsRoot && !_ownerByAddress.ContainsKey(n.Address));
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

    private void EnsureSubtreeNotOwnedByOtherGroup(DraftMutableGroup targetGroup, TopologyNode targetNode)
    {
        CheckSingleOwner(targetGroup, targetNode.Address, targetNode.Address);
        foreach (var descendant in targetNode.GetDescendants())
        {
            CheckSingleOwner(targetGroup, targetNode.Address, descendant.Address);
        }
    }

    private void CheckSingleOwner(DraftMutableGroup targetGroup, TopologyAddress requested, TopologyAddress address)
    {
        if (_ownerByAddress.TryGetValue(address, out var existing) && !ReferenceEquals(existing, targetGroup))
        {
            throw new InvalidOperationException(
                $"Cannot assign '{requested}' to '{targetGroup.Name}' because '{address}' belongs to '{existing.Name}'.");
        }
    }

    private void ReleaseGroupNodes(DraftMutableGroup group)
    {
        foreach (var root in group.Roots)
        {
            MarkSubtreeOwner(Tree.GetNode(root), null);
        }
    }

    private void MarkSubtreeOwner(TopologyNode rootNode, DraftMutableGroup? owner)
    {
        SetSingleOwner(rootNode.Address, owner);
        foreach (var descendant in rootNode.GetDescendants())
        {
            SetSingleOwner(descendant.Address, owner);
        }
    }

    private void SetSingleOwner(TopologyAddress address, DraftMutableGroup? owner)
    {
        if (owner is null)
            _ownerByAddress.Remove(address);
        else
            _ownerByAddress[address] = owner;
    }

    private void RecalculateGroupCounts(DraftMutableGroup group)
    {
        var total = 0;
        var products = 0;
        foreach (var root in group.Roots)
        {
            var rootNode = Tree.GetNode(root);
            total++;
            if (rootNode.Level == TopologyLevel.Product)
                products++;

            foreach (var d in rootNode.GetDescendants())
            {
                total++;
                if (d.Level == TopologyLevel.Product)
                    products++;
            }
        }

        group.UpdateCounts(total, products);
        RecalculateProductCount();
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
            : throw new InvalidOperationException("Project root node 'ROOT' cannot be assigned to a control group.");

    private DraftMutableGroup GetMutableGroup(string groupId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        return _groupsById.TryGetValue(groupId, out var group)
            ? group
            : throw new KeyNotFoundException($"Draft control group '{groupId}' does not exist.");
    }

    private static string NormalizeRequiredName(string name, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name, paramName);
        return name.Trim();
    }
}
