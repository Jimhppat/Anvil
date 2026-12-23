using Anvil.Kernel.ChannelMapping;
using Anvil.Kernel.Topology;

namespace Anvil.Kernel.Tests.ChannelMapping;

public class BoundChannelMapTests
{
    private sealed class FakeChannel(string tag)
    {
        public string Tag { get; } = tag;
    }

    [Fact]
    public void Bind_resolves_shared_channel_once_and_exposes_lock_free_lookups()
    {
        var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.Cabinet, 1, 2);
        var cab = TopologyAddress.ForCabinet(1);
        var p1 = TopologyAddress.Create(cabinet: 1, product: 1);
        var p2 = TopologyAddress.Create(cabinet: 1, product: 2);

        var sharedId = new ChannelId("ch-shared");
        var p1OnlyId = new ChannelId("ch-p1");

        var map = new ChannelMapBuilder(tree)
            .Bind(p1, [sharedId, p1OnlyId])
            .Bind(p2, sharedId)
            .Build();

        var resolveCounts = new Dictionary<ChannelId, int>();
        var bound = map.Bind(id =>
        {
            resolveCounts[id] = resolveCounts.GetValueOrDefault(id) + 1;
            return new FakeChannel($"hw:{id}");
        });

        // 共享通道只解析一次，所有共享节点拿到同一实例引用。
        Assert.Equal(1, resolveCounts[sharedId]);
        Assert.Equal(1, resolveCounts[p1OnlyId]);
        Assert.Equal(2, bound.Channels.Length);

        var p1Channels = bound.GetChannels(p1);
        var p2Channels = bound.GetChannels(p2);
        Assert.Equal(2, p1Channels.Length);
        Assert.Single(p2Channels);
        Assert.Same(p1Channels[0].Channel, p2Channels[0].Channel);
        Assert.Same(bound.GetChannel(sharedId), p2Channels[0].Channel);

        // 节点级查询会校验归属：P2 未绑定 ch-p1。
        Assert.True(bound.TryGetChannel(p1, p1OnlyId, out var found));
        Assert.Equal("hw:ch-p1", found.Tag);
        Assert.False(bound.TryGetChannel(p2, p1OnlyId, out _));
        Assert.Throws<KeyNotFoundException>(() => bound.GetChannel(p2, p1OnlyId));

        // 未绑定节点与根节点返回空集合。
        Assert.Empty(bound.GetChannels(cab));
        Assert.Empty(bound.GetChannels(TopologyAddress.Root));

        // 反向查询与启停过滤联动正常。
        var state = new TopologyState(tree);
        state.SetEnabled(p1, false);
        Assert.Equal([p2], bound.GetEnabledNodes(sharedId, state).Select(n => n.Address).ToArray());
    }

    [Fact]
    public void Bind_fails_fast_when_channel_missing_or_resolver_returns_null()
    {
        var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.None, 1);
        var p1 = TopologyAddress.ForProduct(1);
        var ch1 = new ChannelId("ch-1");
        var ch2 = new ChannelId("ch-2");

        var map = new ChannelMapBuilder(tree)
            .Bind(p1, [ch1, ch2])
            .Build();

        var incomplete = new Dictionary<ChannelId, FakeChannel>
        {
            [ch1] = new FakeChannel("ok"),
        };

        Assert.Throws<KeyNotFoundException>(() => map.Bind(incomplete));
        Assert.Throws<InvalidOperationException>(() => map.Bind<FakeChannel>(_ => null!));
    }

    [Fact]
    public void Bind_on_all_unmapped_map_succeeds_without_invoking_resolver()
    {
        var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.None, 2);
        var map = ChannelMap.CreateAllUnmapped(tree);
        var invoked = false;

        var bound = map.Bind<FakeChannel>(_ =>
        {
            invoked = true;
            return new FakeChannel("unused");
        });

        Assert.False(invoked);
        Assert.Empty(bound.Channels);
        Assert.Empty(bound.GetChannels(TopologyAddress.ForProduct(1)));
        Assert.False(bound.TryGetChannel(new ChannelId("ch-1"), out _));
    }
}
