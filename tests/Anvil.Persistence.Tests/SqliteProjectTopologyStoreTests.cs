using Anvil.Kernel.Topology;
using Anvil.Persistence.Sqlite;
using Anvil.Persistence.Topology;
using Dapper;
using Microsoft.Data.Sqlite;

namespace Anvil.Persistence.Tests;

public class SqliteProjectTopologyStoreTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Create_get_list_and_delete_round_trip_explicit_node_rows()
    {
        using var temp = new TempSqliteDb();
        var db = await temp.CreateInitializedDatabaseAsync();
        var store = new SqliteProjectTopologyStore(db);

        // 不规则裁剪树（仅启用柜体+层）与四层全禁直挂项目树。
        var builder = new TopologyBuilder(TopologyMiddleLevels.Cabinet | TopologyMiddleLevels.Layer);
        var c1 = builder.AddChild();
        c1.AddChild().AddChildren(3);
        c1.AddChild();
        builder.AddChild();
        var irregularTree = builder.Build();

        var directTree = TopologyTree.CreateUniform(TopologyMiddleLevels.None, 8);

        await store.CreateAsync("proj-1", "老化项目一号", irregularTree, TestToken);
        await store.CreateAsync("proj-2", "桌面直挂项目", directTree, TestToken);

        // 校验显式节点表：每个节点在数据库中占一行。
        await using (var conn = new SqliteConnection(temp.ConnectionString))
        {
            await conn.OpenAsync(TestToken);
            var rowCount1 = await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM project_topology_nodes WHERE project_id = 'proj-1';");
            var rowCount2 = await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM project_topology_nodes WHERE project_id = 'proj-2';");

            Assert.Equal(irregularTree.TotalNodeCount, rowCount1);
            Assert.Equal(directTree.TotalNodeCount, rowCount2);
        }

        var list = await store.ListAsync(TestToken);
        Assert.Equal(
        [
            new Anvil.Application.Topology.ProjectListItem(
                "proj-1", "老化项目一号", TopologyMiddleLevels.Cabinet | TopologyMiddleLevels.Layer, false),
            new Anvil.Application.Topology.ProjectListItem(
                "proj-2", "桌面直挂项目", TopologyMiddleLevels.None, false),
        ],
        list);

        var loaded1 = await store.GetAsync("proj-1", TestToken);
        Assert.Equal("proj-1", loaded1.Id);
        Assert.Equal("老化项目一号", loaded1.Name);
        Assert.Equal(irregularTree.MiddleLevels, loaded1.Tree.MiddleLevels);
        Assert.Equal(
            irregularTree.GetAllNodes().Select(n => n.Address),
            loaded1.Tree.GetAllNodes().Select(n => n.Address));

        var loaded2 = await store.GetAsync("proj-2", TestToken);
        Assert.Equal(TopologyMiddleLevels.None, loaded2.Tree.MiddleLevels);
        Assert.Equal(8, loaded2.Tree.GetNodeCount(TopologyLevel.Product));
        Assert.Same(loaded2.Tree.Root, loaded2.Tree.GetNode(TopologyAddress.ForProduct(8)).Parent);

        // 重复项目 Id 报错；不存在项目返回 null 或抛异常。
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.CreateAsync("proj-1", "重复项目", TopologyTree.Empty, TestToken));
        Assert.Null(await store.TryGetAsync("missing", TestToken));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => store.GetAsync("missing", TestToken));

        // 删除项目时外键级联删除所有静态节点行。
        Assert.True(await store.DeleteAsync("proj-1", TestToken));
        Assert.False(await store.DeleteAsync("proj-1", TestToken));

        await using (var conn = new SqliteConnection(temp.ConnectionString))
        {
            await conn.OpenAsync(TestToken);
            var remaining = await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM project_topology_nodes WHERE project_id = 'proj-1';");
            Assert.Equal(0, remaining);
        }
    }

    [Fact]
    public async Task Corrupted_database_rows_are_rejected_with_invalid_data_exception()
    {
        using var temp = new TempSqliteDb();
        var db = await temp.CreateInitializedDatabaseAsync();
        var store = new SqliteProjectTopologyStore(db);

        var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.Cabinet, 2, 3);
        await store.CreateAsync("p-gap", "跳号篡改测试", tree, TestToken);
        await store.CreateAsync("p-level", "掩码篡改测试", tree, TestToken);
        await store.CreateAsync("p-addr", "坐标篡改测试", tree, TestToken);

        await using (var conn = new SqliteConnection(temp.ConnectionString))
        {
            await conn.OpenAsync(TestToken);
            await conn.ExecuteAsync("PRAGMA foreign_keys = OFF;");

            // 删掉 C1.P2 制造跳号（剩 P1、P3）。
            await conn.ExecuteAsync(
                "DELETE FROM project_topology_nodes WHERE project_id = 'p-gap' AND address = 'C1.P2';");

            // 篡改项目的中间层掩码，使其与节点行不匹配。
            await conn.ExecuteAsync(
                "UPDATE projects SET middle_levels = 0 WHERE id = 'p-level';");

            // 篡改节点坐标字符串为非法文本。
            await conn.ExecuteAsync(
                "UPDATE project_topology_nodes SET address = 'BAD_NODE' WHERE project_id = 'p-addr' AND address = 'C1.P1';");
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => store.GetAsync("p-gap", TestToken));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.GetAsync("p-level", TestToken));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.GetAsync("p-addr", TestToken));
    }
}
