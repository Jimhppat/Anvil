using Anvil.Kernel.Topology;

namespace Anvil.Kernel.Tests.Topology;

public class TopologyTreeTests
{
    [Fact]
    public void Empty_tree_contains_only_project_root()
    {
        var tree = TopologyTree.Empty;

        Assert.Equal(TopologyMiddleLevels.All, tree.MiddleLevels);
        Assert.Equal(1, tree.TotalNodeCount);
        Assert.True(tree.Root.IsRoot);
        Assert.Empty(tree.Root.Children);
        Assert.True(tree.Contains(TopologyAddress.Root));
        Assert.False(tree.Contains(TopologyAddress.ForCabinet(1)));
        Assert.Single(tree.GetAllNodes());
    }

    [Fact]
    public void Disabling_all_four_middle_levels_mounts_products_directly_on_project()
    {
        var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.None, 16);

        Assert.Equal(TopologyMiddleLevels.None, tree.MiddleLevels);
        Assert.Equal([TopologyLevel.Project, TopologyLevel.Product], tree.ActiveLevels);
        Assert.False(tree.IsLevelEnabled(TopologyLevel.Cabinet));
        Assert.False(tree.IsLevelEnabled(TopologyLevel.Layer));
        Assert.False(tree.IsLevelEnabled(TopologyLevel.Slot));
        Assert.False(tree.IsLevelEnabled(TopologyLevel.Fixture));
        Assert.True(tree.IsLevelEnabled(TopologyLevel.Project));
        Assert.True(tree.IsLevelEnabled(TopologyLevel.Product));

        Assert.Equal(17, tree.TotalNodeCount);
        Assert.Equal(16, tree.Root.ChildCount);
        Assert.Equal(16, tree.GetNodeCount(TopologyLevel.Product));
        Assert.Equal(0, tree.GetNodeCount(TopologyLevel.Cabinet));
        Assert.Empty(tree.GetNodes(TopologyLevel.Cabinet));

        var p1 = tree.GetNode(TopologyAddress.ForProduct(1));
        var p16 = tree.GetNode(TopologyAddress.Parse("P16"));
        Assert.Equal(TopologyLevel.Product, p1.Level);
        Assert.Same(tree.Root, p1.Parent);
        Assert.Same(tree.Root, p16.Parent);
        Assert.True(p1.IsLeaf);
        Assert.Empty(p1.Children);

        // 其他裁剪方案的坐标在本树中直接拒绝。
        Assert.False(tree.Contains(TopologyAddress.ForCabinet(1)));
        Assert.False(tree.Contains(TopologyAddress.Create(cabinet: 1, product: 1)));

        // 直挂项目同样遵守 128 上限且产品位无子节点。
        var maxBuilder = new TopologyBuilder(TopologyMiddleLevels.None);
        maxBuilder.AddChildren(128);
        Assert.Throws<InvalidOperationException>(() => maxBuilder.AddChild());
        Assert.Throws<InvalidOperationException>(() => maxBuilder.Root.Children[0].AddChild());
        Assert.Equal(128, maxBuilder.Build().GetNodeCount(TopologyLevel.Product));
    }

    [Fact]
    public void All_sixteen_middle_level_combinations_build_and_index_accurately()
    {
        for (var mask = 0; mask < 16; mask++)
        {
            var middleLevels = (TopologyMiddleLevels)mask;
            var activeLevels = middleLevels.GetActiveLevels();
            var childDepth = activeLevels.Length - 1;
            var counts = Enumerable.Repeat(2, childDepth).ToArray();

            var tree = TopologyTree.CreateUniform(middleLevels, counts);

            Assert.Equal(middleLevels, tree.MiddleLevels);
            Assert.Equal(activeLevels, tree.ActiveLevels);

            var expectedProducts = 1 << childDepth;
            Assert.Equal(expectedProducts, tree.GetNodeCount(TopologyLevel.Product));

            var allNodes = tree.GetAllNodes().ToArray();
            Assert.Equal(tree.TotalNodeCount, allNodes.Length);

            for (var i = 0; i < allNodes.Length; i++)
            {
                var node = allNodes[i];
                Assert.True(node.Address.MatchesLevels(middleLevels));
                Assert.Same(node, tree.GetNode(node.Address));

                if (i > 0)
                {
                    Assert.True(allNodes[i - 1].Address < node.Address);
                }
            }
        }
    }

    [Fact]
    public void Irregular_tree_isolates_built_static_snapshot_from_builder()
    {
        var builder = new TopologyBuilder(TopologyMiddleLevels.Cabinet | TopologyMiddleLevels.Layer);
        var c1 = builder.AddChild();
        c1.AddChild().AddChildren(3);
        c1.AddChild();
        builder.AddChild();

        var snapshot = builder.Build();

        // 构建后继续修改构建器不影响已生成的静态树。
        builder.AddChild();
        c1.AddChild().AddChildren(4);

        Assert.Equal(2, snapshot.GetNodeCount(TopologyLevel.Cabinet));
        Assert.Equal(2, snapshot.GetNodeCount(TopologyLevel.Layer));
        Assert.Equal(3, snapshot.GetNodeCount(TopologyLevel.Product));
    }

    [Fact]
    public void Create_uniform_validates_counts_and_level_lengths()
    {
        Assert.Same(TopologyTree.Empty, TopologyTree.CreateUniform(0));

        Assert.Throws<ArgumentException>(() =>
            TopologyTree.CreateUniform(TopologyMiddleLevels.None, 4, 4));
        Assert.Throws<ArgumentException>(() =>
            TopologyTree.CreateUniform(TopologyMiddleLevels.Cabinet | TopologyMiddleLevels.Layer, 2, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TopologyTree.CreateUniform(TopologyMiddleLevels.None, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TopologyTree.CreateUniform(TopologyMiddleLevels.None, 129));
        Assert.Throws<ArgumentException>(() =>
            TopologyTree.CreateUniform(TopologyMiddleLevels.Cabinet, 0, 4));
    }

    [Fact]
    public void Ancestors_descendants_and_direct_child_queries_respect_bounds()
    {
        var tree = TopologyTree.CreateUniform(2, 2, 1, 1, 2);

        var p2Addr = TopologyAddress.ForProduct(1, 2, 1, 1, 2);
        var ancestors = tree.GetAncestors(p2Addr).Select(n => n.Address).ToArray();
        Assert.Equal(
        [
            TopologyAddress.ForFixture(1, 2, 1, 1),
            TopologyAddress.ForSlot(1, 2, 1),
            TopologyAddress.ForLayer(1, 2),
            TopologyAddress.ForCabinet(1),
            TopologyAddress.Root,
        ],
        ancestors);

        var c1Products = tree.GetDescendants(TopologyAddress.ForCabinet(1), TopologyLevel.Product).ToArray();
        Assert.Equal(4, c1Products.Length);

        Assert.Empty(tree.GetDescendants(TopologyAddress.ForLayer(1, 1), TopologyLevel.Cabinet));

        var c1 = tree.GetNode(TopologyAddress.ForCabinet(1));
        Assert.False(c1.TryGetChild(0, out _));
        Assert.Equal(TopologyAddress.ForLayer(1, 2), c1.GetChild(2).Address);
        Assert.Throws<KeyNotFoundException>(() => c1.GetChild(3));
    }
}
