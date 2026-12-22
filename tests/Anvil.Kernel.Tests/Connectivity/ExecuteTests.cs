using Anvil.Kernel.Connectivity;

namespace Anvil.Kernel.Tests.Connectivity;

public class ExecuteTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Fails_at_once_when_not_connected()
    {
        await using var h = new ConnectionHarness();

        await Assert.ThrowsAsync<IOException>(
            () => h.Connection.ExecuteAsync((_, _) => Task.FromResult(1), TestToken));
    }

    [Fact]
    public async Task Runs_on_the_current_session_and_returns_the_result()
    {
        await using var h = new ConnectionHarness();
        var session = await h.ConnectAsync();

        Assert.Same(session, await h.Connection.ExecuteAsync((s, _) => Task.FromResult(s), TestToken));
    }

    [Fact]
    public async Task Operations_run_one_at_a_time()
    {
        await using var h = new ConnectionHarness();
        await h.ConnectAsync();
        var running = 0;
        var completed = 0;

        await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => h.Connection.ExecuteAsync(
            async (_, _) =>
            {
                Assert.Equal(1, Interlocked.Increment(ref running));
                await Task.Yield();
                Interlocked.Decrement(ref running);
                completed++;
            },
            TestToken))).Guarded();

        Assert.Equal(50, completed);
    }

    [Fact]
    public async Task Single_operation_failure_keeps_the_channel()
    {
        await using var h = new ConnectionHarness();
        var session = await h.ConnectAsync();
        var error = new TimeoutException("从站 3 没回包");

        var thrown = await Assert.ThrowsAsync<TimeoutException>(
            () => h.Connection.ExecuteAsync((_, _) => throw error, TestToken));

        Assert.Same(error, thrown);
        Assert.Same(session, await h.Connection.ExecuteAsync((s, _) => Task.FromResult(s), TestToken));
        Assert.Null(h.Connection.LastError);
    }

    [Fact]
    public async Task Transient_channel_error_reconnects_and_fails_queued_operations()
    {
        await using var h = new ConnectionHarness();
        var session = await h.ConnectAsync();
        var fail = TestSignals.Create();
        var queuedRan = false;
        var broken = h.Connection.ExecuteAsync(
            async (_, _) =>
            {
                await fail.Task;
                throw new TransientException();
            },
            TestToken);
        var queued = h.Connection.ExecuteAsync(
            (_, _) =>
            {
                queuedRan = true;
                return Task.CompletedTask;
            },
            TestToken);

        fail.SetResult();

        await Assert.ThrowsAsync<TransientException>(() => broken);
        await Assert.ThrowsAsync<IOException>(() => queued);
        await h.WaitForAsync(ConnectionState.WaitingToRetry);
        Assert.False(queuedRan);
        Assert.True(session.IsDisposed);

        h.Time.Advance(TimeSpan.FromSeconds(1));
        await h.WaitForAsync(ConnectionState.Connected);
    }

    [Fact]
    public async Task Permanent_channel_error_faults()
    {
        await using var h = new ConnectionHarness();
        var session = await h.ConnectAsync();

        await Assert.ThrowsAsync<PermanentException>(
            () => h.Connection.ExecuteAsync((_, _) => throw new PermanentException(), TestToken));

        await h.WaitForAsync(ConnectionState.Faulted);
        Assert.True(session.IsDisposed);
        Assert.Equal("参数错", h.Connection.LastError);
    }

    [Fact]
    public async Task Caller_can_cancel_running_and_queued_operations_without_hurting_the_channel()
    {
        await using var h = new ConnectionHarness();
        var session = await h.ConnectAsync();

        // 多跑几轮，覆盖取消与轮到执行同时发生。
        for (var round = 0; round < 500; round++)
        {
            using var cancel = new CancellationTokenSource();
            var running = h.Connection.ExecuteAsync((_, token) => Task.Delay(Timeout.Infinite, token), cancel.Token);
            var queued = h.Connection.ExecuteAsync((_, _) => Task.CompletedTask, cancel.Token);

            await cancel.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        }

        Assert.Same(session, await h.Connection.ExecuteAsync((s, _) => Task.FromResult(s), TestToken));
    }

    [Fact]
    public async Task Loss_report_cancels_running_operation_before_closing_and_reconnecting()
    {
        await using var h = new ConnectionHarness();
        var session = await h.ConnectAsync();
        var started = TestSignals.Create();
        var cancelled = TestSignals.Create();
        var allowExit = TestSignals.Create();
        var operation = h.Connection.ExecuteAsync(
            async (_, token) =>
            {
                await using var registration = token.Register(() => cancelled.TrySetResult());
                started.TrySetResult();
                await allowExit.Task;
                token.ThrowIfCancellationRequested();
            },
            TestToken);

        await started.Task.Guarded();
        session.ReportLost("心跳超时");
        await cancelled.Task.Guarded();
        Assert.False(session.IsDisposed);

        allowExit.SetResult();
        await Assert.ThrowsAsync<IOException>(() => operation);
        await h.WaitForAsync(ConnectionState.WaitingToRetry);
        Assert.True(session.IsDisposed);

        h.Time.Advance(TimeSpan.FromSeconds(1));
        await h.WaitForAsync(ConnectionState.Connected);
    }

    [Fact]
    public async Task Classifier_throwing_during_execute_preserves_original_error_and_faults_channel()
    {
        var faulted = TestSignals.Create();
        await using var connection = new ManagedConnection<FakeSession>(
            new ConnectionPolicy(),
            (lost, _) => Task.FromResult(new FakeSession(lost)),
            _ => throw new InvalidOperationException("分类器崩了"));
        var connected = TestSignals.Create();
        connection.StateChanged += c =>
        {
            if (c.State == ConnectionState.Connected)
            {
                connected.TrySetResult();
            }
            else if (c.State == ConnectionState.Faulted)
            {
                faulted.TrySetResult();
            }
        };

        connection.Connect();
        await connected.Task.Guarded();

        var original = new TimeoutException("原始读写错误");
        var thrown = await Assert.ThrowsAsync<TimeoutException>(
            () => connection.ExecuteAsync((_, _) => throw original, TestToken));

        Assert.Same(original, thrown);
        await faulted.Task.Guarded();
        Assert.Equal("分类器崩了", connection.LastError);
    }
}
