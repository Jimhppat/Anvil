using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Anvil.Kernel.Topology;

/// <summary>单节点启停状态变更事件参数。</summary>
public readonly record struct TopologyStateChangedEventArgs(
    TopologyNode TargetNode,
    bool IsSelfEnabled,
    bool IsEnabled,
    ImmutableArray<TopologyNode> EffectiveChangedNodes);

/// <summary>基于静态拓扑树的单节点动态启停状态（线程安全）。</summary>
public sealed class TopologyState
{
    // 保护启停状态修改；持锁时不调用外部事件回调。
    private readonly Lock _gate = new();
    private readonly ILogger _logger;
    private readonly bool[] _selfEnabled;
    private readonly bool[] _effectiveEnabled;
    private readonly SortedSet<TopologyAddress> _selfDisabled = [];
    private readonly int[] _enabledCountsByLevel = new int[TopologyRules.LevelCount];
    private int _enabledNodeCount;

    public TopologyState(
        TopologyTree tree,
        IEnumerable<TopologyAddress>? initialDisabled = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(tree);
        Tree = tree;
        _logger = logger ?? NullLogger.Instance;

        var total = tree.TotalNodeCount;
        _selfEnabled = new bool[total];
        _effectiveEnabled = new bool[total];
        Array.Fill(_selfEnabled, true);

        if (initialDisabled is not null)
        {
            ApplyInitialDisabled(initialDisabled);
        }

        InitializeEffectiveTree(tree.Root, parentEffective: true);
    }

    public TopologyTree Tree { get; }

    public int EnabledNodeCount => Volatile.Read(ref _enabledNodeCount);

    public int SelfDisabledCount { get { lock (_gate) { return _selfDisabled.Count; } } }

    /// <summary>物理节点启停状态变化后在锁外触发。</summary>
    public event Action<TopologyState, TopologyStateChangedEventArgs>? StateChanged;

    public int GetEnabledNodeCount(TopologyLevel level)
    {
        TopologyRules.EnsureDefined(level, nameof(level));
        return Volatile.Read(ref _enabledCountsByLevel[(int)level]);
    }

    public bool IsSelfEnabled(TopologyNode node) =>
        Volatile.Read(ref _selfEnabled[EnsureOwnedNode(node).FlatIndex]);

    public bool IsSelfEnabled(TopologyAddress address) =>
        Volatile.Read(ref _selfEnabled[Tree.GetNode(address).FlatIndex]);

    public bool IsEnabled(TopologyNode node) =>
        Volatile.Read(ref _effectiveEnabled[EnsureOwnedNode(node).FlatIndex]);

    public bool IsEnabled(TopologyAddress address) =>
        Volatile.Read(ref _effectiveEnabled[Tree.GetNode(address).FlatIndex]);

    /// <summary>导出当前所有自身被禁用的节点坐标（按前序排列）。</summary>
    public ImmutableArray<TopologyAddress> GetSelfDisabledAddresses()
    {
        lock (_gate)
        {
            return [.. _selfDisabled];
        }
    }

    /// <summary>手动切换单个物理节点的启用或禁用状态。</summary>
    public bool SetEnabled(TopologyAddress address, bool enabled)
    {
        if (!address.Level.CanDisableNode())
        {
            throw new InvalidOperationException(
                $"Node '{address}' at level '{address.Level}' cannot be enabled or disabled.");
        }

        var target = Tree.GetNode(address);
        TopologyStateChangedEventArgs eventArgs;

        lock (_gate)
        {
            if (_selfEnabled[target.FlatIndex] == enabled)
            {
                return false;
            }

            Volatile.Write(ref _selfEnabled[target.FlatIndex], enabled);
            if (enabled)
            {
                _selfDisabled.Remove(address);
            }
            else
            {
                _selfDisabled.Add(address);
            }

            var parentEffective = _effectiveEnabled[target.Parent!.FlatIndex];
            var newEffective = enabled && parentEffective;
            var changedNodes = UpdateSubtreeEffectiveState(target, newEffective);
            eventArgs = new TopologyStateChangedEventArgs(target, enabled, newEffective, changedNodes);
        }

        _logger.LogInformation(
            "Topology node {Address} self-enabled={SelfEnabled}, effective={Effective}, cascaded={CascadedCount}.",
            address,
            enabled,
            eventArgs.IsEnabled,
            eventArgs.EffectiveChangedNodes.Length);

        StateChanged?.Invoke(this, eventArgs);
        return true;
    }

    public IEnumerable<TopologyNode> GetEnabledAllNodes()
    {
        yield return Tree.Root;
        foreach (var descendant in EnumerateEnabledDescendants(Tree.Root, targetLevel: null))
        {
            yield return descendant;
        }
    }

    public IEnumerable<TopologyNode> GetEnabledNodes(TopologyLevel level)
    {
        TopologyRules.EnsureDefined(level, nameof(level));
        if (!Tree.IsLevelEnabled(level))
        {
            return [];
        }

        return level == TopologyLevel.Project
            ? [Tree.Root]
            : EnumerateEnabledDescendants(Tree.Root, level);
    }

    public IEnumerable<TopologyNode> GetEnabledDescendants(
        TopologyAddress rootAddress,
        TopologyLevel? targetLevel = null)
    {
        var root = Tree.GetNode(rootAddress);
        if (targetLevel.HasValue)
        {
            TopologyRules.EnsureDefined(targetLevel.Value, nameof(targetLevel));
            if (targetLevel.Value <= root.Level)
            {
                return [];
            }
        }

        return EnumerateEnabledDescendants(root, targetLevel);
    }

    private void ApplyInitialDisabled(IEnumerable<TopologyAddress> initialDisabled)
    {
        foreach (var address in initialDisabled)
        {
            if (!address.Level.CanDisableNode())
            {
                throw new InvalidOperationException(
                    $"Node '{address}' at level '{address.Level}' cannot be disabled.");
            }

            var node = Tree.GetNode(address);
            _selfEnabled[node.FlatIndex] = false;
            _selfDisabled.Add(address);
        }
    }

    private void InitializeEffectiveTree(TopologyNode node, bool parentEffective)
    {
        var effective = parentEffective && _selfEnabled[node.FlatIndex];
        _effectiveEnabled[node.FlatIndex] = effective;
        if (effective)
        {
            _enabledCountsByLevel[(int)node.Level]++;
            _enabledNodeCount++;
        }

        foreach (var child in node.Children)
        {
            InitializeEffectiveTree(child, effective);
        }
    }

    private ImmutableArray<TopologyNode> UpdateSubtreeEffectiveState(TopologyNode target, bool newEffective)
    {
        if (_effectiveEnabled[target.FlatIndex] == newEffective)
        {
            return ImmutableArray<TopologyNode>.Empty;
        }

        var changed = ImmutableArray.CreateBuilder<TopologyNode>();
        if (newEffective)
        {
            EnableSubtreeBottomUp(target, changed);
        }
        else
        {
            DisableSubtreeTopDown(target, changed);
        }

        return changed.ToImmutable();
    }

    private void EnableSubtreeBottomUp(TopologyNode node, ImmutableArray<TopologyNode>.Builder changed)
    {
        changed.Add(node);
        foreach (var child in node.Children)
        {
            if (_selfEnabled[child.FlatIndex])
            {
                EnableSubtreeBottomUp(child, changed);
            }
        }

        // 自底向上暴露启用状态，避免无锁剪枝看到半截子树。
        Volatile.Write(ref _effectiveEnabled[node.FlatIndex], true);
        AddEnabledCount(node.Level, 1);
    }

    private void DisableSubtreeTopDown(TopologyNode node, ImmutableArray<TopologyNode>.Builder changed)
    {
        // 自顶向下先置禁用，无锁遍历立即跳过整棵子树。
        Volatile.Write(ref _effectiveEnabled[node.FlatIndex], false);
        AddEnabledCount(node.Level, -1);
        changed.Add(node);

        foreach (var child in node.Children)
        {
            if (_effectiveEnabled[child.FlatIndex])
            {
                DisableSubtreeTopDown(child, changed);
            }
        }
    }

    private void AddEnabledCount(TopologyLevel level, int delta)
    {
        var idx = (int)level;
        Volatile.Write(ref _enabledCountsByLevel[idx], _enabledCountsByLevel[idx] + delta);
        Volatile.Write(ref _enabledNodeCount, _enabledNodeCount + delta);
    }

    private IEnumerable<TopologyNode> EnumerateEnabledDescendants(
        TopologyNode node,
        TopologyLevel? targetLevel)
    {
        if (!Volatile.Read(ref _effectiveEnabled[node.FlatIndex]))
        {
            yield break;
        }

        foreach (var child in node.Children)
        {
            if (!Volatile.Read(ref _effectiveEnabled[child.FlatIndex]))
            {
                continue;
            }

            foreach (var item in VisitEnabledChild(child, targetLevel))
            {
                yield return item;
            }
        }
    }

    private IEnumerable<TopologyNode> VisitEnabledChild(TopologyNode child, TopologyLevel? targetLevel)
    {
        if (!targetLevel.HasValue)
        {
            yield return child;
            foreach (var item in EnumerateEnabledDescendants(child, null))
                yield return item;
            yield break;
        }

        if (child.Level == targetLevel.Value)
        {
            yield return child;
            yield break;
        }

        if (child.Level < targetLevel.Value && child.Children.Length > 0)
        {
            foreach (var item in EnumerateEnabledDescendants(child, targetLevel))
                yield return item;
        }
    }

    private TopologyNode EnsureOwnedNode(TopologyNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return Tree.OwnsNode(node)
            ? node
            : throw new ArgumentException("Node does not belong to this TopologyState's tree.", nameof(node));
    }
}
