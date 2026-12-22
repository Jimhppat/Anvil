using System.Reflection;
using Anvil.Persistence.Sqlite;
using Microsoft.Data.Sqlite;

namespace Anvil.Persistence.Tests;

internal sealed class TempSqliteDb : IDisposable
{
    private readonly string _directory;

    public TempSqliteDb()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"anvil-test-{Guid.CreateVersion7():N}");
        Directory.CreateDirectory(_directory);
        FilePath = Path.Combine(_directory, "topology.db");
        ConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = FilePath,
            Pooling = false,
        }.ToString();
    }

    public string FilePath { get; }
    public string ConnectionString { get; }

    public async Task<SqliteTopologyDatabase> CreateInitializedDatabaseAsync()
    {
        var db = new SqliteTopologyDatabase(ConnectionString);
        await db.InitializeAsync(TestContext.Current.CancellationToken);
        return db;
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}

public class PersistenceDependencyTests
{
    // 持久化适配层只依赖核心层，与硬件适配层互不依赖。
    [Fact]
    public void Persistence_does_not_reference_hardware()
    {
        var referenced = Assembly.Load("Anvil.Persistence")
            .GetReferencedAssemblies()
            .Select(a => a.Name)
            .ToArray();

        Assert.Contains("Anvil.Kernel", referenced);
        Assert.DoesNotContain("Anvil.Hardware", referenced);
    }
}
