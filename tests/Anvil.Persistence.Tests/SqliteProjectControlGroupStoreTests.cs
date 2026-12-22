using Anvil.Application.Topology;
using Anvil.Kernel.Topology;
using Anvil.Persistence.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;

namespace Anvil.Persistence.Tests;

public class SqliteProjectControlGroupStoreTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Control_groups_require_topology_first_and_persist_explicit_node_allocations()
    {
        using var temp = new TempSqliteDb();
        var db = await temp.CreateInitializedDatabaseAsync();
        var projectStore = new SqliteProjectTopologyStore(db);
        var groupStore = new SqliteProjectControlGroupStore(db);
        var stateStore = new SqliteTopologyStateStore(db);

        var tree = TopologyTree.CreateUniform(
            TopologyMiddleLevels.Cabinet | TopologyMiddleLevels.Layer,
            2,
            2,
            2);

        ControlGroupDefinition[] definitions =
        [
            new("g-1", "1号柜1层整包组", [TopologyAddress.Parse("C1.L1")]),
            new("g-2", "2号柜单点抽检组", [TopologyAddress.Parse("C2.L1.P2")]),
        ];

        // 1. 未创建项目拓扑前，禁止创建控制组。
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            groupStore.CreateAsync("proj-1", tree, definitions, TestToken));

        await projectStore.CreateAsync("proj-1", "老化测试项目", tree, TestToken);

        // 建树后、尚未建控制组前，查询返回 null 或抛异常。
        Assert.Null(await groupStore.TryGetAsync("proj-1", tree, TestToken));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => groupStore.GetAsync("proj-1", tree, TestToken));

        // 2. 禁止零个组、空节点组、同名组或传入其他项目的拓扑树。
        await Assert.ThrowsAsync<ArgumentException>(() =>
            groupStore.CreateAsync("proj-1", tree, [], TestToken));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            groupStore.CreateAsync("proj-1", tree, [new("empty", "空组", [])], TestToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            groupStore.CreateAsync("proj-1", tree, [
                new("a", "高温A组", [TopologyAddress.Parse("C1.L1")]),
                new("b", " 高温a组 ", [TopologyAddress.Parse("C2.L1")]),
            ], TestToken));
        var mismatchedTree = TopologyTree.CreateUniform(TopologyMiddleLevels.None, 4);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            groupStore.CreateAsync("proj-1", mismatchedTree, [new("g", "组", [TopologyAddress.ForProduct(1)])], TestToken));

        // 3. 在拓扑创建后一次性创建静态控制组。
        var created = await groupStore.CreateAsync("proj-1", tree, definitions, TestToken);
        Assert.Equal(2, created.Groups.Length);

        // 静态资源不可二次覆盖写入。
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            groupStore.CreateAsync("proj-1", tree, definitions, TestToken));

        // 4. 直接查库核对显式全节点归属行与未分配标记。
        await using (var conn = new SqliteConnection(temp.ConnectionString))
        {
            await conn.OpenAsync(TestToken);
            var totalRows = await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM project_node_allocations WHERE project_id = 'proj-1';");
            Assert.Equal(tree.TotalNodeCount - 1, totalRows);

            var rootRow = await conn.QuerySingleAsync<(string Kind, string? GroupId)>(
                "SELECT allocation_kind, group_id FROM project_node_allocations WHERE project_id = 'proj-1' AND address = 'C1.L1';");
            Assert.Equal(("AssignedRoot", "g-1"), rootRow);

            var inheritedRow = await conn.QuerySingleAsync<(string Kind, string? GroupId)>(
                "SELECT allocation_kind, group_id FROM project_node_allocations WHERE project_id = 'proj-1' AND address = 'C1.L1.P2';");
            Assert.Equal(("AssignedInherited", "g-1"), inheritedRow);

            var unassignedRow = await conn.QuerySingleAsync<(string Kind, string? GroupId)>(
                "SELECT allocation_kind, group_id FROM project_node_allocations WHERE project_id = 'proj-1' AND address = 'C1.L2.P1';");
            Assert.Equal(("Unassigned", null), unassignedRow);
        }

        // 5. 重启重新读取控制组，并与动态禁用状态正交联动。
        var state = await stateStore.LoadStateAsync("proj-1", tree, TestToken);
        await stateStore.SetNodeEnabledAsync("proj-1", state, TopologyAddress.Parse("C1.L1.P1"), false, TestToken);

        var loadedProject = await projectStore.GetAsync("proj-1", TestToken);
        var loadedGroups = await groupStore.GetAsync("proj-1", loadedProject.Tree, TestToken);
        var reloadedState = await stateStore.LoadStateAsync("proj-1", loadedProject.Tree, TestToken);

        Assert.Equal(["1号柜1层整包组", "2号柜单点抽检组"], loadedGroups.Groups.Select(g => g.Name));
        var g1 = loadedGroups.GroupSet.GetGroup("g-1");
        Assert.Equal(2, g1.GetNodeCount(TopologyLevel.Product));
        Assert.Equal(
            [TopologyAddress.Parse("C1.L1.P2")],
            g1.GetEnabledNodes(reloadedState, TopologyLevel.Product).Select(n => n.Address));
        Assert.True(loadedGroups.GroupSet.IsUnassigned(TopologyAddress.Parse("C1.L2.P1")));

        // 6. 删除项目时，外键自动级联清理控制组和全节点分配表。
        Assert.True(await projectStore.DeleteAsync("proj-1", TestToken));
        await using (var conn = new SqliteConnection(temp.ConnectionString))
        {
            await conn.OpenAsync(TestToken);
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM project_control_groups;"));
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM project_node_allocations;"));
        }
    }

    [Fact]
    public async Task Tampered_control_group_or_allocation_rows_are_rejected_on_load()
    {
        using var temp = new TempSqliteDb();
        var db = await temp.CreateInitializedDatabaseAsync();
        var projectStore = new SqliteProjectTopologyStore(db);
        var groupStore = new SqliteProjectControlGroupStore(db);

        var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.Cabinet, 2, 2);
        await projectStore.CreateAsync("p-tamper-1", "篡改继承标记", tree, TestToken);
        await projectStore.CreateAsync("p-tamper-2", "篡改删除分配行", tree, TestToken);

        ControlGroupDefinition[] defs = [new("g-1", "1号柜组", [TopologyAddress.ForCabinet(1)])];
        await groupStore.CreateAsync("p-tamper-1", tree, defs, TestToken);
        await groupStore.CreateAsync("p-tamper-2", tree, defs, TestToken);

        await using (var conn = new SqliteConnection(temp.ConnectionString))
        {
            await conn.OpenAsync(TestToken);
            await conn.ExecuteAsync("PRAGMA foreign_keys = OFF;");

            // 将继承进组的子节点篡改为未分配状态。
            await conn.ExecuteAsync("""
                UPDATE project_node_allocations
                SET allocation_kind = 'Unassigned', group_id = NULL
                WHERE project_id = 'p-tamper-1' AND address = 'C1.P1';
                """);

            // 删掉一条未分配节点行导致总行数残缺。
            await conn.ExecuteAsync("""
                DELETE FROM project_node_allocations
                WHERE project_id = 'p-tamper-2' AND address = 'C2.P1';
                """);
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => groupStore.GetAsync("p-tamper-1", tree, TestToken));
        await Assert.ThrowsAsync<InvalidDataException>(() => groupStore.GetAsync("p-tamper-2", tree, TestToken));
    }

    [Fact]
    public async Task Irregular_tree_with_same_node_count_but_different_addresses_is_rejected_as_argument_error()
    {
        using var temp = new TempSqliteDb();
        var db = await temp.CreateInitializedDatabaseAsync();
        var projectStore = new SqliteProjectTopologyStore(db);
        var groupStore = new SqliteProjectControlGroupStore(db);

        // 树 A：C1 含 2 产品位、C2 空（5 节点）。
        var builderA = new TopologyBuilder(TopologyMiddleLevels.Cabinet);
        builderA.AddChild().AddChildren(2);
        builderA.AddChild();
        var treeA = builderA.Build();

        // 树 B：C1、C2 各 1 产品位（5 节点）。
        var treeB = TopologyTree.CreateUniform(TopologyMiddleLevels.Cabinet, 2, 1);

        await projectStore.CreateAsync("p-irreg", "异构拓扑校验", treeA, TestToken);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            groupStore.CreateAsync(
                "p-irreg",
                treeB,
                [new("g-1", "组1", [TopologyAddress.ForCabinet(1)])],
                TestToken));

        await groupStore.CreateAsync(
            "p-irreg",
            treeA,
            [new("g-1", "组1", [TopologyAddress.ForCabinet(1)])],
            TestToken);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            groupStore.TryGetAsync("p-irreg", treeB, TestToken));

        // 篡改 middle_levels 后列表查询抛异常。
        await using (var conn = new SqliteConnection(temp.ConnectionString))
        {
            await conn.OpenAsync(TestToken);
            await conn.ExecuteAsync("PRAGMA ignore_check_constraints = ON;");
            await conn.ExecuteAsync("UPDATE projects SET middle_levels = 99 WHERE id = 'p-irreg';");
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => projectStore.ListAsync(TestToken));
    }
}
