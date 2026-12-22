using Anvil.Kernel.Topology;

namespace Anvil.Kernel.Tests.Topology;

public class ControlGroupTests
{
    [Fact]
    public void Parent_assignment_includes_descendants_and_tags_remaining_nodes_unassigned()
    {
        var tree = TopologyTree.CreateUniform(
            TopologyMiddleLevels.Cabinet | TopologyMiddleLevels.Layer,
            2,
            2,
            3);

        // G1 整包分配层（自动吸收冗余子节点），G2 跨柜单点分配。
        var builder = new ControlGroupSetBuilder(tree);
        builder.AddGroup("g-1", [TopologyAddress.Parse("C1.L1.P2"), TopologyAddress.Parse("C1.L1")]);
        builder.AddGroup("g-2", [TopologyAddress.Parse("C2.L1.P3"), TopologyAddress.Parse("C1.L2.P1")]);

        var groupSet = builder.Build();

        // 构建后继续修改构建器不影响已生成的静态控制组快照。
        builder.AddGroup("g-3", [TopologyAddress.Parse("C2.L2")]);
        Assert.Equal(2, groupSet.Groups.Length);

        var g1 = groupSet.GetGroup("g-1");
        Assert.Equal([TopologyAddress.Parse("C1.L1")], g1.AssignedRoots);
        Assert.Equal(4, g1.TotalNodeCount);
        Assert.Equal(1, g1.GetNodeCount(TopologyLevel.Layer));
        Assert.Equal(3, g1.GetNodeCount(TopologyLevel.Product));
        Assert.True(g1.Contains(TopologyAddress.Parse("C1.L1")));
        Assert.True(g1.Contains(TopologyAddress.Parse("C1.L1.P3")));
        Assert.False(g1.Contains(TopologyAddress.Parse("C1.L2.P1")));

        // 核对各节点的静态分配标记。
        var rootAlloc = groupSet.GetAllocation(TopologyAddress.Root);
        Assert.Equal(NodeAllocationKind.None, rootAlloc.Kind);
        Assert.False(rootAlloc.IsAssigned);
        Assert.False(rootAlloc.IsUnassigned);

        var assignedRootAlloc = groupSet.GetAllocation(TopologyAddress.Parse("C1.L1"));
        Assert.Equal(NodeAllocationKind.AssignedRoot, assignedRootAlloc.Kind);
        Assert.Same(g1, assignedRootAlloc.Group);

        var inheritedAlloc = groupSet.GetAllocation(TopologyAddress.Parse("C1.L1.P2"));
        Assert.Equal(NodeAllocationKind.AssignedInherited, inheritedAlloc.Kind);
        Assert.Same(g1, inheritedAlloc.Group);

        // 未进组的父节点与工位均明确打上 Unassigned 标记。
        Assert.True(groupSet.IsUnassigned(TopologyAddress.ForCabinet(1)));
        Assert.True(groupSet.IsUnassigned(TopologyAddress.Parse("C1.L2")));
        Assert.True(groupSet.IsUnassigned(TopologyAddress.Parse("C1.L2.P2")));

        var unassignedProducts = groupSet.GetUnassignedNodes(TopologyLevel.Product)
            .Select(n => n.Address.ToString())
            .ToArray();
        Assert.Equal(
        [
            "C1.L2.P2",
            "C1.L2.P3",
            "C2.L1.P1",
            "C2.L1.P2",
            "C2.L2.P1",
            "C2.L2.P2",
            "C2.L2.P3",
        ],
        unassignedProducts);

        Assert.Equal(6, groupSet.AssignedNodeCount);
        Assert.Equal(tree.TotalNodeCount - 1 - 6, groupSet.UnassignedNodeCount);
    }

    [Fact]
    public void Builder_enforces_non_empty_group_no_root_and_bidirectional_mutual_exclusion()
    {
        var tree = TopologyTree.CreateUniform(
            TopologyMiddleLevels.Cabinet | TopologyMiddleLevels.Layer,
            2,
            2,
            2);

        var builder = new ControlGroupSetBuilder(tree);

        // 空组、ROOT 节点与跨树非法坐标均被拒绝。
        Assert.Throws<ArgumentException>(() => builder.AddGroup("empty", []));
        Assert.Throws<InvalidOperationException>(() => builder.AddGroup("root-group", [TopologyAddress.Root]));
        Assert.Throws<KeyNotFoundException>(() => builder.AddGroup("bad-node", [TopologyAddress.ForCabinet(9)]));
        Assert.Throws<KeyNotFoundException>(() => builder.AddGroup("bad-level", [TopologyAddress.ForSlot(1, 1, 1)]));

        builder.AddGroup("g-layer", [TopologyAddress.Parse("C1.L1")]);
        builder.AddGroup("g-point", [TopologyAddress.Parse("C2.L1.P2")]);

        // 重复组 Id 被拒绝。
        Assert.Throws<InvalidOperationException>(() =>
            builder.AddGroup("g-layer", [TopologyAddress.Parse("C1.L2")]));

        // 1. 直接重复冲突。
        Assert.Throws<InvalidOperationException>(() =>
            builder.AddGroup("dup-direct", [TopologyAddress.Parse("C2.L1.P2")]));

        // 2. 父锁子冲突（父节点已进组，其他组禁选其子节点）。
        Assert.Throws<InvalidOperationException>(() =>
            builder.AddGroup("dup-child", [TopologyAddress.Parse("C1.L1.P1")]));

        // 3. 子反锁父冲突（子节点已进组，其他组禁选其祖先）。
        Assert.Throws<InvalidOperationException>(() =>
            builder.AddGroup("dup-parent-layer", [TopologyAddress.Parse("C2.L1")]));
        Assert.Throws<InvalidOperationException>(() =>
            builder.AddGroup("dup-parent-cabinet", [TopologyAddress.ForCabinet(2)]));

        // 冲突失败不留脏状态，后续合法分配正常成功。
        builder.AddGroup("g-valid-after-fail", [TopologyAddress.Parse("C2.L1.P1")]);
        var set = builder.Build();
        Assert.Equal(3, set.Groups.Length);
    }

    [Fact]
    public void Node_disable_state_is_orthogonal_to_control_group_allocation()
    {
        var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.None, 6);
        var groupSet = new ControlGroupSetBuilder(tree)
            .AddGroup("g-direct", [
                TopologyAddress.ForProduct(1),
                TopologyAddress.ForProduct(2),
                TopologyAddress.ForProduct(3),
            ])
            .Build();

        var group = groupSet.GetGroup("g-direct");
        var state = new TopologyState(tree);

        // 动态禁用不影响静态归属，联动查询自动过滤禁用节点。
        state.SetEnabled(TopologyAddress.ForProduct(2), false);
        Assert.True(group.Contains(TopologyAddress.ForProduct(2)));
        Assert.Same(group, groupSet.GetAllocation(TopologyAddress.ForProduct(2)).Group);
        Assert.Equal(3, group.TotalNodeCount);

        var enabledInGroup = group.GetEnabledNodes(state, TopologyLevel.Product)
            .Select(n => n.Address)
            .ToArray();
        Assert.Equal([TopologyAddress.ForProduct(1), TopologyAddress.ForProduct(3)], enabledInGroup);

        // 防止跨项目混用不同拓扑树的状态或节点。
        var otherTree = TopologyTree.CreateUniform(TopologyMiddleLevels.None, 6);
        var otherState = new TopologyState(otherTree);
        Assert.Throws<ArgumentException>(() => group.GetEnabledNodes(otherState).ToArray());
        Assert.Throws<ArgumentException>(() => groupSet.GetAllocation(otherTree.GetNode(TopologyAddress.ForProduct(1))));
    }
}
