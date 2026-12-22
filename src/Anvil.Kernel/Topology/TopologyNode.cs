using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace Anvil.Kernel.Topology;

/// <summary>纯静态不可变的拓扑树节点。</summary>
public sealed class TopologyNode
{
    internal TopologyNode(
        TopologyAddress address,
        TopologyNode? parent,
        int flatIndex,
        Func<TopologyNode, ImmutableArray<TopologyNode>> buildChildren)
    {
        Address = address;
        Parent = parent;
        FlatIndex = flatIndex;
        Children = buildChildren(this);
    }

    public TopologyAddress Address { get; }
    public TopologyLevel Level => Address.Level;
    public byte Index => Address.Index;
    public bool IsRoot => Address.IsRoot;
    public bool IsLeaf => Level == TopologyLevel.Product;

    public TopologyNode? Parent { get; }
    public ImmutableArray<TopologyNode> Children { get; }
    public int ChildCount => Children.Length;

    internal int FlatIndex { get; }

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

    public TopologyNode GetChild(byte index) =>
        TryGetChild(index, out var child)
            ? child
            : throw new KeyNotFoundException(
                $"Node '{Address}' does not have child #{index} (child count: {Children.Length}).");

    public IEnumerable<TopologyNode> GetAncestors()
    {
        var current = Parent;
        while (current is not null)
        {
            yield return current;
            current = current.Parent;
        }
    }

    /// <summary>前序遍历后代节点；指定层级时到达后剪枝。</summary>
    public IEnumerable<TopologyNode> GetDescendants(TopologyLevel? targetLevel = null)
    {
        if (targetLevel.HasValue)
        {
            TopologyRules.EnsureDefined(targetLevel.Value, nameof(targetLevel));
            if (targetLevel.Value <= Level)
            {
                return [];
            }
        }

        return EnumerateDescendants(this, targetLevel);
    }

    private static IEnumerable<TopologyNode> EnumerateDescendants(
        TopologyNode node,
        TopologyLevel? targetLevel)
    {
        foreach (var child in node.Children)
        {
            if (!targetLevel.HasValue)
            {
                yield return child;
                foreach (var grandChild in EnumerateDescendants(child, null))
                {
                    yield return grandChild;
                }
            }
            else if (child.Level == targetLevel.Value)
            {
                yield return child;
            }
            else if (child.Level < targetLevel.Value && child.Children.Length > 0)
            {
                foreach (var grandChild in EnumerateDescendants(child, targetLevel))
                {
                    yield return grandChild;
                }
            }
        }
    }

    public override string ToString() => Address.ToString();
}
