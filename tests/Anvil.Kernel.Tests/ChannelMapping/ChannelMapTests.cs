using Anvil.Kernel.ChannelMapping;
using Anvil.Kernel.Topology;

namespace Anvil.Kernel.Tests.ChannelMapping;

public class ChannelMapTests
{
    [Fact]
    public void ChannelId_trims_compares_ordinally_and_rejects_blank()
    {
        var a = new ChannelId("  ch-01 ");
        var b = new ChannelId("ch-01");
        var upper = new ChannelId("CH-01");
        var empty = default(ChannelId);

        Assert.Equal("ch-01", a.Value);
        Assert.Equal(a, b);
        Assert.NotEqual(a, upper);
        Assert.True(upper < a);
        Assert.False(a.IsEmpty);
        Assert.True(empty.IsEmpty);
        Assert.Equal(string.Empty, empty.Value);

        Assert.Throws<ArgumentNullException>(() => new ChannelId(null!));
        Assert.Throws<ArgumentException>(() => new ChannelId(""));
        Assert.Throws<ArgumentException>(() => new ChannelId("   "));
    }

    [Fact]
    public void Physical_levels_bind_independently_without_inheritance_and_tag_unmapped()
    {
        var tree = TopologyTree.CreateUniform(1, 1, 1, 1, 2);
        var cabinet = TopologyAddress.ForCabinet(1);
        var layer = TopologyAddress.ForLayer(1, 1);
        var slot = TopologyAddress.ForSlot(1, 1, 1);
        var fixture = TopologyAddress.ForFixture(1, 1, 1, 1);
        var p1 = TopologyAddress.ForProduct(1, 1, 1, 1, 1);
        var p2 = TopologyAddress.ForProduct(1, 1, 1, 1, 2);

        var chCab = new ChannelId("ch-cab");
        var chLayer = new ChannelId("ch-layer");
        var chP1A = new ChannelId("ch-p1-a");
        var chP1B = new ChannelId("ch-p1-b");

        var builder = new ChannelMapBuilder(tree);
        builder.Bind(cabinet, chCab);
        builder.Bind(layer, chLayer);
        builder.Bind(p1, chP1A);
        builder.Bind(p1, [chP1B]);

        var map = builder.Build();

        // 构建后继续修改构建器，不影响已生成快照。
        builder.Bind(p2, new ChannelId("ch-late"));
        Assert.True(map.IsUnmapped(p2));

        // 根节点为 None，未绑定物理节点显式标记 Unmapped。
        var rootMapping = map.GetMapping(TopologyAddress.Root);
        Assert.Equal(NodeChannelMappingKind.None, rootMapping.Kind);
        Assert.False(rootMapping.IsMapped);
        Assert.False(rootMapping.IsUnmapped);
        Assert.Empty(rootMapping.Channels);

        // 父子节点完全独立，不发生继承。
        Assert.Equal([chCab], map.GetChannels(cabinet));
        Assert.Equal([chLayer], map.GetChannels(layer));
        Assert.Equal([chP1A, chP1B], map.GetChannels(p1));
        Assert.False(map.ContainsBinding(p1, chLayer));
        Assert.False(map.ContainsBinding(layer, chP1A));

        Assert.True(map.IsUnmapped(slot));
        Assert.True(map.IsUnmapped(fixture));
        Assert.True(map.IsUnmapped(p2));
        Assert.Equal(3, map.MappedNodeCount);
        Assert.Equal(3, map.UnmappedNodeCount);
        Assert.Equal(4, map.BindingCount);

        var unmappedAddresses = map.GetUnmappedNodes().Select(n => n.Address).ToArray();
        Assert.Equal([slot, fixture, p2], unmappedAddresses);

        var mappedProducts = map.GetMappedNodes(TopologyLevel.Product).Select(n => n.Address).ToArray();
        Assert.Equal([p1], mappedProducts);
    }

    [Fact]
    public void Shared_channel_supports_reverse_lookup_in_preorder_and_enabled_filtering()
    {
        var tree = TopologyTree.CreateUniform(
            TopologyMiddleLevels.Cabinet | TopologyMiddleLevels.Layer,
            2,
            1,
            2);

        var shared = new ChannelId("ch-shared");
        var solo = new ChannelId("ch-solo");
        var c1 = TopologyAddress.ForCabinet(1);
        var p1 = TopologyAddress.Parse("C1.L1.P1");
        var p2 = TopologyAddress.Parse("C1.L1.P2");
        var p3 = TopologyAddress.Parse("C2.L1.P1");

        // 故意乱序绑定，验证反向索引仍按树前序输出。
        var map = new ChannelMapBuilder(tree)
            .Bind(p3, shared)
            .Bind(p1, [shared, solo])
            .Bind(c1, shared)
            .Build();

        Assert.True(map.ContainsChannel(shared));
        Assert.True(map.IsSharedChannel(shared));
        Assert.False(map.IsSharedChannel(solo));
        Assert.False(map.TryGetNodes(new ChannelId("ch-none"), out var missing));
        Assert.Empty(missing);

        Assert.Equal([c1, p1, p3], map.GetNodes(shared).Select(n => n.Address).ToArray());
        Assert.Equal([p1], map.GetNodes(solo).Select(n => n.Address).ToArray());
        Assert.Equal([shared, solo], map.Channels);

        // 与动态启停状态正交：禁用 C1 会过滤掉 C1 及其下级 P1，但保留 C2.L1.P1。
        var state = new TopologyState(tree);
        state.SetEnabled(c1, false);

        Assert.Equal([p3], map.GetEnabledNodes(shared, state).Select(n => n.Address).ToArray());
        Assert.True(map.ContainsBinding(p1, shared));
        Assert.True(map.IsUnmapped(p2));

        // 跨树的启停状态与节点均被拒绝。
        var otherTree = TopologyTree.CreateUniform(TopologyMiddleLevels.None, 2);
        var otherState = new TopologyState(otherTree);
        Assert.Throws<ArgumentException>(() => map.GetEnabledNodes(shared, otherState));
        Assert.Throws<ArgumentException>(() => map.GetMapping(otherTree.GetNode(TopologyAddress.ForProduct(1))));
    }

    [Fact]
    public void Builder_enforces_node_rules_deduplication_and_256_per_node_limit_atomically()
    {
        var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.None, 2);
        var p1 = TopologyAddress.ForProduct(1);
        var p2 = TopologyAddress.ForProduct(2);
        var builder = new ChannelMapBuilder(tree);

        // 拒绝根节点、不存在节点、空通道与空批次。
        Assert.Throws<InvalidOperationException>(() => builder.Bind(TopologyAddress.Root, new ChannelId("ch-1")));
        Assert.Throws<KeyNotFoundException>(() => builder.Bind(TopologyAddress.ForProduct(9), new ChannelId("ch-1")));
        Assert.Throws<KeyNotFoundException>(() => builder.Bind(TopologyAddress.ForCabinet(1), new ChannelId("ch-1")));
        Assert.Throws<ArgumentException>(() => builder.Bind(p1, default(ChannelId)));
        Assert.Throws<ArgumentException>(() => builder.Bind(p1, []));

        // 同批次重复通道失败且不留脏数据。
        var ch1 = new ChannelId("ch-1");
        var ch2 = new ChannelId("ch-2");
        Assert.Throws<InvalidOperationException>(() => builder.Bind(p1, [ch1, ch2, ch1]));
        Assert.Equal(0, builder.MappedNodeCount);

        // 正常绑定到 256 上限；第 257 条被拒绝且不污染已绑定数据。
        var fullBatch = Enumerable.Range(1, ChannelMappingRules.MaxChannelsPerNode)
            .Select(i => new ChannelId($"p1-ch-{i:D3}"))
            .ToArray();
        builder.Bind(p1, fullBatch);

        Assert.Throws<InvalidOperationException>(() => builder.Bind(p1, new ChannelId("p1-ch-001")));
        Assert.Throws<InvalidOperationException>(() => builder.Bind(p1, new ChannelId("p1-ch-257")));

        // 项目总通道数不受 256 限制：另一节点可继续绑定 256 条新通道。
        var secondNodeBatch = Enumerable.Range(1, ChannelMappingRules.MaxChannelsPerNode)
            .Select(i => new ChannelId($"p2-ch-{i:D3}"))
            .ToArray();
        builder.Bind(p2, secondNodeBatch);

        var map = builder.Build();
        Assert.Equal(2, map.MappedNodeCount);
        Assert.Equal(0, map.UnmappedNodeCount);
        Assert.Equal(512, map.BindingCount);
        Assert.Equal(512, map.Channels.Length);
        Assert.Equal(ChannelMappingRules.MaxChannelsPerNode, map.GetChannels(p1).Length);
        Assert.Equal(ChannelMappingRules.MaxChannelsPerNode, map.GetChannels(p2).Length);
    }

    [Fact]
    public void CreateAllUnmapped_marks_all_physical_nodes_unmapped()
    {
        var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.Cabinet, 2, 2);
        var map = ChannelMap.CreateAllUnmapped(tree);

        Assert.Equal(0, map.MappedNodeCount);
        Assert.Equal(6, map.UnmappedNodeCount);
        Assert.Equal(0, map.BindingCount);
        Assert.Empty(map.Channels);
        Assert.Empty(map.GetMappedNodes());
        Assert.Equal(6, map.GetUnmappedNodes().Count());
    }
}
