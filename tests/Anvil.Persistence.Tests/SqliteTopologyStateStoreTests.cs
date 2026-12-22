using Anvil.Kernel.Topology;
using Anvil.Persistence.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;

namespace Anvil.Persistence.Tests;

public class SqliteTopologyStateStoreTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Disabled_nodes_persist_across_restarts_until_manually_reenabled()
    {
        using var temp = new TempSqliteDb();
        var projectId = Guid.CreateVersion7().ToString();
        var c1Addr = TopologyAddress.ForCabinet(1);
        var p3Addr = TopologyAddress.Parse("C1.L1.P3");
        var c2L2Addr = TopologyAddress.Parse("C2.L2");

        // 首次启动：创建静态拓扑并禁用三个物理节点。
        {
            var db = await temp.CreateInitializedDatabaseAsync();
            var projectStore = new SqliteProjectTopologyStore(db);
            var stateStore = new SqliteTopologyStateStore(db);

            var tree = TopologyTree.CreateUniform(
                TopologyMiddleLevels.Cabinet | TopologyMiddleLevels.Layer,
                2,
                2,
                4);

            await projectStore.CreateAsync(projectId, "高温老化项目", tree, TestToken);
            var state = await stateStore.LoadStateAsync(projectId, tree, TestToken);
            Assert.Equal(16, state.GetEnabledNodeCount(TopologyLevel.Product));

            Assert.True(await stateStore.SetNodeEnabledAsync(projectId, state, p3Addr, false, TestToken));
            Assert.False(await stateStore.SetNodeEnabledAsync(projectId, state, p3Addr, false, TestToken));
            Assert.True(await stateStore.SetNodeEnabledAsync(projectId, state, c1Addr, false, TestToken));
            Assert.True(await stateStore.SetNodeEnabledAsync(projectId, state, c2L2Addr, false, TestToken));

            Assert.Equal(4, state.GetEnabledNodeCount(TopologyLevel.Product));
        }

        // 重启后重新加载：禁用状态完整保留，手动打开才恢复。
        {
            var dbAfterRestart = await temp.CreateInitializedDatabaseAsync();
            var projectStore = new SqliteProjectTopologyStore(dbAfterRestart);
            var stateStore = new SqliteTopologyStateStore(dbAfterRestart);

            var loadedProject = await projectStore.GetAsync(projectId, TestToken);
            var stateAfterRestart = await stateStore.LoadStateAsync(projectId, loadedProject.Tree, TestToken);

            Assert.Equal([c1Addr, p3Addr, c2L2Addr], stateAfterRestart.GetSelfDisabledAddresses());
            Assert.Equal(4, stateAfterRestart.GetEnabledNodeCount(TopologyLevel.Product));
            Assert.False(stateAfterRestart.IsEnabled(c1Addr));
            Assert.False(stateAfterRestart.IsEnabled(p3Addr));
            Assert.False(stateAfterRestart.IsEnabled(c2L2Addr));

            // 手动启用 C1：正常工位恢复，单独禁用的 P3 仍禁用。
            Assert.True(await stateStore.SetNodeEnabledAsync(projectId, stateAfterRestart, c1Addr, true, TestToken));
            Assert.True(stateAfterRestart.IsEnabled(TopologyAddress.Parse("C1.L1.P1")));
            Assert.False(stateAfterRestart.IsEnabled(p3Addr));
            Assert.Equal(11, stateAfterRestart.GetEnabledNodeCount(TopologyLevel.Product));

            // 手动打开 P3 后，再次重启加载验证 P3 已恢复启用。
            Assert.True(await stateStore.SetNodeEnabledAsync(projectId, stateAfterRestart, p3Addr, true, TestToken));
        }

        {
            var dbThirdRun = await temp.CreateInitializedDatabaseAsync();
            var projectStore = new SqliteProjectTopologyStore(dbThirdRun);
            var stateStore = new SqliteTopologyStateStore(dbThirdRun);

            var loadedProject = await projectStore.GetAsync(projectId, TestToken);
            var stateThirdRun = await stateStore.LoadStateAsync(projectId, loadedProject.Tree, TestToken);

            Assert.Equal([c2L2Addr], stateThirdRun.GetSelfDisabledAddresses());
            Assert.True(stateThirdRun.IsEnabled(p3Addr));
            Assert.Equal(12, stateThirdRun.GetEnabledNodeCount(TopologyLevel.Product));
        }
    }

    [Fact]
    public async Task State_store_rejects_root_unknown_projects_and_corrupted_rows()
    {
        using var temp = new TempSqliteDb();
        var db = await temp.CreateInitializedDatabaseAsync();
        var projectStore = new SqliteProjectTopologyStore(db);
        var stateStore = new SqliteTopologyStateStore(db);

        var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.None, 4);
        await projectStore.CreateAsync("p1", "测试项目", tree, TestToken);
        var state = await stateStore.LoadStateAsync("p1", tree, TestToken);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            stateStore.SetNodeEnabledAsync("p1", state, TopologyAddress.Root, false, TestToken));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            stateStore.SetNodeEnabledAsync("p1", state, TopologyAddress.ForProduct(9), false, TestToken));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            stateStore.SetNodeEnabledAsync("unknown", state, TopologyAddress.ForProduct(1), false, TestToken));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            stateStore.SetNodeEnabledAsync("unknown", state, TopologyAddress.ForProduct(1), true, TestToken));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            stateStore.LoadStateAsync("unknown", tree, TestToken));

        // 模拟外部工具关闭外键写入非法禁用坐标，加载时必须拦截。
        await using (var conn = new SqliteConnection(temp.ConnectionString))
        {
            await conn.OpenAsync(TestToken);
            await conn.ExecuteAsync("PRAGMA foreign_keys = OFF;");
            await conn.ExecuteAsync("INSERT INTO project_disabled_nodes (project_id, address) VALUES ('p1', 'P99');");
        }

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            stateStore.LoadStateAsync("p1", tree, TestToken));
    }

    [Fact]
    public async Task Concurrent_persisted_toggles_keep_memory_and_sqlite_strictly_in_sync()
    {
        using var temp = new TempSqliteDb();
        var db = await temp.CreateInitializedDatabaseAsync();
        var projectStore = new SqliteProjectTopologyStore(db);
        var stateStore = new SqliteTopologyStateStore(db);

        var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.Cabinet, 2, 8);
        await projectStore.CreateAsync("p-sync", "并发同步测试", tree, TestToken);
        var liveState = await stateStore.LoadStateAsync("p-sync", tree, TestToken);

        var addresses = tree.GetAllNodes().Where(n => !n.IsRoot).Select(n => n.Address).ToArray();

        var tasks = Enumerable.Range(0, 6).Select(seed => Task.Run(async () =>
        {
            var rng = new Random(2000 + seed);
            for (var i = 0; i < 60; i++)
            {
                var addr = addresses[rng.Next(addresses.Length)];
                var enable = rng.Next(2) == 0;
                await stateStore.SetNodeEnabledAsync("p-sync", liveState, addr, enable, TestToken);
            }
        }));

        await Task.WhenAll(tasks);

        // 重新读库加载的状态与内存实时状态必须完全一致。
        var reloadedState = await stateStore.LoadStateAsync("p-sync", tree, TestToken);
        Assert.Equal(
            liveState.GetSelfDisabledAddresses(),
            reloadedState.GetSelfDisabledAddresses());
        Assert.Equal(liveState.EnabledNodeCount, reloadedState.EnabledNodeCount);
    }
}
