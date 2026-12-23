using System.Data.Common;
using Anvil.Kernel.Topology;
using Anvil.Persistence.ChannelMapping;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Anvil.Persistence.Sqlite;

/// <summary>基于 SQLite + Dapper 的项目通道映射仓储。</summary>
public sealed class SqliteProjectChannelMappingStore : IProjectChannelMappingStore
{
    private const string SelectProjectMiddleLevelsSql = """
        SELECT middle_levels
        FROM projects
        WHERE id = @Id;
        """;

    private const string DeleteMappingsSql = """
        DELETE FROM project_channel_mappings
        WHERE project_id = @ProjectId;
        """;

    private const string DeleteChannelsSql = """
        DELETE FROM project_channels
        WHERE project_id = @ProjectId;
        """;

    private const string InsertChannelSql = """
        INSERT INTO project_channels (project_id, id, name, kind, config_json, sort_order)
        VALUES (@ProjectId, @Id, @Name, @Kind, @ConfigJson, @SortOrder);
        """;

    private const string InsertMappingSql = """
        INSERT INTO project_channel_mappings (project_id, address, channel_id, sort_order)
        VALUES (@ProjectId, @Address, @ChannelId, @SortOrder);
        """;

    private const string SelectChannelsSql = """
        SELECT id AS Id,
               name AS Name,
               kind AS Kind,
               config_json AS ConfigJson
        FROM project_channels
        WHERE project_id = @ProjectId
        ORDER BY sort_order, id;
        """;

    private const string SelectMappingsSql = """
        SELECT address AS Address,
               channel_id AS ChannelId,
               sort_order AS SortOrder
        FROM project_channel_mappings
        WHERE project_id = @ProjectId
        ORDER BY address, sort_order, channel_id;
        """;

    private readonly SqliteTopologyDatabase _database;
    private readonly ILogger _logger;

    public SqliteProjectChannelMappingStore(SqliteTopologyDatabase database, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
        _logger = logger ?? database.Logger;
    }

    public async Task<ProjectChannelMapping> SaveAsync(
        string projectId,
        TopologyTree tree,
        IReadOnlyList<ProjectChannelDefinition> channels,
        IReadOnlyList<NodeChannelBinding> bindings,
        CancellationToken cancellationToken = default)
    {
        var normalizedProjectId = SqliteTopologyDatabase.NormalizeRequiredText(projectId, nameof(projectId));
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(bindings);

        var built = ChannelMappingRebuilder.BuildFromDefinitions(normalizedProjectId, tree, channels, bindings);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = SqliteTopologyDatabase.BeginWriteTransaction(connection);

        var middleLevels = await QueryProjectMiddleLevelsOrThrowAsync(
            connection,
            transaction,
            normalizedProjectId,
            cancellationToken).ConfigureAwait(false);

        await PersistedTreeVerifier.VerifyAsync(
            connection,
            transaction,
            normalizedProjectId,
            middleLevels,
            tree,
            cancellationToken).ConfigureAwait(false);

        await ReplacePersistedMappingAsync(
            connection,
            transaction,
            normalizedProjectId,
            built,
            cancellationToken).ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "已保存项目 {ProjectId} 的 {ChannelCount} 条通道与 {BindingCount} 条节点映射（已映射节点={Mapped}）。",
            normalizedProjectId,
            built.Channels.Length,
            built.Map.BindingCount,
            built.Map.MappedNodeCount);

        return built;
    }

    public async Task<ProjectChannelMapping> LoadAsync(
        string projectId,
        TopologyTree tree,
        CancellationToken cancellationToken = default)
    {
        var normalizedProjectId = SqliteTopologyDatabase.NormalizeRequiredText(projectId, nameof(projectId));
        ArgumentNullException.ThrowIfNull(tree);

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        // 读事务保证 WAL 下通道表与映射表在同一快照内读取。
        await using var transaction = connection.BeginTransaction(deferred: true);

        var middleLevels = await QueryProjectMiddleLevelsOrThrowAsync(
            connection,
            transaction,
            normalizedProjectId,
            cancellationToken).ConfigureAwait(false);

        await PersistedTreeVerifier.VerifyAsync(
            connection,
            transaction,
            normalizedProjectId,
            middleLevels,
            tree,
            cancellationToken).ConfigureAwait(false);

        var channelRows = (await connection.QueryAsync<StoredProjectChannelRow>(
            new CommandDefinition(
                SelectChannelsSql,
                new { ProjectId = normalizedProjectId },
                transaction,
                cancellationToken: cancellationToken))
            .ConfigureAwait(false)).AsList();

        var mappingRows = (await connection.QueryAsync<StoredChannelMappingRow>(
            new CommandDefinition(
                SelectMappingsSql,
                new { ProjectId = normalizedProjectId },
                transaction,
                cancellationToken: cancellationToken))
            .ConfigureAwait(false)).AsList();

        return ChannelMappingRebuilder.Rebuild(normalizedProjectId, tree, channelRows, mappingRows);
    }

    private static async Task<int> QueryProjectMiddleLevelsOrThrowAsync(
        SqliteConnection connection,
        DbTransaction transaction,
        string projectId,
        CancellationToken cancellationToken)
    {
        var middleLevels = await connection.QuerySingleOrDefaultAsync<int?>(
            new CommandDefinition(
                SelectProjectMiddleLevelsSql,
                new { Id = projectId },
                transaction,
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        return middleLevels ?? throw new KeyNotFoundException($"项目 {projectId} 不存在，请先创建静态拓扑树。");
    }

    private static async Task ReplacePersistedMappingAsync(
        SqliteConnection connection,
        DbTransaction transaction,
        string projectId,
        ProjectChannelMapping built,
        CancellationToken cancellationToken)
    {
        await connection.ExecuteAsync(
            new CommandDefinition(
                DeleteMappingsSql,
                new { ProjectId = projectId },
                transaction,
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        await connection.ExecuteAsync(
            new CommandDefinition(
                DeleteChannelsSql,
                new { ProjectId = projectId },
                transaction,
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        var channelParams = BuildChannelParameters(projectId, built);
        if (channelParams.Count > 0)
        {
            await connection.ExecuteAsync(
                new CommandDefinition(InsertChannelSql, channelParams, transaction, cancellationToken: cancellationToken))
                .ConfigureAwait(false);
        }

        var mappingParams = BuildMappingParameters(projectId, built);
        if (mappingParams.Count > 0)
        {
            await connection.ExecuteAsync(
                new CommandDefinition(InsertMappingSql, mappingParams, transaction, cancellationToken: cancellationToken))
                .ConfigureAwait(false);
        }
    }

    private static List<InsertChannelParameter> BuildChannelParameters(
        string projectId,
        ProjectChannelMapping built)
    {
        var list = new List<InsertChannelParameter>(built.Channels.Length);
        for (var i = 0; i < built.Channels.Length; i++)
        {
            var ch = built.Channels[i];
            list.Add(new InsertChannelParameter(projectId, ch.Id.Value, ch.Name, ch.Kind, ch.ConfigJson, i));
        }

        return list;
    }

    private static List<InsertMappingParameter> BuildMappingParameters(
        string projectId,
        ProjectChannelMapping built)
    {
        var list = new List<InsertMappingParameter>(built.Map.BindingCount);
        foreach (var node in built.Map.GetMappedNodes())
        {
            var channelIds = built.Map.GetMapping(node).Channels;
            var addressText = node.Address.ToString();
            for (var i = 0; i < channelIds.Length; i++)
            {
                list.Add(new InsertMappingParameter(projectId, addressText, channelIds[i].Value, i));
            }
        }

        return list;
    }

    private sealed record InsertChannelParameter(
        string ProjectId,
        string Id,
        string Name,
        string Kind,
        string ConfigJson,
        int SortOrder);

    private sealed record InsertMappingParameter(
        string ProjectId,
        string Address,
        string ChannelId,
        int SortOrder);
}
