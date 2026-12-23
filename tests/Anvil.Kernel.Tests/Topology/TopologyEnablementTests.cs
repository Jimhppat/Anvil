using Anvil.Kernel.Topology;

namespace Anvil.Kernel.Tests.Topology;

public class TopologyEnablementTests
{
    [Fact]
    public void Initial_disabled_list_restores_cascade_without_mutating_static_tree()
    {
        var tree = TopologyTree.CreateUniform(
            TopologyMiddleLevels.Cabinet | TopologyMiddleLevels.Layer,
            1,
            2,
            3);

        var p2Addr = TopologyAddress.Parse("C1.L1.P2");
        var l2Addr = TopologyAddress.Parse("C1.L2");

        var state = new TopologyState(tree, [l2Addr, p2Addr, p2Addr]);
        var cleanState = new TopologyState(tree);

        // 同一棵静态树可挂独立的状态实例且互不干扰。
        Assert.Equal(6, cleanState.GetEnabledNodeCount(TopologyLevel.Product));
        Assert.Equal(2, state.GetEnabledNodeCount(TopologyLevel.Product));
        Assert.Equal([p2Addr, l2Addr], state.GetSelfDisabledAddresses());

        var p2 = tree.GetNode(p2Addr);
        var l2P1 = tree.GetNode(TopologyAddress.Parse("C1.L2.P1"));
        Assert.False(state.IsSelfEnabled(p2));
        Assert.False(state.IsEnabled(p2));
        Assert.True(state.IsSelfEnabled(l2P1));
        Assert.False(state.IsEnabled(l2P1));

        var enabledProducts = state.GetEnabledNodes(TopologyLevel.Product)
            .Select(n => n.Address.ToString())
            .ToArray();
        Assert.Equal(["C1.L1.P1", "C1.L1.P3"], enabledProducts);

        // 非本树节点或项目根节点会被拦截。
        var foreignNode = TopologyTree.CreateUniform(TopologyMiddleLevels.None, 2).GetNode(TopologyAddress.ForProduct(1));
        Assert.Throws<ArgumentException>(() => state.IsEnabled(foreignNode));
        Assert.Throws<InvalidOperationException>(() => new TopologyState(tree, [TopologyAddress.Root]));
        Assert.Throws<KeyNotFoundException>(() => new TopologyState(tree, [TopologyAddress.ForCabinet(9)]));
    }

    [Fact]
    public void Runtime_enable_disable_cascades_and_preserves_individual_disabled_children()
    {
        var tree = TopologyTree.CreateUniform(2, 2, 1, 1, 4);
        var state = new TopologyState(tree);
        var events = new List<TopologyStateChangedEventArgs>();
        state.StateChanged += (sender, args) =>
        {
            Assert.Same(state, sender);
            events.Add(args);
        };

        Assert.Throws<InvalidOperationException>(() => state.SetEnabled(TopologyAddress.Root, false));
        Assert.Throws<InvalidOperationException>(() => state.SetEnabled(TopologyAddress.Root, true));
        Assert.Throws<KeyNotFoundException>(() => state.SetEnabled(TopologyAddress.ForCabinet(3), false));

        // 单独禁用故障产品位 P3，验证重复调用幂等。
        var p3Addr = TopologyAddress.Parse("C1.L1.S1.F1.P3");
        Assert.True(state.SetEnabled(p3Addr, false));
        Assert.False(state.SetEnabled(p3Addr, false));
        Assert.Single(events);
        Assert.Equal([p3Addr], events[0].EffectiveChangedNodes.Select(n => n.Address));
        Assert.Equal(15, state.GetEnabledNodeCount(TopologyLevel.Product));

        // 禁用 1 号柜，已禁用的 P3 不重复计入有效变更列表。
        var c1Addr = TopologyAddress.ForCabinet(1);
        Assert.True(state.SetEnabled(c1Addr, false));
        Assert.DoesNotContain(p3Addr, events[1].EffectiveChangedNodes.Select(n => n.Address));
        Assert.Equal(8, state.GetEnabledNodeCount(TopologyLevel.Product));

        // 父柜禁用期间单独禁用另一工位，有效变更列表为空。
        var c1L2P1Addr = TopologyAddress.Parse("C1.L2.S1.F1.P1");
        Assert.True(state.SetEnabled(c1L2P1Addr, false));
        Assert.Empty(events[2].EffectiveChangedNodes);
        Assert.Equal(8, state.GetEnabledNodeCount(TopologyLevel.Product));

        // 重新启用 1 号柜，此前单独禁用的工位保持禁用。
        Assert.True(state.SetEnabled(c1Addr, true));
        Assert.False(state.IsEnabled(p3Addr));
        Assert.False(state.IsEnabled(c1L2P1Addr));
        Assert.True(state.IsEnabled(TopologyAddress.Parse("C1.L1.S1.F1.P1")));
        Assert.Equal(14, state.GetEnabledNodeCount(TopologyLevel.Product));
        Assert.Equal([p3Addr, c1L2P1Addr], state.GetSelfDisabledAddresses());

        // 手动打开单个禁用工位后才恢复启用。
        Assert.True(state.SetEnabled(p3Addr, true));
        Assert.True(state.IsEnabled(p3Addr));
        Assert.Equal([c1L2P1Addr], state.GetSelfDisabledAddresses());
        Assert.Equal(state.GetEnabledAllNodes().Count(), state.EnabledNodeCount);
    }

    [Fact]
    public void Event_callback_reentry_preserves_fifo_order_and_isolates_throwing_subscribers()
    {
        var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.Cabinet, 2, 4);
        var state = new TopologyState(tree);
        var p1 = TopologyAddress.Parse("C1.P1");
        var p2 = TopologyAddress.Parse("C1.P2");
        var observedOrder = new List<TopologyAddress>();

        state.StateChanged += (s, args) =>
        {
            if (args.TargetNode.Address == p1 && !args.IsEnabled)
            {
                _ = s.GetEnabledNodes(TopologyLevel.Product).Count();
                s.SetEnabled(p2, false);
            }

            throw new InvalidOperationException("模拟单个界面订阅者异常。");
        };

        state.StateChanged += (_, args) => observedOrder.Add(args.TargetNode.Address);

        Assert.True(state.SetEnabled(p1, false));
        Assert.False(state.IsEnabled(p1));
        Assert.False(state.IsEnabled(p2));
        Assert.Equal([p1, p2], observedOrder);
        Assert.Equal(6, state.GetEnabledNodeCount(TopologyLevel.Product));
    }

    [Fact]
    public async Task Concurrent_toggling_and_lock_free_reads_remain_consistent()
    {
        var tree = TopologyTree.CreateUniform(4, 3, 2, 2, 8);
        var state = new TopologyState(tree);
        var physicalNodes = tree.GetAllNodes()
            .Where(n => !n.IsRoot)
            .Select(n => n.Address)
            .ToArray();

        using var cts = new CancellationTokenSource();

        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                foreach (var product in state.GetEnabledNodes(TopologyLevel.Product))
                {
                    Assert.Equal(TopologyLevel.Product, product.Level);
                }

                Assert.InRange(state.EnabledNodeCount, 1, tree.TotalNodeCount);
            }
        })).ToArray();

        var writers = Enumerable.Range(0, 4).Select(seed => Task.Run(() =>
        {
            var rng = new Random(1000 + seed);
            for (var i = 0; i < 400; i++)
            {
                var addr = physicalNodes[rng.Next(physicalNodes.Length)];
                state.SetEnabled(addr, rng.Next(2) == 0);
            }
        })).ToArray();

        await Task.WhenAll(writers);
        cts.Cancel();
        await Task.WhenAll(readers);

        foreach (var node in tree.GetAllNodes())
        {
            var expected = state.IsSelfEnabled(node) && node.GetAncestors().All(state.IsSelfEnabled);
            Assert.Equal(expected, state.IsEnabled(node));
        }

        foreach (var level in Enum.GetValues<TopologyLevel>())
        {
            Assert.Equal(state.GetEnabledNodes(level).Count(), state.GetEnabledNodeCount(level));
        }

        Assert.Equal(state.GetEnabledAllNodes().Count(), state.EnabledNodeCount);
    }
}
