using System.Collections.Concurrent;
using Anvil.Kernel.Connectivity;

namespace Anvil.Kernel.Tests.Connectivity;

/// <summary>用真实时钟随机并发调用，验证三条底线始终成立。</summary>
public class ConcurrencyTests
{
    private readonly ConcurrentQueue<string> _violations = new();
    private int _live;
    private int _opened;
    private int _executed;

    [Fact]
    public async Task Random_concurrent_calls_never_overlap_sessions_or_touch_closed_ones()
    {
        var connection = CreateConnection();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => RunWorkerAsync(connection, stop.Token), CancellationToken.None)))
            .Guarded();

        await connection.DisposeAsync().AsTask().Guarded();

        Assert.Empty(_violations);
        Assert.Equal(0, _live);
        Assert.Equal(ConnectionState.Disconnected, connection.State);
        Assert.True(_opened > 10 && _executed > 10, $"覆盖不足：打开 {_opened} 次，读写 {_executed} 次");
    }

    private ManagedConnection<FakeSession> CreateConnection() => new(
        new ConnectionPolicy
        {
            InitialRetryDelay = TimeSpan.FromMilliseconds(1),
            MaxRetryDelay = TimeSpan.FromMilliseconds(2),
        },
        OpenFakeSessionAsync,
        ex => ex is TransientException ? ErrorKind.ChannelTransient : ErrorKind.OperationFailed);

    private async Task<FakeSession> OpenFakeSessionAsync(Action<string> lost, CancellationToken token)
    {
        await Task.Yield();
        token.ThrowIfCancellationRequested();
        if (Random.Shared.Next(4) == 0)
        {
            throw new TransientException();
        }

        if (Interlocked.Increment(ref _live) != 1)
        {
            _violations.Enqueue("同时存在两个会话");
        }

        Interlocked.Increment(ref _opened);
        return new FakeSession(lost)
        {
            OnDispose = async () =>
            {
                await Task.Yield();
                Interlocked.Decrement(ref _live);
            },
        };
    }

    private async Task RunWorkerAsync(ManagedConnection<FakeSession> connection, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            switch (Random.Shared.Next(20))
            {
                case 0:
                    await connection.DisconnectAsync(CancellationToken.None);
                    break;
                case 1:
                    _ = connection.DisconnectAsync(CancellationToken.None);
                    break;
                case < 6:
                    connection.Connect();
                    break;
                default:
                    await TryExecuteOnceAsync(connection);
                    break;
            }
        }
    }

    private async Task TryExecuteOnceAsync(ManagedConnection<FakeSession> connection)
    {
        try
        {
            await connection.ExecuteAsync(RunRandomOperationAsync, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or TransientException or TimeoutException)
        {
            // 预期内的读写失败。
            await Task.Yield();
        }
    }

    private async Task RunRandomOperationAsync(FakeSession session, CancellationToken _)
    {
        CheckOpen(session);
        await Task.Yield();
        CheckOpen(session);
        Interlocked.Increment(ref _executed);

        switch (Random.Shared.Next(20))
        {
            case 0:
                throw new TransientException();
            case 1:
                throw new TimeoutException();
            case 2:
                session.ReportLost("随机断线");
                break;
        }
    }

    private void CheckOpen(FakeSession session)
    {
        if (session.IsDisposed)
        {
            _violations.Enqueue("读写用到了已关闭的会话");
        }
    }
}
