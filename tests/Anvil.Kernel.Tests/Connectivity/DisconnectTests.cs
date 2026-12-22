using Anvil.Kernel.Connectivity;

namespace Anvil.Kernel.Tests.Connectivity;

public class DisconnectTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Disconnect_when_never_connected_does_nothing()
    {
        await using var h = new ConnectionHarness();

        await h.Connection.DisconnectAsync(TestToken).Guarded();

        Assert.Equal(ConnectionState.Disconnected, h.Connection.State);
    }

    [Fact]
    public async Task Disconnect_cancels_opening()
    {
        await using var h = new ConnectionHarness();
        var opening = TestSignals.Create();
        h.Open = async (lost, token) =>
        {
            opening.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new FakeSession(lost);
        };
        h.Connection.Connect();
        await opening.Task.Guarded();

        await h.Connection.DisconnectAsync(TestToken).Guarded();

        Assert.Equal(ConnectionState.Disconnected, h.Connection.State);
    }

    [Fact]
    public async Task Session_opened_after_disconnect_was_requested_is_closed()
    {
        await using var h = new ConnectionHarness();
        var opening = TestSignals.Create();
        var finishOpen = TestSignals.Create();
        h.Open = async (lost, _) =>
        {
            opening.TrySetResult();
            await finishOpen.Task;
            return new FakeSession(lost);
        };
        h.Connection.Connect();
        await opening.Task.Guarded();

        var disconnect = h.Connection.DisconnectAsync(TestToken);
        finishOpen.SetResult();
        await disconnect.Guarded();

        Assert.True(Assert.Single(h.Sessions).IsDisposed);
        Assert.Equal(ConnectionState.Disconnected, h.Connection.State);
    }

    [Fact]
    public async Task Disconnect_cancels_waiting_to_retry()
    {
        await using var h = new ConnectionHarness();
        h.Open = (_, _) => throw new TransientException();
        h.Connection.Connect();
        await h.WaitForAsync(ConnectionState.WaitingToRetry);

        await h.Connection.DisconnectAsync(TestToken).Guarded();
        h.Time.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal(1, h.Opens);
        Assert.Equal(0, h.Connection.RetryCount);
        Assert.Null(h.Connection.LastError);
    }

    [Fact]
    public async Task Disconnect_waits_for_the_running_operation_before_closing()
    {
        await using var h = new ConnectionHarness();
        var session = await h.ConnectAsync();
        var cancelled = TestSignals.Create();
        var finish = TestSignals.Create();
        var operation = h.Connection.ExecuteAsync(
            async (_, token) =>
            {
                await using var registration = token.Register(() => cancelled.TrySetResult());
                await finish.Task;
                token.ThrowIfCancellationRequested();
            },
            TestToken);

        var first = h.Connection.DisconnectAsync(TestToken);
        var second = h.Connection.DisconnectAsync(TestToken);
        await cancelled.Task.Guarded();

        Assert.Equal(ConnectionState.Disconnecting, h.Connection.State);
        Assert.False(session.IsDisposed);
        Assert.False(first.IsCompleted);

        finish.SetResult();
        await first.Guarded();
        await second.Guarded();
        await Assert.ThrowsAsync<IOException>(() => operation);
        Assert.True(session.IsDisposed);
        Assert.Equal(ConnectionState.Disconnected, h.Connection.State);
    }

    [Fact]
    public async Task Queued_operation_never_starts_once_disconnect_is_requested()
    {
        await using var h = new ConnectionHarness();
        await h.ConnectAsync();
        var finish = TestSignals.Create();
        var queuedRan = false;
        var running = h.Connection.ExecuteAsync((_, _) => finish.Task, TestToken);
        var queued = h.Connection.ExecuteAsync(
            (_, _) =>
            {
                queuedRan = true;
                return Task.CompletedTask;
            },
            TestToken);

        // 赶在后台开始关闭之前放行排队的操作。
        h.Connection.StateChanged += c =>
        {
            if (c.State == ConnectionState.Disconnecting)
            {
                finish.TrySetResult();
                ((IAsyncResult)queued).AsyncWaitHandle.WaitOne(ConnectionHarness.Guard);
            }
        };
        await h.Connection.DisconnectAsync(TestToken).Guarded();

        await running;
        await Assert.ThrowsAsync<IOException>(() => queued);
        Assert.False(queuedRan);
    }

    [Fact]
    public async Task Cancelling_disconnect_only_ends_the_wait()
    {
        await using var h = new ConnectionHarness();
        var session = await h.ConnectAsync();
        var finishClose = TestSignals.Create();
        session.OnDispose = () => finishClose.Task;
        using var impatient = new CancellationTokenSource();

        var disconnect = h.Connection.DisconnectAsync(impatient.Token);
        await impatient.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => disconnect);
        Assert.Equal(ConnectionState.Disconnecting, h.Connection.State);

        finishClose.SetResult();
        await h.WaitForAsync(ConnectionState.Disconnected);
    }

    [Fact]
    public async Task Connect_while_disconnecting_starts_after_the_old_session_is_closed()
    {
        await using var h = new ConnectionHarness();
        var session = await h.ConnectAsync();
        var finishClose = TestSignals.Create();
        session.OnDispose = () => finishClose.Task;

        var disconnect = h.Connection.DisconnectAsync(TestToken);
        h.Connection.Connect();
        Assert.Equal(ConnectionState.Disconnecting, h.Connection.State);
        Assert.Equal(1, h.Opens);

        finishClose.SetResult();
        await disconnect.Guarded();
        await h.WaitForAsync(ConnectionState.Connected);
        Assert.Equal(2, h.Opens);
    }

    [Fact]
    public async Task Last_request_wins_while_disconnecting()
    {
        await using var h = new ConnectionHarness();
        var session = await h.ConnectAsync();
        var finishClose = TestSignals.Create();
        session.OnDispose = () => finishClose.Task;

        _ = h.Connection.DisconnectAsync(TestToken);
        h.Connection.Connect();
        var disconnect = h.Connection.DisconnectAsync(TestToken);
        finishClose.SetResult();
        await disconnect.Guarded();

        Assert.Equal(ConnectionState.Disconnected, h.Connection.State);
        Assert.Equal(1, h.Opens);
    }

    [Fact]
    public async Task Interrupted_caller_may_block_on_disconnect_without_deadlock()
    {
        await using var h = new ConnectionHarness();
        await h.ConnectAsync();
        var started = TestSignals.Create();
        var caller = Task.Run(
            async () =>
            {
                try
                {
                    await h.Connection.ExecuteAsync(
                        (_, token) =>
                        {
                            // 让调用方的后续代码接在取消回调线程上。
                            var pending = new TaskCompletionSource();
                            token.Register(() => pending.TrySetCanceled(token));
                            started.SetResult();
                            return pending.Task;
                        },
                        TestToken).ConfigureAwait(false);
                }
                catch (IOException)
                {
#pragma warning disable xUnit1031 // 故意同步阻塞
                    Assert.True(h.Connection.DisconnectAsync(TestToken).Wait(ConnectionHarness.Guard));
#pragma warning restore xUnit1031
                }
            },
            TestToken);
        await started.Task.Guarded();

        await h.Connection.DisconnectAsync(TestToken).Guarded();
        await caller.Guarded();
    }

    [Fact]
    public async Task Dispose_closes_everything_and_rejects_new_connects()
    {
        var h = new ConnectionHarness();
        var session = await h.ConnectAsync();
        var finishClose = TestSignals.Create();
        session.OnDispose = () => finishClose.Task;

        _ = h.Connection.DisconnectAsync(TestToken);
        h.Connection.Connect();
        var dispose = h.Connection.DisposeAsync().AsTask();
        finishClose.SetResult();
        await dispose.Guarded();
        await h.Connection.DisposeAsync().AsTask().Guarded();

        Assert.True(session.IsDisposed);
        Assert.Equal(1, h.Opens);
        Assert.Equal(ConnectionState.Disconnected, h.Connection.State);
        Assert.Throws<ObjectDisposedException>(h.Connection.Connect);
        await h.Connection.DisconnectAsync(TestToken).Guarded();
    }
}
