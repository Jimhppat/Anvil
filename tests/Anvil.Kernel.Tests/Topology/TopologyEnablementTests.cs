using Anvil.Kernel.Topology;

namespace Anvil.Kernel.Tests.Topology;

public class TopologyEnablementTests
{
    [Fact]
    public void Build_time_initial_disable_cascades_and_isolates_built_snapshot()
    {
        var builder = new TopologyBuilder(TopologyMiddleLevels.Cabinet | TopologyMiddleLevels.Layer);

        var c1 = builder.AddChild();
        var c1L1 = c1.AddChild();
        c1L1.AddChild();
        c1L1.AddChild(isEnabled: false); // C1.L1.P2 初始禁用
        c1L1.AddChild();

        var c1L2 = c1.AddChild(isEnabled: false); // C1.L2 初始整层禁用
        c1L2.AddChildren(2);

        builder.AddChild();

        Assert.Throws<InvalidOperationException>(() => builder.Root.SetEnabled(false));

        var snapshot = builder.Build();

        // 构建后继续修改构建器不影响已有树。
        builder.AddChild();
        c1L2.SetEnabled(true);

        Assert.Equal(2, snapshot.GetNodeCount(TopologyLevel.Cabinet));
        Assert.Equal(5, snapshot.GetNodeCount(TopologyLevel.Product));
        Assert.Equal(2, snapshot.GetEnabledNodeCount(TopologyLevel.Product));

        var p2 = snapshot.GetNode(TopologyAddress.Parse("C1.L1.P2"));
        var l2P1 = snapshot.GetNode(TopologyAddress.Parse("C1.L2.P1"));

        Assert.False(p2.IsSelfEnabled);
        Assert.False(p2.IsEnabled);

        // 子节点自身启用，受父层禁用级联影响为 false。
        Assert.True(l2P1.IsSelfEnabled);
        Assert.False(l2P1.IsEnabled);

        var enabledProducts = snapshot.GetNodes(TopologyLevel.Product, enabledOnly: true)
            .Select(n => n.Address.ToString())
            .ToArray();
        Assert.Equal(["C1.L1.P1", "C1.L1.P3"], enabledProducts);
    }

    [Fact]
    public void Runtime_enable_disable_cascades_and_preserves_individual_disabled_children()
    {
        var tree = TopologyTree.CreateUniform(2, 2, 1, 1, 4);
        var events = new List<TopologyNodeEnabledChangedEventArgs>();
        tree.NodeEnabledChanged += (sender, args) =>
        {
            Assert.Same(tree, sender);
            events.Add(args);
        };

        Assert.Throws<InvalidOperationException>(() => tree.SetNodeEnabled(TopologyAddress.Root, false));
        Assert.Throws<InvalidOperationException>(() => tree.SetNodeEnabled(TopologyAddress.Root, true));
        Assert.Throws<KeyNotFoundException>(() => tree.SetNodeEnabled(TopologyAddress.ForCabinet(3), false));

        // 单独禁用故障产品位 P3，验证重复调用幂等。
        var p3Addr = TopologyAddress.Parse("C1.L1.S1.F1.P3");
        Assert.True(tree.SetNodeEnabled(p3Addr, false));
        Assert.False(tree.SetNodeEnabled(p3Addr, false));
        Assert.Single(events);
        Assert.Equal([p3Addr], events[0].EffectiveChangedNodes.Select(n => n.Address));
        Assert.Equal(15, tree.GetEnabledNodeCount(TopologyLevel.Product));

        // 禁用 1 号柜，已禁用的 P3 不重复计入有效变更列表。
        var c1Addr = TopologyAddress.ForCabinet(1);
        Assert.True(tree.SetNodeEnabled(c1Addr, false));
        Assert.DoesNotContain(p3Addr, events[1].EffectiveChangedNodes.Select(n => n.Address));
        Assert.Equal(8, tree.GetEnabledNodeCount(TopologyLevel.Product));

        // 父柜禁用期间单独禁用另一工位，有效变更列表为空。
        var c1L2P1Addr = TopologyAddress.Parse("C1.L2.S1.F1.P1");
        Assert.True(tree.SetNodeEnabled(c1L2P1Addr, false));
        Assert.Empty(events[2].EffectiveChangedNodes);
        Assert.Equal(8, tree.GetEnabledNodeCount(TopologyLevel.Product));

        // 重新启用 1 号柜，此前单独禁用的工位保持禁用。
        Assert.True(tree.SetNodeEnabled(c1Addr, true));
        Assert.False(tree.GetNode(p3Addr).IsEnabled);
        Assert.False(tree.GetNode(c1L2P1Addr).IsEnabled);
        Assert.True(tree.GetNode(TopologyAddress.Parse("C1.L1.S1.F1.P1")).IsEnabled);
        Assert.Equal(14, tree.GetEnabledNodeCount(TopologyLevel.Product));

        var slotAddr = TopologyAddress.Parse("C2.L1.S1");
        var fixtureAddr = TopologyAddress.Parse("C2.L2.S1.F1");
        Assert.True(tree.SetNodeEnabled(slotAddr, false));
        Assert.True(tree.SetNodeEnabled(fixtureAddr, false));
        Assert.Equal(6, tree.GetEnabledNodeCount(TopologyLevel.Product));

        Assert.True(tree.SetNodeEnabled(slotAddr, true));
        Assert.True(tree.SetNodeEnabled(fixtureAddr, true));
        Assert.Equal(14, tree.GetEnabledNodeCount(TopologyLevel.Product));
        Assert.Equal(tree.GetAllNodes(enabledOnly: true).Count(), tree.EnabledNodeCount);
    }

    [Fact]
    public void Event_callback_can_query_and_reenter_set_node_enabled_without_deadlock()
    {
        var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.Cabinet, 2, 4);
        var p1 = TopologyAddress.Parse("C1.P1");
        var p2 = TopologyAddress.Parse("C1.P2");

        tree.NodeEnabledChanged += (t, args) =>
        {
            if (args.TargetNode.Address == p1 && !args.IsEnabled)
            {
                _ = t.GetNodes(TopologyLevel.Product, enabledOnly: true).Count();
                t.SetNodeEnabled(p2, false);
            }
        };

        Assert.True(tree.SetNodeEnabled(p1, false));
        Assert.False(tree.GetNode(p1).IsEnabled);
        Assert.False(tree.GetNode(p2).IsEnabled);
        Assert.Equal(6, tree.GetEnabledNodeCount(TopologyLevel.Product));
    }

    [Fact]
    public async Task Concurrent_toggling_and_lock_free_reads_remain_consistent()
    {
        var tree = TopologyTree.CreateUniform(4, 3, 2, 2, 8);
        var physicalNodes = tree.GetAllNodes()
            .Where(n => !n.IsRoot)
            .Select(n => n.Address)
            .ToArray();

        using var cts = new CancellationTokenSource();

        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                foreach (var product in tree.GetNodes(TopologyLevel.Product, enabledOnly: true))
                {
                    Assert.Equal(TopologyLevel.Product, product.Level);
                }

                Assert.InRange(tree.EnabledNodeCount, 1, tree.TotalNodeCount);
            }
        })).ToArray();

        var writers = Enumerable.Range(0, 4).Select(seed => Task.Run(() =>
        {
            var rng = new Random(1000 + seed);
            for (var i = 0; i < 400; i++)
            {
                var addr = physicalNodes[rng.Next(physicalNodes.Length)];
                tree.SetNodeEnabled(addr, rng.Next(2) == 0);
            }
        })).ToArray();

        await Task.WhenAll(writers);
        cts.Cancel();
        await Task.WhenAll(readers);

        foreach (var node in tree.GetAllNodes())
        {
            var expected = node.IsSelfEnabled && node.GetAncestors().All(a => a.IsSelfEnabled);
            Assert.Equal(expected, node.IsEnabled);
        }

        foreach (var level in Enum.GetValues<TopologyLevel>())
        {
            Assert.Equal(tree.GetNodes(level, enabledOnly: true).Count(), tree.GetEnabledNodeCount(level));
        }

        Assert.Equal(tree.GetAllNodes(enabledOnly: true).Count(), tree.EnabledNodeCount);
    }
}
