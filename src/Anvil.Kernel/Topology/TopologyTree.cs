using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace Anvil.Kernel.Topology;

/// <summary>单节点启停状态变更事件参数。</summary>
public readonly record struct TopologyNodeEnabledChangedEventArgs(
    TopologyNode TargetNode,
    bool IsSelfEnabled,
    bool IsEnabled,
    ImmutableArray<TopologyNode> EffectiveChangedNodes);

/// <summary>项目物理拓扑树（结构锁定，单节点可动态启停）。</summary>
public sealed class TopologyTree
{
    // 保护启停状态更新；持锁时不调用外部回调。
    private readonly Lock _stateLock = new();
    private readonly int[] _countsByLevel;
    private readonly int[] _enabledCountsByLevel;
    private readonly ImmutableArray<TopologyLevel> _activeLevels;
    private readonly byte _activeLevelsMask;
    private int _enabledNodeCount;

    public static TopologyTree Empty { get; } = new TopologyBuilder().Build();

    internal TopologyTree(
        TopologyMiddleLevels middleLevels,
        TopologyNode root,
        int[] countsByLevel,
        int[] enabledCountsByLevel)
    {
        MiddleLevels = middleLevels;
        _activeLevels = middleLevels.GetActiveLevels();
        _activeLevelsMask = middleLevels.GetActiveLevelsMask();
        Root = root;
        _countsByLevel = countsByLevel;
        _enabledCountsByLevel = enabledCountsByLevel;

        var total = 0;
        var totalEnabled = 0;
        for (var i = 0; i < countsByLevel.Length; i++)
        {
            total += countsByLevel[i];
            totalEnabled += enabledCountsByLevel[i];
        }

        TotalNodeCount = total;
        _enabledNodeCount = totalEnabled;
    }

    public TopologyNode Root { get; }
    public TopologyMiddleLevels MiddleLevels { get; }
    public ImmutableArray<TopologyLevel> ActiveLevels => _activeLevels;
    public int TotalNodeCount { get; }
    public int EnabledNodeCount => Volatile.Read(ref _enabledNodeCount);

    /// <summary>物理节点启停状态变化后在锁外触发。</summary>
    public event Action<TopologyTree, TopologyNodeEnabledChangedEventArgs>? NodeEnabledChanged;

    public bool IsLevelEnabled(TopologyLevel level)
    {
        TopologyRules.EnsureDefined(level, nameof(level));
        return (_activeLevelsMask & (1 << (int)level)) != 0;
    }

    public int GetNodeCount(TopologyLevel level)
    {
        TopologyRules.EnsureDefined(level, nameof(level));
        return _countsByLevel[(int)level];
    }

    public int GetEnabledNodeCount(TopologyLevel level)
    {
        TopologyRules.EnsureDefined(level, nameof(level));
        return Volatile.Read(ref _enabledCountsByLevel[(int)level]);
    }

    public bool Contains(TopologyAddress address) => TryGetNode(address, out _);

    /// <summary>按寻址坐标直接定位节点。</summary>
    public bool TryGetNode(TopologyAddress address, [NotNullWhen(true)] out TopologyNode? node)
    {
        var targetLevel = address.Level;
        var maskUpToTarget = (byte)((1 << ((int)targetLevel + 1)) - 1);

        if ((_activeLevelsMask & (1 << (int)targetLevel)) == 0
            || address.PresentLevelsMask != (byte)(_activeLevelsMask & maskUpToTarget))
        {
            node = null;
            return false;
        }

        var current = Root;
        for (var i = 1; i < _activeLevels.Length; i++)
        {
            var activeLevel = _activeLevels[i];
            if (activeLevel > targetLevel)
            {
                break;
            }

            if (!current.TryGetChild(address.GetIndexAt(activeLevel), out current))
            {
                node = null;
                return false;
            }
        }

        node = current;
        return true;
    }

    public TopologyNode GetNode(TopologyAddress address) =>
        TryGetNode(address, out var node)
            ? node
            : throw new KeyNotFoundException($"Topology node '{address}' does not exist in this tree.");

    /// <summary>切换单个物理节点启停状态并级联更新子树。</summary>
    public bool SetNodeEnabled(TopologyAddress address, bool enabled)
    {
        if (!address.Level.CanDisableNode())
        {
            throw new InvalidOperationException(
                $"Node '{address}' at level '{address.Level}' cannot be enabled or disabled.");
        }

        var target = GetNode(address);
        TopologyNodeEnabledChangedEventArgs eventArgs;

        lock (_stateLock)
        {
            if (target.SelfEnabledInternal == enabled)
            {
                return false;
            }

            target.SelfEnabledInternal = enabled;
            var newEffective = enabled && target.Parent!.EffectiveEnabledInternal;
            var changedNodes = UpdateSubtreeEffectiveState(target, newEffective);
            eventArgs = new TopologyNodeEnabledChangedEventArgs(target, enabled, newEffective, changedNodes);
        }

        NodeEnabledChanged?.Invoke(this, eventArgs);
        return true;
    }

    public IEnumerable<TopologyNode> GetAllNodes(bool enabledOnly = false)
    {
        yield return Root;
        foreach (var descendant in Root.GetDescendants(targetLevel: null, enabledOnly))
        {
            yield return descendant;
        }
    }

    public IEnumerable<TopologyNode> GetNodes(TopologyLevel level, bool enabledOnly = false)
    {
        TopologyRules.EnsureDefined(level, nameof(level));
        if (!IsLevelEnabled(level))
        {
            return [];
        }

        return level == TopologyLevel.Project ? [Root] : Root.GetDescendants(level, enabledOnly);
    }

    public IEnumerable<TopologyNode> GetDescendants(
        TopologyAddress rootAddress,
        TopologyLevel? targetLevel = null,
        bool enabledOnly = false) =>
        GetNode(rootAddress).GetDescendants(targetLevel, enabledOnly);

    public IEnumerable<TopologyNode> GetAncestors(TopologyAddress address) =>
        GetNode(address).GetAncestors();

    /// <summary>构建全六层规则阵列拓扑树。</summary>
    public static TopologyTree CreateUniform(
        int cabinets,
        int layersPerCabinet = 0,
        int slotsPerLayer = 0,
        int fixturesPerSlot = 0,
        int productsPerFixture = 0) =>
        TopologyBuilder.CreateUniform(
            TopologyMiddleLevels.All,
            cabinets,
            layersPerCabinet,
            slotsPerLayer,
            fixturesPerSlot,
            productsPerFixture);

    /// <summary>按指定的中间层裁剪配置构建规则阵列拓扑树。</summary>
    public static TopologyTree CreateUniform(
        TopologyMiddleLevels middleLevels,
        params ReadOnlySpan<int> countsPerChildLevel) =>
        TopologyBuilder.CreateUniform(middleLevels, countsPerChildLevel);

    private ImmutableArray<TopologyNode> UpdateSubtreeEffectiveState(TopologyNode target, bool newEffective)
    {
        if (target.EffectiveEnabledInternal == newEffective)
        {
            return ImmutableArray<TopologyNode>.Empty;
        }

        var changedBuilder = ImmutableArray.CreateBuilder<TopologyNode>();
        if (newEffective)
        {
            EnableSubtreeBottomUp(target, changedBuilder);
        }
        else
        {
            DisableSubtreeTopDown(target, changedBuilder);
        }

        return changedBuilder.ToImmutable();
    }

    private void EnableSubtreeBottomUp(TopologyNode node, ImmutableArray<TopologyNode>.Builder changed)
    {
        changed.Add(node);
        foreach (var child in node.Children)
        {
            if (child.SelfEnabledInternal)
            {
                EnableSubtreeBottomUp(child, changed);
            }
        }

        // 自底向上暴露启用状态，避免无锁剪枝看到半截子树。
        node.EffectiveEnabledInternal = true;
        AddEnabledCount(node.Level, 1);
    }

    private void DisableSubtreeTopDown(TopologyNode node, ImmutableArray<TopologyNode>.Builder changed)
    {
        // 自顶向下先置禁用，无锁遍历立即跳过整棵子树。
        node.EffectiveEnabledInternal = false;
        AddEnabledCount(node.Level, -1);
        changed.Add(node);

        foreach (var child in node.Children)
        {
            if (child.EffectiveEnabledInternal)
            {
                DisableSubtreeTopDown(child, changed);
            }
        }
    }

    private void AddEnabledCount(TopologyLevel level, int delta)
    {
        var levelIndex = (int)level;
        Volatile.Write(ref _enabledCountsByLevel[levelIndex], _enabledCountsByLevel[levelIndex] + delta);
        Volatile.Write(ref _enabledNodeCount, _enabledNodeCount + delta);
    }
}
