using System.Collections.Immutable;

namespace Anvil.Kernel.Topology;

/// <summary>物理拓扑树构建器（仅构建期可裁剪中间层）。</summary>
public sealed class TopologyBuilder
{
    private readonly ImmutableArray<TopologyLevel> _activeLevels;

    public TopologyBuilder(TopologyMiddleLevels middleLevels = TopologyMiddleLevels.All)
    {
        TopologyRules.EnsureValidMiddleLevels(middleLevels, nameof(middleLevels));
        MiddleLevels = middleLevels;
        _activeLevels = middleLevels.GetActiveLevels();
        Root = new TopologyNodeBuilder(TopologyAddress.Root, _activeLevels, depth: 0, isSelfEnabled: true);
    }

    public TopologyMiddleLevels MiddleLevels { get; }
    public ImmutableArray<TopologyLevel> ActiveLevels => _activeLevels;
    public TopologyNodeBuilder Root { get; }
    public int ChildCount => Root.ChildCount;

    public TopologyNodeBuilder AddChild(bool isEnabled = true) => Root.AddChild(isEnabled);

    public TopologyBuilder AddChildren(int count, Action<TopologyNodeBuilder>? configure = null)
    {
        Root.AddChildren(count, configure);
        return this;
    }

    /// <summary>生成结构锁定的独立拓扑树。</summary>
    public TopologyTree Build()
    {
        var countsByLevel = new int[TopologyRules.LevelCount];
        var enabledCountsByLevel = new int[TopologyRules.LevelCount];
        var root = BuildNode(Root, parent: null, parentEffectiveEnabled: true, countsByLevel, enabledCountsByLevel);
        return new TopologyTree(MiddleLevels, root, countsByLevel, enabledCountsByLevel);
    }

    internal static TopologyTree CreateUniform(
        TopologyMiddleLevels middleLevels,
        params ReadOnlySpan<int> countsPerChildLevel)
    {
        TopologyRules.EnsureValidMiddleLevels(middleLevels, nameof(middleLevels));
        var activeLevels = middleLevels.GetActiveLevels();
        ValidateUniformCounts(activeLevels, countsPerChildLevel);

        if (countsPerChildLevel[0] == 0 && middleLevels == TopologyMiddleLevels.All)
        {
            return TopologyTree.Empty;
        }

        var builder = new TopologyBuilder(middleLevels);
        PopulateUniform(builder.Root, countsPerChildLevel);
        return builder.Build();
    }

    private static void ValidateUniformCounts(
        ImmutableArray<TopologyLevel> activeLevels,
        ReadOnlySpan<int> countsPerChildLevel)
    {
        var expectedDepthCount = activeLevels.Length - 1;
        if (countsPerChildLevel.Length != expectedDepthCount)
        {
            throw new ArgumentException(
                $"Expected {expectedDepthCount} child level count(s), got {countsPerChildLevel.Length}.",
                nameof(countsPerChildLevel));
        }

        for (var i = 0; i < countsPerChildLevel.Length; i++)
        {
            var count = countsPerChildLevel[i];
            if (count is < 0 or > TopologyRules.MaxChildrenPerNode)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(countsPerChildLevel),
                    count,
                    $"Count must be between 0 and {TopologyRules.MaxChildrenPerNode}.");
            }

            if (i > 0 && countsPerChildLevel[i - 1] == 0 && count > 0)
            {
                throw new ArgumentException(
                    $"Cannot specify count {count} for '{activeLevels[i + 1]}' when '{activeLevels[i]}' is 0.",
                    nameof(countsPerChildLevel));
            }
        }
    }

    private static void PopulateUniform(TopologyNodeBuilder parent, ReadOnlySpan<int> remainingCounts)
    {
        if (remainingCounts.IsEmpty || remainingCounts[0] == 0)
        {
            return;
        }

        var count = remainingCounts[0];
        var nextCounts = remainingCounts[1..];
        if (nextCounts.IsEmpty || nextCounts[0] == 0)
        {
            parent.AddChildren(count);
            return;
        }

        for (var i = 0; i < count; i++)
        {
            PopulateUniform(parent.AddChild(), nextCounts);
        }
    }

    private static TopologyNode BuildNode(
        TopologyNodeBuilder source,
        TopologyNode? parent,
        bool parentEffectiveEnabled,
        int[] countsByLevel,
        int[] enabledCountsByLevel)
    {
        var isSelfEnabled = source.IsSelfEnabled;
        var isEffectiveEnabled = parentEffectiveEnabled && isSelfEnabled;
        var levelIndex = (int)source.Level;
        countsByLevel[levelIndex]++;
        if (isEffectiveEnabled)
        {
            enabledCountsByLevel[levelIndex]++;
        }

        return new TopologyNode(source.Address, parent, isSelfEnabled, isEffectiveEnabled, current =>
        {
            var childCount = source.ChildCount;
            if (childCount == 0)
            {
                return ImmutableArray<TopologyNode>.Empty;
            }

            var children = ImmutableArray.CreateBuilder<TopologyNode>(childCount);
            for (var i = 0; i < childCount; i++)
            {
                children.Add(BuildNode(
                    source.GetChildInternal(i),
                    current,
                    isEffectiveEnabled,
                    countsByLevel,
                    enabledCountsByLevel));
            }

            return children.MoveToImmutable();
        });
    }
}

/// <summary>拓扑单个节点构建器（连续分配 1..128 物理序号）。</summary>
public sealed class TopologyNodeBuilder
{
    private readonly ImmutableArray<TopologyLevel> _activeLevels;
    private readonly int _depth;
    private List<TopologyNodeBuilder>? _children;

    internal TopologyNodeBuilder(
        TopologyAddress address,
        ImmutableArray<TopologyLevel> activeLevels,
        int depth,
        bool isSelfEnabled)
    {
        Address = address;
        _activeLevels = activeLevels;
        _depth = depth;
        IsSelfEnabled = isSelfEnabled;
    }

    public TopologyAddress Address { get; }
    public TopologyLevel Level => Address.Level;
    public byte Index => Address.Index;
    public bool IsSelfEnabled { get; private set; }
    public int ChildCount => _children?.Count ?? 0;

    public IReadOnlyList<TopologyNodeBuilder> Children =>
        _children is null ? [] : _children.AsReadOnly();

    public TopologyNodeBuilder SetEnabled(bool isEnabled)
    {
        if (!Level.CanDisableNode())
        {
            throw new InvalidOperationException(
                $"Node '{Address}' at level '{Level}' cannot be enabled or disabled.");
        }

        IsSelfEnabled = isEnabled;
        return this;
    }

    public TopologyNodeBuilder AddChild(bool isEnabled = true)
    {
        if (_depth >= _activeLevels.Length - 1)
        {
            throw new InvalidOperationException(
                $"Cannot add children to leaf node '{Address}' (level '{Level}').");
        }

        var currentCount = _children?.Count ?? 0;
        if (currentCount >= TopologyRules.MaxChildrenPerNode)
        {
            throw new InvalidOperationException(
                $"Node '{Address}' has reached the maximum of {TopologyRules.MaxChildrenPerNode} children.");
        }

        _children ??= [];
        var childLevel = _activeLevels[_depth + 1];
        var nextIndex = (byte)(currentCount + 1);
        var child = new TopologyNodeBuilder(
            Address.Child(childLevel, nextIndex),
            _activeLevels,
            _depth + 1,
            isEnabled);
        _children.Add(child);
        return child;
    }

    public TopologyNodeBuilder AddChildren(int count, Action<TopologyNodeBuilder>? configure = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count == 0)
        {
            return this;
        }

        if (_depth >= _activeLevels.Length - 1)
        {
            throw new InvalidOperationException(
                $"Cannot add children to leaf node '{Address}' (level '{Level}').");
        }

        var currentCount = _children?.Count ?? 0;
        if (currentCount + count > TopologyRules.MaxChildrenPerNode)
        {
            throw new InvalidOperationException(
                $"Adding {count} children to '{Address}' exceeds maximum {TopologyRules.MaxChildrenPerNode}.");
        }

        _children ??= new List<TopologyNodeBuilder>(count);
        _children.EnsureCapacity(currentCount + count);
        for (var i = 0; i < count; i++)
        {
            var child = AddChild();
            configure?.Invoke(child);
        }

        return this;
    }

    internal TopologyNodeBuilder GetChildInternal(int zeroBasedIndex) => _children![zeroBasedIndex];
}
