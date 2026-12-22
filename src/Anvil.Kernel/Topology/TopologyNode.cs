using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace Anvil.Kernel.Topology;

/// <summary>拓扑树节点（结构锁定，物理节点可动态启停）。</summary>
public sealed class TopologyNode
{
    private volatile bool _isSelfEnabled;
    private volatile bool _isEffectiveEnabled;

    internal TopologyNode(
        TopologyAddress address,
        TopologyNode? parent,
        bool isSelfEnabled,
        bool isEffectiveEnabled,
        Func<TopologyNode, ImmutableArray<TopologyNode>> buildChildren)
    {
        Address = address;
        Parent = parent;
        _isSelfEnabled = isSelfEnabled;
        _isEffectiveEnabled = isEffectiveEnabled;
        Children = buildChildren(this);
    }

    public TopologyAddress Address { get; }
    public TopologyLevel Level => Address.Level;
    public byte Index => Address.Index;
    public bool IsRoot => Address.IsRoot;
    public bool IsLeaf => Level == TopologyLevel.Product;

    /// <summary>当前节点自身的独立启用开关。</summary>
    public bool IsSelfEnabled => _isSelfEnabled;

    /// <summary>实际有效启用状态（无锁读取）。</summary>
    public bool IsEnabled => _isEffectiveEnabled;

    public TopologyNode? Parent { get; }
    public ImmutableArray<TopologyNode> Children { get; }
    public int ChildCount => Children.Length;

    internal bool SelfEnabledInternal
    {
        get => _isSelfEnabled;
        set => _isSelfEnabled = value;
    }

    internal bool EffectiveEnabledInternal
    {
        get => _isEffectiveEnabled;
        set => _isEffectiveEnabled = value;
    }

    public bool TryGetChild(byte index, [NotNullWhen(true)] out TopologyNode? child)
    {
        if (index >= TopologyRules.MinIndex && index <= Children.Length)
        {
            child = Children[index - 1];
            return true;
        }

        child = null;
        return false;
    }

    public TopologyNode GetChild(byte index)
    {
        if (!TryGetChild(index, out var child))
        {
            throw new KeyNotFoundException(
                $"Node '{Address}' does not have child #{index} (child count: {Children.Length}).");
        }

        return child;
    }

    public IEnumerable<TopologyNode> GetAncestors()
    {
        var current = Parent;
        while (current is not null)
        {
            yield return current;
            current = current.Parent;
        }
    }

    /// <summary>前序遍历后代节点；可按层级与启用状态剪枝。</summary>
    public IEnumerable<TopologyNode> GetDescendants(
        TopologyLevel? targetLevel = null,
        bool enabledOnly = false)
    {
        if (targetLevel.HasValue)
        {
            TopologyRules.EnsureDefined(targetLevel.Value, nameof(targetLevel));
            if (targetLevel.Value <= Level)
            {
                return [];
            }
        }

        return EnumerateDescendants(this, targetLevel, enabledOnly);
    }

    private static IEnumerable<TopologyNode> EnumerateDescendants(
        TopologyNode node,
        TopologyLevel? targetLevel,
        bool enabledOnly)
    {
        if (enabledOnly && !node.IsEnabled)
        {
            yield break;
        }

        foreach (var child in node.Children)
        {
            if (enabledOnly && !child.IsEnabled)
            {
                continue;
            }

            foreach (var item in VisitChild(child, targetLevel, enabledOnly))
            {
                yield return item;
            }
        }
    }

    private static IEnumerable<TopologyNode> VisitChild(
        TopologyNode child,
        TopologyLevel? targetLevel,
        bool enabledOnly)
    {
        if (!targetLevel.HasValue)
        {
            yield return child;
            foreach (var grandChild in EnumerateDescendants(child, null, enabledOnly))
            {
                yield return grandChild;
            }

            yield break;
        }

        if (child.Level == targetLevel.Value)
        {
            yield return child;
            yield break;
        }

        if (child.Level < targetLevel.Value && child.Children.Length > 0)
        {
            foreach (var grandChild in EnumerateDescendants(child, targetLevel, enabledOnly))
            {
                yield return grandChild;
            }
        }
    }

    public override string ToString() => Address.ToString();
}
