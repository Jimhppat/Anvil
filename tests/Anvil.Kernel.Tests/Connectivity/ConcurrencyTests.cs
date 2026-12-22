using System.Collections.Concurrent;
using Anvil.Kernel.Connectivity;

namespace Anvil.Kernel.Tests.Connectivity;

/// <summary>用真实时钟随机并发调用，验证三条底线始终成立。</summary>
public class ConcurrencyTests
{
    [Fact]
    public async Task Random_concurrent_calls_never_overlap_sessions_or_touch_closed_ones()
    {
        var live = 0;
        var violations = new ConcurrentQueue<string>();
        var executed = 0;
        var opened = 0;

        var connection = new ManagedConnection<FakeSession>(
            new ConnectionPolicy
            {
                InitialRetryDelay = TimeSpan.FromMilliseconds(1),
                MaxRetryDelay = TimeSpan.FromMilliseconds(2),
            },
            async (lost, token) =>
            {
                await Task.Yield();
                token.ThrowIfCancellationRequested();
                if (Random.Shared.Next(4) == 0)
                {
                    throw new TransientException();
                }

                if (Interlocked.Increment(ref live) != 1)
                {
                    violations.Enqueue("同时存在两个会话");
                }

                Interlocked.Increment(ref opened);
                return new FakeSession(lost)
                {
                    OnDispose = async () =>
                    {
                        await Task.Yield();
                        Interlocked.Decrement(ref live);
                    },
                };
            },
            ex => ex is TransientException ? ErrorKind.ChannelTransient : ErrorKind.OperationFailed);

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(
            async () =>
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
                            await ExecuteAsync();
                            break;
                    }
                }
            },
            CancellationToken.None))).Guarded();

        await connection.DisposeAsync().AsTask().Guarded();

        Assert.Empty(violations);
        Assert.Equal(0, live);
        Assert.Equal(ConnectionState.Disconnected, connection.State);
        Assert.True(opened > 10 && executed > 10, $"覆盖不足：打开 {opened} 次，读写 {executed} 次");

        async Task ExecuteAsync()
        {
            try
            {
                await connection.ExecuteAsync(
                    async (session, _) =>
                    {
                        CheckOpen(session);
                        await Task.Yield();
                        CheckOpen(session);
                        Interlocked.Increment(ref executed);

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
                    },
                    CancellationToken.None);
            }
            catch (Exception ex) when (ex is IOException or TransientException or TimeoutException)
            {
                // 预期内的读写失败。
                await Task.Yield();
            }
        }

        void CheckOpen(FakeSession session)
        {
            if (session.IsDisposed)
            {
                violations.Enqueue("读写用到了已关闭的会话");
            }
        }
    }
}
