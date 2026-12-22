using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace Anvil.Kernel.Topology;

/// <summary>纯静态不可变的项目物理拓扑树。</summary>
public sealed class TopologyTree
{
    private readonly int[] _countsByLevel;
    private readonly ImmutableArray<TopologyLevel> _activeLevels;
    private readonly byte _activeLevelsMask;
    private readonly TopologyNode[] _nodesByFlatIndex;

    public static TopologyTree Empty { get; } = new TopologyBuilder().Build();

    internal TopologyTree(
        TopologyMiddleLevels middleLevels,
        TopologyNode root,
        int[] countsByLevel,
        TopologyNode[] nodesByFlatIndex)
    {
        MiddleLevels = middleLevels;
        _activeLevels = middleLevels.GetActiveLevels();
        _activeLevelsMask = middleLevels.GetActiveLevelsMask();
        Root = root;
        _countsByLevel = countsByLevel;
        _nodesByFlatIndex = nodesByFlatIndex;
        TotalNodeCount = nodesByFlatIndex.Length;
    }

    public TopologyNode Root { get; }
    public TopologyMiddleLevels MiddleLevels { get; }
    public ImmutableArray<TopologyLevel> ActiveLevels => _activeLevels;
    public int TotalNodeCount { get; }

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

    public IEnumerable<TopologyNode> GetAllNodes() => _nodesByFlatIndex;

    public IEnumerable<TopologyNode> GetNodes(TopologyLevel level)
    {
        TopologyRules.EnsureDefined(level, nameof(level));
        if (!IsLevelEnabled(level))
        {
            return [];
        }

        return level == TopologyLevel.Project ? [Root] : Root.GetDescendants(level);
    }

    public IEnumerable<TopologyNode> GetDescendants(
        TopologyAddress rootAddress,
        TopologyLevel? targetLevel = null) =>
        GetNode(rootAddress).GetDescendants(targetLevel);

    public IEnumerable<TopologyNode> GetAncestors(TopologyAddress address) =>
        GetNode(address).GetAncestors();

    internal bool OwnsNode(TopologyNode node) =>
        (uint)node.FlatIndex < (uint)_nodesByFlatIndex.Length
        && ReferenceEquals(_nodesByFlatIndex[node.FlatIndex], node);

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
}
