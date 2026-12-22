using Anvil.Application.Topology;
using Anvil.Kernel.Topology;

namespace Anvil.Application.Tests;

public class ControlGroupAllocationDraftTests
{
    [Fact]
    public void Draft_computes_all_six_visual_tree_states_and_upgrades_partial_parent()
    {
        var tree = TopologyTree.CreateUniform(
            TopologyMiddleLevels.Cabinet | TopologyMiddleLevels.Layer,
            1,
            2,
            2);

        var draft = new ControlGroupAllocationDraft("proj-1", tree);
        var changeCount = 0;
        draft.Changed += _ => changeCount++;

        // 0 个控制组时禁止提交保存锁定。
        var emptyValidation = draft.Validate();
        Assert.False(emptyValidation.CanCommit);
        Assert.Throws<InvalidOperationException>(() => draft.ToDefinitions());

        var gA = draft.CreateGroup(" 高温A组 ", "g-a");
        var gB = draft.CreateGroup("低温B组", "g-b");
        Assert.Equal("高温A组", gA.Name);

        // 新建了空组但尚未分配节点时，同样禁止提交保存锁定。
        Assert.False(draft.Validate().CanCommit);

        // A 组与 B 组分别单选一个产品位。
        Assert.True(draft.AssignNode(gA.Id, TopologyAddress.Parse("C1.L1.P1")));
        Assert.False(draft.AssignNode(gA.Id, TopologyAddress.Parse("C1.L1.P1")));
        Assert.True(draft.AssignNode(gB.Id, TopologyAddress.Parse("C1.L2.P1")));

        // 激活编辑 A 组视角下校验全部界面交互状态。
        var rootUi = draft.GetNodeUiState(TopologyAddress.Root, gA.Id);
        Assert.Equal(DraftNodeSelectionState.NotApplicable, rootUi.State);
        Assert.False(rootUi.CanAssign);

        var c1Ui = draft.GetNodeUiState(TopologyAddress.ForCabinet(1), gA.Id);
        Assert.Equal(DraftNodeSelectionState.BlockedByOtherGroupDescendant, c1Ui.State);
        Assert.False(c1Ui.CanAssign);

        var l1Ui = draft.GetNodeUiState(TopologyAddress.Parse("C1.L1"), gA.Id);
        Assert.Equal(DraftNodeSelectionState.PartiallyInActiveGroup, l1Ui.State);
        Assert.True(l1Ui.CanAssign);

        var l1P1Ui = draft.GetNodeUiState(TopologyAddress.Parse("C1.L1.P1"), gA.Id);
        Assert.Equal(DraftNodeSelectionState.SelectedRoot, l1P1Ui.State);
        Assert.True(l1P1Ui.CanUnassign);

        var l1P2Ui = draft.GetNodeUiState(TopologyAddress.Parse("C1.L1.P2"), gA.Id);
        Assert.Equal(DraftNodeSelectionState.Available, l1P2Ui.State);
        Assert.True(l1P2Ui.CanAssign);

        var l2P1Ui = draft.GetNodeUiState(TopologyAddress.Parse("C1.L2.P1"), gA.Id);
        Assert.Equal(DraftNodeSelectionState.OwnedByOtherGroup, l2P1Ui.State);
        Assert.Equal("低温B组", l2P1Ui.OwnerGroupName);
        Assert.False(l2P1Ui.CanAssign);

        // 未选激活组时，空闲节点状态为 Available 但禁勾。
        var noActiveUi = draft.GetNodeUiState(TopologyAddress.Parse("C1.L1.P2"), activeGroupId: null);
        Assert.Equal(DraftNodeSelectionState.Available, noActiveUi.State);
        Assert.False(noActiveUi.CanAssign);

        // 点击半选父节点，自动升级整层勾选并吸收原零散子节点。
        Assert.True(draft.AssignNode(gA.Id, TopologyAddress.Parse("C1.L1")));
        var upgradedGroupA = draft.GetGroup(gA.Id);
        Assert.Equal([TopologyAddress.Parse("C1.L1")], upgradedGroupA.AssignedRoots);
        Assert.Equal(3, upgradedGroupA.TotalNodeCount);
        Assert.Equal(2, upgradedGroupA.ProductCount);

        var inheritedP2Ui = draft.GetNodeUiState(TopologyAddress.Parse("C1.L1.P2"), gA.Id);
        Assert.Equal(DraftNodeSelectionState.SelectedInherited, inheritedP2Ui.State);
        Assert.Equal(TopologyAddress.Parse("C1.L1"), inheritedP2Ui.InheritedFrom);
        Assert.False(inheritedP2Ui.CanUnassign);

        // 继承子节点禁止单独抠除；所有组非空后校验通过可提交。
        Assert.Throws<InvalidOperationException>(() =>
            draft.UnassignNode(gA.Id, TopologyAddress.Parse("C1.L1.P2")));
        Assert.True(draft.Validate().CanCommit);
        Assert.Equal(3, draft.AssignedProductCount);
        Assert.Equal(1, draft.UnassignedProductCount);
        Assert.True(changeCount >= 4);
    }

    [Fact]
    public void Draft_enforces_unique_group_names_and_releases_nodes_on_unassign_or_remove()
    {
        var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.None, 4);
        var draft = new ControlGroupAllocationDraft("proj-2", tree);

        var g1 = draft.CreateGroup("GroupA");
        var g2 = draft.CreateGroup("GroupB");

        // 同项目内重名（忽略大小写与首尾空白）在创建与改名时均被拦截。
        Assert.Throws<InvalidOperationException>(() => draft.CreateGroup(" groupa "));
        Assert.Throws<InvalidOperationException>(() => draft.RenameGroup(g2.Id, "GROUPA"));

        var renamed = draft.RenameGroup(g2.Id, "GroupC");
        Assert.Equal("GroupC", renamed.Name);
        Assert.Throws<InvalidOperationException>(() => draft.CreateGroup("GroupC"));

        // 跨组抢选被拦截；取消勾选后另一组可正常勾选。
        draft.AssignNode(g1.Id, TopologyAddress.ForProduct(1));
        Assert.Throws<InvalidOperationException>(() =>
            draft.AssignNode(g2.Id, TopologyAddress.ForProduct(1)));

        Assert.True(draft.UnassignNode(g1.Id, TopologyAddress.ForProduct(1)));
        Assert.True(draft.AssignNode(g2.Id, TopologyAddress.ForProduct(1)));

        // 删除 G2 后，其占用的 P1 自动释放回未分配状态。
        Assert.True(draft.RemoveGroup(g2.Id));
        Assert.Equal(0, draft.AssignedNodeCount);
        Assert.Equal(4, draft.UnassignedNodeCount);
        Assert.Equal(4, draft.GetUnassignedNodes(TopologyLevel.Product).Count());

        // 空白 groupId 报错，仅 null 自动生成。
        Assert.Throws<ArgumentException>(() => draft.CreateGroup("GroupD", ""));
        Assert.Throws<ArgumentException>(() => draft.CreateGroup("GroupD", "   "));

        // 提交冻结后，任何修改草稿的操作均被拦截。
        draft.AssignNode(g1.Id, TopologyAddress.ForProduct(1));
        draft.MarkCommitted();
        Assert.True(draft.IsCommitted);
        Assert.Throws<InvalidOperationException>(() => draft.CreateGroup("NewGroup"));
        Assert.Throws<InvalidOperationException>(() => draft.RenameGroup(g1.Id, "Renamed"));
        Assert.Throws<InvalidOperationException>(() => draft.RemoveGroup(g1.Id));
        Assert.Throws<InvalidOperationException>(() => draft.ClearGroupNodes(g1.Id));
        Assert.Throws<InvalidOperationException>(() => draft.AssignNode(g1.Id, TopologyAddress.ForProduct(2)));
        Assert.Throws<InvalidOperationException>(() => draft.UnassignNode(g1.Id, TopologyAddress.ForProduct(1)));
    }
}
