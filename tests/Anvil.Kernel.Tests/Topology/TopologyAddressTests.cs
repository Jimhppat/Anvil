using Anvil.Kernel.Topology;

namespace Anvil.Kernel.Tests.Topology;

public class TopologyAddressTests
{
    [Fact]
    public void Default_address_is_root_project()
    {
        TopologyAddress address = default;

        Assert.Equal(TopologyAddress.Root, address);
        Assert.Equal(TopologyAddress.Create(), address);
        Assert.Equal(TopologyLevel.Project, address.Level);
        Assert.True(address.IsRoot);
        Assert.Equal((byte)0, address.Index);
        Assert.Null(address.Parent);
        Assert.Equal("ROOT", address.ToString());
        Assert.True(address.HasLevel(TopologyLevel.Project));
        Assert.False(address.HasLevel(TopologyLevel.Product));
    }

    [Fact]
    public void Full_six_level_factory_and_child_chain_produce_identical_addresses()
    {
        var cabinet = TopologyAddress.Root.Child(TopologyLevel.Cabinet, 1);
        var layer = cabinet.Child(TopologyLevel.Layer, 2);
        var slot = layer.Child(TopologyLevel.Slot, 3);
        var fixture = slot.Child(TopologyLevel.Fixture, 4);
        var product = fixture.Child(TopologyLevel.Product, 128);

        Assert.Equal(TopologyAddress.ForCabinet(1), cabinet);
        Assert.Equal(TopologyAddress.ForLayer(1, 2), layer);
        Assert.Equal(TopologyAddress.ForSlot(1, 2, 3), slot);
        Assert.Equal(TopologyAddress.ForFixture(1, 2, 3, 4), fixture);
        Assert.Equal(TopologyAddress.ForProduct(1, 2, 3, 4, 128), product);

        Assert.Equal("C1", cabinet.ToString());
        Assert.Equal("C1.L2", layer.ToString());
        Assert.Equal("C1.L2.S3", slot.ToString());
        Assert.Equal("C1.L2.S3.F4", fixture.ToString());
        Assert.Equal("C1.L2.S3.F4.P128", product.ToString());
        Assert.Equal((byte)128, product.Index);
    }

    [Fact]
    public void Cropped_middle_levels_and_direct_project_to_product_addresses_work()
    {
        // 四层全禁：产品位直接挂在项目根下。
        var directProduct = TopologyAddress.ForProduct(12);
        Assert.Equal(TopologyAddress.Create(product: 12), directProduct);
        Assert.Equal(TopologyAddress.Root.Child(TopologyLevel.Product, 12), directProduct);
        Assert.Equal(TopologyLevel.Product, directProduct.Level);
        Assert.Equal((byte)12, directProduct.Index);
        Assert.Equal("P12", directProduct.ToString());
        Assert.Equal(TopologyAddress.Root, directProduct.Parent);
        Assert.True(directProduct.MatchesLevels(TopologyMiddleLevels.None));
        Assert.False(directProduct.MatchesLevels(TopologyMiddleLevels.Cabinet));
        Assert.False(directProduct.HasLevel(TopologyLevel.Cabinet));
        Assert.True(directProduct.HasLevel(TopologyLevel.Product));

        // 禁用槽位与治具位，产品位直接挂在层下。
        var partialProduct = TopologyAddress.Create(cabinet: 1, layer: 2, product: 5);
        var partialLayer = TopologyAddress.ForLayer(1, 2);
        Assert.Equal("C1.L2.P5", partialProduct.ToString());
        Assert.Equal(partialLayer, partialProduct.Parent);
        Assert.Equal(TopologyAddress.ForCabinet(1), partialLayer.Parent);
        Assert.True(partialProduct.MatchesLevels(TopologyMiddleLevels.Cabinet | TopologyMiddleLevels.Layer));
        Assert.False(partialProduct.MatchesLevels(TopologyMiddleLevels.All));
        Assert.False(partialProduct.MatchesLevels(TopologyMiddleLevels.Cabinet));

        // 被裁剪省略的中间层不存在祖先。
        Assert.False(partialProduct.TryGetAncestor(TopologyLevel.Slot, out _));
        Assert.Throws<InvalidOperationException>(() => partialProduct.GetAncestor(TopologyLevel.Slot));
        Assert.True(partialProduct.TryGetAncestor(TopologyLevel.Layer, out var layerAncestor));
        Assert.Equal(partialLayer, layerAncestor);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(129)]
    [InlineData(255)]
    public void Invalid_index_is_rejected(byte invalidIndex)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TopologyAddress.ForCabinet(invalidIndex));
        Assert.Throws<ArgumentOutOfRangeException>(() => TopologyAddress.ForProduct(invalidIndex));
        Assert.Throws<ArgumentOutOfRangeException>(() => TopologyAddress.Root.Child(TopologyLevel.Product, invalidIndex));
    }

    [Fact]
    public void Create_rejects_index_above_128_and_child_rejects_non_deeper_level()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TopologyAddress.Create(cabinet: 129));
        Assert.Throws<ArgumentOutOfRangeException>(() => TopologyAddress.Create(product: 200));

        var slot = TopologyAddress.ForSlot(1, 1, 1);
        Assert.Throws<InvalidOperationException>(() => slot.Child(TopologyLevel.Project, 1));
        Assert.Throws<InvalidOperationException>(() => slot.Child(TopologyLevel.Layer, 1));
        Assert.Throws<InvalidOperationException>(() => slot.Child(TopologyLevel.Slot, 1));

        var product = TopologyAddress.ForProduct(1);
        Assert.Throws<InvalidOperationException>(() => product.Child(TopologyLevel.Product, 1));
    }

    [Fact]
    public void Ancestor_and_descendant_relations_handle_cropped_and_mismatched_levels()
    {
        var c1 = TopologyAddress.ForCabinet(1);
        var c1F1 = TopologyAddress.Create(cabinet: 1, fixture: 1);
        var c1F1P2 = TopologyAddress.Create(cabinet: 1, fixture: 1, product: 2);
        var standaloneF1 = TopologyAddress.Create(fixture: 1);
        var standaloneF1P2 = TopologyAddress.Create(fixture: 1, product: 2);

        Assert.True(TopologyAddress.Root.IsAncestorOf(c1F1P2));
        Assert.True(TopologyAddress.Root.IsAncestorOf(standaloneF1P2));
        Assert.True(c1.IsAncestorOf(c1F1P2));
        Assert.True(c1F1.IsAncestorOf(c1F1P2));
        Assert.True(c1F1P2.IsDescendantOf(c1));

        // 不同裁剪结构的 F1 与 C1.F1.P2 不构成祖先关系。
        Assert.False(standaloneF1.IsAncestorOf(c1F1P2));
        Assert.False(c1.IsAncestorOf(standaloneF1P2));
        Assert.True(standaloneF1.IsAncestorOf(standaloneF1P2));

        Assert.Throws<ArgumentOutOfRangeException>(() => c1.GetAncestor(TopologyLevel.Layer));
    }

    [Fact]
    public void Ordering_matches_preorder_tree_traversal_and_dictionary_keys_work()
    {
        TopologyAddress[] expectedOrder =
        [
            TopologyAddress.Root,
            TopologyAddress.ForProduct(1),
            TopologyAddress.ForProduct(2),
            TopologyAddress.Create(fixture: 1),
            TopologyAddress.Create(fixture: 1, product: 1),
            TopologyAddress.ForCabinet(1),
            TopologyAddress.Create(cabinet: 1, product: 1),
            TopologyAddress.ForLayer(1, 1),
            TopologyAddress.Create(cabinet: 1, layer: 1, product: 1),
            TopologyAddress.ForCabinet(2),
            TopologyAddress.ForCabinet(128),
        ];

        var shuffled = expectedOrder.Reverse().ToArray();
        Array.Sort(shuffled);
        Assert.Equal(expectedOrder, shuffled);

        for (var i = 0; i < expectedOrder.Length - 1; i++)
        {
            Assert.True(expectedOrder[i] < expectedOrder[i + 1]);
            Assert.True(expectedOrder[i] <= expectedOrder[i + 1]);
            Assert.True(expectedOrder[i + 1] > expectedOrder[i]);
            Assert.True(expectedOrder[i + 1] >= expectedOrder[i]);
        }

        var map = expectedOrder.ToDictionary(addr => addr, addr => addr.ToString());
        Assert.Equal(expectedOrder.Length, map.Count);
        Assert.Equal("P2", map[TopologyAddress.ForProduct(2)]);
    }

    [Theory]
    [InlineData("ROOT", "ROOT")]
    [InlineData("root", "ROOT")]
    [InlineData("P1", "P1")]
    [InlineData("p128", "P128")]
    [InlineData("F2.P8", "F2.P8")]
    [InlineData("L1.S3.P4", "L1.S3.P4")]
    [InlineData("C1.P5", "C1.P5")]
    [InlineData("C1.L2.P5", "C1.L2.P5")]
    [InlineData("C1", "C1")]
    [InlineData("c128", "C128")]
    [InlineData("C1.L2.S3.F4.P128", "C1.L2.S3.F4.P128")]
    [InlineData("c1.l2.s3.f4.p5", "C1.L2.S3.F4.P5")]
    public void Parse_and_try_parse_round_trip_valid_addresses(string input, string canonical)
    {
        Assert.True(TopologyAddress.TryParse(input, out var parsed));
        Assert.Equal(canonical, parsed.ToString());
        Assert.Equal(parsed, TopologyAddress.Parse(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" C1")]
    [InlineData("C1 ")]
    [InlineData("C0")]
    [InlineData("P0")]
    [InlineData("P129")]
    [InlineData("C129")]
    [InlineData("C-1")]
    [InlineData("C+1")]
    [InlineData("C")]
    [InlineData("C1.")]
    [InlineData("C1..L2")]
    [InlineData("C1.C2")]
    [InlineData("P1.C1")]
    [InlineData("L2.C1")]
    [InlineData("F1.S1.P1")]
    [InlineData("C1.L1.S1.F1.P1.X1")]
    [InlineData("ROOT.P1")]
    [InlineData("C1.L0")]
    public void Parse_and_try_parse_reject_invalid_addresses(string? input)
    {
        Assert.False(TopologyAddress.TryParse(input, out var result));
        Assert.Equal(default, result);

        if (input is not null)
        {
            Assert.False(TopologyAddress.TryParse(input.AsSpan(), out _));
            Assert.Throws<FormatException>(() => TopologyAddress.Parse(input));
        }
    }

    [Fact]
    public void Topology_rules_validate_levels_and_all_sixteen_middle_level_masks()
    {
        Assert.False(TopologyLevel.Project.IsPhysical());
        Assert.False(TopologyLevel.Project.IsOptionalMiddleLevel());
        Assert.False(TopologyLevel.Project.CanDisableNode());

        TopologyLevel[] optionalMiddle =
        [
            TopologyLevel.Cabinet,
            TopologyLevel.Layer,
            TopologyLevel.Slot,
            TopologyLevel.Fixture,
        ];

        foreach (var level in optionalMiddle)
        {
            Assert.True(level.IsPhysical());
            Assert.True(level.IsOptionalMiddleLevel());
            Assert.True(level.CanDisableNode());
            Assert.True(level.CanHaveChildren());
            Assert.Equal(128, level.GetMaxChildren());
        }

        Assert.True(TopologyLevel.Product.IsPhysical());
        Assert.False(TopologyLevel.Product.IsOptionalMiddleLevel());
        Assert.True(TopologyLevel.Product.CanDisableNode());
        Assert.False(TopologyLevel.Product.CanHaveChildren());
        Assert.Equal(0, TopologyLevel.Product.GetMaxChildren());

        for (var mask = 0; mask < 16; mask++)
        {
            var middle = (TopologyMiddleLevels)mask;
            Assert.True(TopologyRules.IsValidMiddleLevels(middle));
            var active = middle.GetActiveLevels();
            Assert.Equal(TopologyLevel.Project, active[0]);
            Assert.Equal(TopologyLevel.Product, active[^1]);
            Assert.True(middle.IsLevelEnabled(TopologyLevel.Project));
            Assert.True(middle.IsLevelEnabled(TopologyLevel.Product));
        }

        var invalidMiddle = (TopologyMiddleLevels)99;
        Assert.False(TopologyRules.IsValidMiddleLevels(invalidMiddle));
        Assert.Throws<ArgumentOutOfRangeException>(() => invalidMiddle.GetActiveLevels());
        Assert.Throws<ArgumentOutOfRangeException>(() => invalidMiddle.IsLevelEnabled(TopologyLevel.Cabinet));
    }
}
