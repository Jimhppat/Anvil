using Anvil.Kernel.ChannelMapping;
using Anvil.Kernel.Topology;
using Anvil.Persistence.ChannelMapping;
using Anvil.Persistence.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;

namespace Anvil.Persistence.Tests;

public class SqliteProjectChannelMappingStoreTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Save_and_load_preserve_channels_sharing_order_and_unmapped_nodes()
    {
        using var temp = new TempSqliteDb();
        var db = await temp.CreateInitializedDatabaseAsync();
        var projectStore = new SqliteProjectTopologyStore(db);
        var mappingStore = new SqliteProjectChannelMappingStore(db);

        var tree = TopologyTree.CreateUniform(
            TopologyMiddleLevels.Cabinet | TopologyMiddleLevels.Layer,
            1,
            2,
            2);

        var c1 = TopologyAddress.ForCabinet(1);
        var p1 = TopologyAddress.Parse("C1.L1.P1");
        var p2 = TopologyAddress.Parse("C1.L1.P2");
        var p3 = TopologyAddress.Parse("C1.L2.P1");

        var chBus = new ChannelId("ch-bus-1");
        var chPwr = new ChannelId("ch-pwr-1");
        var chSpare = new ChannelId("ch-spare-1");

        // 项目未创建前禁止读写。
        await Assert.ThrowsAsync<KeyNotFoundException>(() => mappingStore.LoadAsync("proj-1", tree, TestToken));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => mappingStore.SaveAsync("proj-1", tree, [], [], TestToken));

        await projectStore.CreateAsync("proj-1", "测试项目", tree, TestToken);

        // 尚未保存映射时，加载返回空通道列表与全未映射静态表。
        var initial = await mappingStore.LoadAsync("proj-1", tree, TestToken);
        Assert.Empty(initial.Channels);
        Assert.Equal(0, initial.Map.MappedNodeCount);
        Assert.Equal(tree.TotalNodeCount - 1, initial.Map.UnmappedNodeCount);

        ProjectChannelDefinition[] channels =
        [
            new(chBus, " 1号RS485总线 ", " Serial ", """{"port":"COM3","baudRate":115200}"""),
            new(chPwr, "1号程控电源-CH1", "Tcp", """{"host":"192.168.1.10","port":502,"channel":1}"""),
            new(chSpare, "备用通道", "Serial"),
        ];

        NodeChannelBinding[] bindings =
        [
            new(c1, [chBus]),
            new(p1, [chPwr, chBus]),
            new(p2, [chBus]),
        ];

        var saved = await mappingStore.SaveAsync("proj-1", tree, channels, bindings, TestToken);
        Assert.Equal(3, saved.Channels.Length);
        Assert.Equal("1号RS485总线", saved.Channels[0].Name);
        Assert.Equal("Serial", saved.Channels[0].Kind);
        Assert.Equal("{}", saved.Channels[2].ConfigJson);

        // 核对底层表数据。
        await using (var conn = new SqliteConnection(temp.ConnectionString))
        {
            await conn.OpenAsync(TestToken);
            var chCount = await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM project_channels WHERE project_id = 'proj-1';");
            var mapCount = await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM project_channel_mappings WHERE project_id = 'proj-1';");
            Assert.Equal(3, chCount);
            Assert.Equal(4, mapCount);
        }

        // 重启后重新加载，顺序、共享关系与未映射标记完全一致。
        var reloadedProject = await projectStore.GetAsync("proj-1", TestToken);
        var loaded = await mappingStore.LoadAsync("proj-1", reloadedProject.Tree, TestToken);

        Assert.Equal(saved.Channels, loaded.Channels);
        Assert.Equal([chPwr, chBus], loaded.Map.GetChannels(p1));
        Assert.Equal([chBus], loaded.Map.GetChannels(p2));
        Assert.True(loaded.Map.IsSharedChannel(chBus));
        Assert.Equal([c1, p1, p2], loaded.Map.GetNodes(chBus).Select(n => n.Address).ToArray());
        Assert.True(loaded.Map.IsUnmapped(p3));
        Assert.False(loaded.Map.ContainsChannel(chSpare));
    }

    [Fact]
    public async Task Save_supports_overwrite_clear_and_rolls_back_on_invalid_input()
    {
        using var temp = new TempSqliteDb();
        var db = await temp.CreateInitializedDatabaseAsync();
        var projectStore = new SqliteProjectTopologyStore(db);
        var mappingStore = new SqliteProjectChannelMappingStore(db);

        var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.None, 2);
        var p1 = TopologyAddress.ForProduct(1);
        var p2 = TopologyAddress.ForProduct(2);
        await projectStore.CreateAsync("proj-edit", "可编辑项目", tree, TestToken);

        var ch1 = new ChannelId("ch-1");
        var ch2 = new ChannelId("ch-2");
        var ch3 = new ChannelId("ch-3");

        // 第 1 版保存。
        await mappingStore.SaveAsync(
            "proj-edit",
            tree,
            [new(ch1, "通道1", "Serial"), new(ch2, "通道2", "Tcp")],
            [new(p1, [ch1, ch2])],
            TestToken);

        // 第 2 版停机覆盖保存：删 ch2、增 ch3、改映射。
        await mappingStore.SaveAsync(
            "proj-edit",
            tree,
            [new(ch1, "通道1-改名", "Serial"), new(ch3, "通道3", "Sdk")],
            [new(p2, [ch3, ch1])],
            TestToken);

        var v2 = await mappingStore.LoadAsync("proj-edit", tree, TestToken);
        Assert.Equal([ch1, ch3], v2.Channels.Select(c => c.Id).ToArray());
        Assert.Equal("通道1-改名", v2.Channels[0].Name);
        Assert.True(v2.Map.IsUnmapped(p1));
        Assert.Equal([ch3, ch1], v2.Map.GetChannels(p2));

        // 各类非法提交均失败且不破坏已保存的第 2 版。
        await Assert.ThrowsAsync<KeyNotFoundException>(() => mappingStore.SaveAsync(
            "proj-edit",
            tree,
            [new(ch1, "通道1", "Serial")],
            [new(p1, [new ChannelId("ch-missing")])],
            TestToken));

        await Assert.ThrowsAsync<InvalidOperationException>(() => mappingStore.SaveAsync(
            "proj-edit",
            tree,
            [new(ch1, "同名通道", "Serial"), new(ch2, " 同名通道 ", "Tcp")],
            [],
            TestToken));

        await Assert.ThrowsAsync<InvalidOperationException>(() => mappingStore.SaveAsync(
            "proj-edit",
            tree,
            [new(ch1, "通道1", "Serial")],
            [new(p1, [ch1]), new(p1, [ch1])],
            TestToken));

        var wrongTree = TopologyTree.CreateUniform(TopologyMiddleLevels.None, 3);
        await Assert.ThrowsAsync<ArgumentException>(() => mappingStore.SaveAsync(
            "proj-edit",
            wrongTree,
            [new(ch1, "通道1", "Serial")],
            [new(p1, [ch1])],
            TestToken));

        var stillV2 = await mappingStore.LoadAsync("proj-edit", tree, TestToken);
        Assert.Equal([ch3, ch1], stillV2.Map.GetChannels(p2));

        // 清空配置也合法。
        var cleared = await mappingStore.SaveAsync("proj-edit", tree, [], [], TestToken);
        Assert.Empty(cleared.Channels);
        Assert.Equal(0, cleared.Map.BindingCount);
    }

    [Fact]
    public async Task Projects_are_isolated_and_deleting_project_cascades_channel_data()
    {
        using var temp = new TempSqliteDb();
        var db = await temp.CreateInitializedDatabaseAsync();
        var projectStore = new SqliteProjectTopologyStore(db);
        var mappingStore = new SqliteProjectChannelMappingStore(db);

        var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.None, 2);
        var p1 = TopologyAddress.ForProduct(1);
        var sameChannelId = new ChannelId("ch-1");

        await projectStore.CreateAsync("proj-a", "项目A", tree, TestToken);
        await projectStore.CreateAsync("proj-b", "项目B", tree, TestToken);

        await mappingStore.SaveAsync(
            "proj-a",
            tree,
            [new(sameChannelId, "串口1", "Serial", """{"port":"COM1"}""")],
            [new(p1, [sameChannelId])],
            TestToken);

        await mappingStore.SaveAsync(
            "proj-b",
            tree,
            [new(sameChannelId, "串口1", "Serial", """{"port":"COM2"}""")],
            [new(p1, [sameChannelId])],
            TestToken);

        Assert.True(await projectStore.DeleteAsync("proj-a", TestToken));

        await using (var conn = new SqliteConnection(temp.ConnectionString))
        {
            await conn.OpenAsync(TestToken);
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM project_channels WHERE project_id = 'proj-a';"));
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM project_channel_mappings WHERE project_id = 'proj-a';"));
        }

        var loadedB = await mappingStore.LoadAsync("proj-b", tree, TestToken);
        Assert.Single(loadedB.Channels);
        Assert.Contains("COM2", loadedB.Channels[0].ConfigJson);
    }

    [Fact]
    public async Task Load_detects_tampered_rows_and_schema_rejects_invalid_constraints()
    {
        using var temp = new TempSqliteDb();
        var db = await temp.CreateInitializedDatabaseAsync();
        var projectStore = new SqliteProjectTopologyStore(db);
        var mappingStore = new SqliteProjectChannelMappingStore(db);

        var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.None, 2);
        var p1 = TopologyAddress.ForProduct(1);
        var ch1 = new ChannelId("ch-1");

        await projectStore.CreateAsync("proj-bad", "脏数据检测", tree, TestToken);
        await mappingStore.SaveAsync(
            "proj-bad",
            tree,
            [new(ch1, "通道1", "Serial")],
            [new(p1, [ch1])],
            TestToken);

        await using var conn = new SqliteConnection(temp.ConnectionString);
        await conn.OpenAsync(TestToken);
        await conn.ExecuteAsync("PRAGMA foreign_keys = ON;");

        // 数据库层约束直接拦下 ROOT、超 255 序号与悬空通道外键。
        await Assert.ThrowsAsync<SqliteException>(() => conn.ExecuteAsync(
            "INSERT INTO project_channel_mappings (project_id, address, channel_id, sort_order) VALUES ('proj-bad', 'ROOT', 'ch-1', 0);"));
        await Assert.ThrowsAsync<SqliteException>(() => conn.ExecuteAsync(
            "INSERT INTO project_channel_mappings (project_id, address, channel_id, sort_order) VALUES ('proj-bad', 'P2', 'ch-1', 256);"));
        await Assert.ThrowsAsync<SqliteException>(() => conn.ExecuteAsync(
            "INSERT INTO project_channel_mappings (project_id, address, channel_id, sort_order) VALUES ('proj-bad', 'P2', 'ch-ghost', 0);"));

        // 手改 sort_order 造成断号时，重建校验抛 InvalidDataException。
        await conn.ExecuteAsync(
            "UPDATE project_channel_mappings SET sort_order = 3 WHERE project_id = 'proj-bad' AND address = 'P1';");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            mappingStore.LoadAsync("proj-bad", tree, TestToken));

        // 恢复序号后改坏通道字段，重建校验同样拦截。
        await conn.ExecuteAsync(
            "UPDATE project_channel_mappings SET sort_order = 0 WHERE project_id = 'proj-bad' AND address = 'P1';");
        await conn.ExecuteAsync(
            "UPDATE project_channels SET kind = '   ' WHERE project_id = 'proj-bad' AND id = 'ch-1';");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            mappingStore.LoadAsync("proj-bad", tree, TestToken));
    }

    [Fact]
    public async Task Concurrent_overwrites_and_loads_always_return_consistent_snapshots()
    {
        using var temp = new TempSqliteDb();
        var db = await temp.CreateInitializedDatabaseAsync();
        var projectStore = new SqliteProjectTopologyStore(db);
        var mappingStore = new SqliteProjectChannelMappingStore(db);

        var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.None, 2);
        var p1 = TopologyAddress.ForProduct(1);
        await projectStore.CreateAsync("proj-race", "并发测试", tree, TestToken);

        var chA = new ChannelId("ch-a");
        var chB = new ChannelId("ch-b");

        await mappingStore.SaveAsync(
            "proj-race",
            tree,
            [new(chA, "A", "Serial")],
            [new(p1, [chA])],
            TestToken);

        var writer = Task.Run(async () =>
        {
            for (var i = 0; i < 20; i++)
            {
                var id = i % 2 == 0 ? chA : chB;
                await mappingStore.SaveAsync(
                    "proj-race",
                    tree,
                    [new(id, $"CH-{id}", "Serial")],
                    [new(p1, [id])],
                    TestToken);
            }
        }, TestToken);

        var reader = Task.Run(async () =>
        {
            for (var i = 0; i < 40; i++)
            {
                var snapshot = await mappingStore.LoadAsync("proj-race", tree, TestToken);
                Assert.Single(snapshot.Channels);
                Assert.Equal([snapshot.Channels[0].Id], snapshot.Map.GetChannels(p1));
            }
        }, TestToken);

        await Task.WhenAll(writer, reader);
    }
}
