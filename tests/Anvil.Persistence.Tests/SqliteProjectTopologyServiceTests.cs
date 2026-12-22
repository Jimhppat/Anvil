using Anvil.Application.Topology;
using Anvil.Kernel.Topology;
using Anvil.Persistence.Sqlite;

namespace Anvil.Persistence.Tests;

public class SqliteProjectTopologyServiceTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task End_to_end_ui_workflow_through_facade_service_works_cleanly()
    {
        using var temp = new TempSqliteDb();
        var db = await temp.CreateInitializedDatabaseAsync();
        IProjectTopologyService service = new SqliteProjectTopologyService(db);

        // 1. 新建项目拓扑结构（此时控制组尚未锁定）。
        var tree = TopologyTree.CreateUniform(
            TopologyMiddleLevels.Cabinet | TopologyMiddleLevels.Layer,
            2,
            2,
            3);

        var workspace = await service.CreateProjectAsync(" 一期老化房 ", tree, "proj-ui", TestToken);
        Assert.Equal("一期老化房", workspace.Name);
        Assert.False(workspace.IsControlGroupsLocked);

        var listBeforeCommit = await service.ListProjectsAsync(TestToken);
        Assert.Single(listBeforeCommit);
        Assert.False(listBeforeCommit[0].IsControlGroupsLocked);

        // 2. 开启可视化分配草稿，交互编辑并一次性提交锁定。
        var draft = service.CreateAllocationDraft(workspace);
        var g1 = draft.CreateGroup("1号柜1层组", "g-1");
        var g2 = draft.CreateGroup("2号柜抽检组", "g-2");
        draft.AssignNode(g1.Id, TopologyAddress.Parse("C1.L1"));
        draft.AssignNode(g2.Id, TopologyAddress.Parse("C2.L2.P1"));

        var committed = await service.CommitAllocationDraftAsync(workspace, draft, TestToken);
        Assert.True(workspace.IsControlGroupsLocked);
        Assert.Same(committed, workspace.ControlGroups);

        // 提交锁定后禁止再次开启草稿或二次提交。
        Assert.Throws<InvalidOperationException>(() => service.CreateAllocationDraft(workspace));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CommitAllocationDraftAsync(workspace, draft, TestToken));

        var listAfterCommit = await service.ListProjectsAsync(TestToken);
        Assert.True(listAfterCommit[0].IsControlGroupsLocked);

        // 3. 运行期切换单节点禁用，模拟重启重新打开工作区。
        var disabledAddr = TopologyAddress.Parse("C1.L1.P2");
        Assert.True(await service.SetNodeEnabledAsync(workspace, disabledAddr, false, TestToken));

        var reopened = await service.OpenProjectAsync("proj-ui", TestToken);
        Assert.True(reopened.IsControlGroupsLocked);
        Assert.Equal(2, reopened.ControlGroups!.Groups.Length);
        Assert.False(reopened.State.IsEnabled(disabledAddr));

        var enabledInGroup1 = reopened.ControlGroups.GroupSet
            .GetGroup("g-1")
            .GetEnabledNodes(reopened.State, TopologyLevel.Product)
            .Select(n => n.Address.ToString())
            .ToArray();
        Assert.Equal(["C1.L1.P1", "C1.L1.P3"], enabledInGroup1);

        // 4. 删除项目。
        Assert.True(await service.DeleteProjectAsync("proj-ui", TestToken));
        Assert.Empty(await service.ListProjectsAsync(TestToken));
    }
}
