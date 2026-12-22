using Anvil.Kernel.Connectivity;

namespace Anvil.Kernel.Tests.Connectivity;

public class ConnectTests
{
    [Fact]
    public async Task Repeated_connect_opens_one_session()
    {
        await using var h = new ConnectionHarness();
        Assert.Equal(ConnectionState.Disconnected, h.Connection.State);

        h.Connection.Connect();
        h.Connection.Connect();
        await h.WaitForAsync(ConnectionState.Connected);
        h.Connection.Connect();

        Assert.Equal(1, h.Opens);
        Assert.Equal(ConnectionState.Connected, h.Connection.State);
    }

    [Fact]
    public async Task Connect_returns_even_if_opening_blocks_the_thread()
    {
        await using var h = new ConnectionHarness();
        using var release = new ManualResetEventSlim();
        h.Open = (lost, _) =>
        {
            release.Wait(ConnectionHarness.Guard);
            return Task.FromResult(new FakeSession(lost));
        };

        h.Connection.Connect();
        Assert.Equal(ConnectionState.Connecting, h.Connection.State);

        release.Set();
        await h.WaitForAsync(ConnectionState.Connected);
    }

    [Fact]
    public async Task Transient_failures_back_off_then_reset_once_connected()
    {
        // 和重连等待区分开。
        var connectTimeout = TimeSpan.FromSeconds(7);
        await using var h = new ConnectionHarness(new ConnectionPolicy { ConnectTimeout = connectTimeout });
        h.Open = (_, _) => throw new TransientException();
        int[] expected = [1, 2, 4, 8, 16, 30, 30];

        h.Connection.Connect();
        for (var i = 0; i < expected.Length; i++)
        {
            await h.WaitForAsync(ConnectionState.WaitingToRetry);
            Assert.Equal(i + 1, h.Connection.RetryCount);
            Assert.Equal("拔线", h.Connection.LastError);
            Assert.Equal(i + 1, h.Opens);

            if (i == expected.Length - 1)
            {
                h.Open = (lost, _) => Task.FromResult(new FakeSession(lost));
            }

            h.Time.Advance(TimeSpan.FromSeconds(expected[i]));
        }

        await h.WaitForAsync(ConnectionState.Connected);
        Assert.Equal(expected, h.Time.Timers.Where(t => t != connectTimeout).Select(t => (int)t.TotalSeconds));
        Assert.Equal(0, h.Connection.RetryCount);
        Assert.Null(h.Connection.LastError);
    }

    [Fact]
    public async Task Open_timeout_is_retried()
    {
        await using var h = new ConnectionHarness();
        var opening = TestSignals.Create();
        h.Open = async (_, token) =>
        {
            opening.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("不会走到这里");
        };

        h.Connection.Connect();
        await opening.Task.Guarded();
        h.Time.Advance(TimeSpan.FromSeconds(5));

        await h.WaitForAsync(ConnectionState.WaitingToRetry);
        Assert.Contains("超时", h.Connection.LastError);
    }

    [Fact]
    public async Task Open_token_is_not_cancelled_by_the_timeout_after_connecting()
    {
        await using var h = new ConnectionHarness();
        var openToken = CancellationToken.None;
        h.Open = (lost, token) =>
        {
            openToken = token;
            return Task.FromResult(new FakeSession(lost));
        };

        await h.ConnectAsync();
        h.Time.Advance(TimeSpan.FromMinutes(1));

        Assert.False(openToken.IsCancellationRequested);
        Assert.Equal(ConnectionState.Connected, h.Connection.State);
    }

    [Fact]
    public async Task Permanent_failure_stops_until_reconnected_by_hand()
    {
        await using var h = new ConnectionHarness();
        h.Open = (_, _) => throw new PermanentException();

        h.Connection.Connect();
        await h.WaitForAsync(ConnectionState.Faulted);
        Assert.Equal("参数错", h.Connection.LastError);
        h.Time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(1, h.Opens);

        h.Open = (lost, _) => Task.FromResult(new FakeSession(lost));
        await h.ConnectAsync();
        Assert.Null(h.Connection.LastError);
    }

    [Fact]
    public async Task Disconnect_clears_a_fault()
    {
        await using var h = new ConnectionHarness();
        h.Open = (_, _) => throw new PermanentException();
        h.Connection.Connect();
        await h.WaitForAsync(ConnectionState.Faulted);

        await h.Connection.DisconnectAsync(TestContext.Current.CancellationToken).Guarded();

        Assert.Equal(ConnectionState.Disconnected, h.Connection.State);
        Assert.Null(h.Connection.LastError);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Retries_stop_at_the_limit(int maxRetries)
    {
        await using var h = new ConnectionHarness(new ConnectionPolicy { MaxRetries = maxRetries });
        h.Open = (_, _) => throw new TransientException();

        h.Connection.Connect();
        for (var i = 0; i < maxRetries; i++)
        {
            await h.WaitForAsync(ConnectionState.WaitingToRetry);
            h.Time.Advance(TimeSpan.FromSeconds(30));
        }

        await h.WaitForAsync(ConnectionState.Faulted);
        Assert.Equal(maxRetries + 1, h.Opens);
        Assert.Equal("拔线", h.Connection.LastError);
    }

    [Fact]
    public async Task Operation_failure_while_opening_is_retried()
    {
        await using var h = new ConnectionHarness();
        h.Open = (_, _) => throw new TimeoutException("设备没回应");

        h.Connection.Connect();

        await h.WaitForAsync(ConnectionState.WaitingToRetry);
    }

    [Fact]
    public async Task Classifier_that_throws_faults_instead_of_hanging()
    {
        await using var connection = new ManagedConnection<FakeSession>(
            new ConnectionPolicy(),
            (_, _) => throw new TransientException(),
            _ => throw new InvalidOperationException("分类出错"));
        var faulted = TestSignals.Create();
        connection.StateChanged += c =>
        {
            if (c.State == ConnectionState.Faulted)
            {
                faulted.TrySetResult();
            }
        };

        connection.Connect();

        await faulted.Task.Guarded();
        Assert.Equal("分类出错", connection.LastError);
    }

    [Fact]
    public async Task Lost_connection_closes_the_old_session_before_reopening()
    {
        await using var h = new ConnectionHarness();
        var first = await h.ConnectAsync();
        var closing = TestSignals.Create();
        var finishClose = TestSignals.Create();
        first.OnDispose = () =>
        {
            closing.TrySetResult();
            return finishClose.Task;
        };

        first.ReportLost("心跳超时");
        await closing.Task.Guarded();
        h.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, h.Opens);

        finishClose.SetResult();
        await h.WaitForAsync(ConnectionState.WaitingToRetry);
        Assert.Equal("心跳超时", h.Connection.LastError);
        Assert.Equal(1, h.Connection.RetryCount);

        h.Time.Advance(TimeSpan.FromSeconds(1));
        await h.WaitForAsync(ConnectionState.Connected);
        Assert.Equal(2, h.Opens);
    }

    [Fact]
    public async Task Loss_reported_while_opening_never_counts_as_connected()
    {
        await using var h = new ConnectionHarness();
        h.Open = (lost, _) =>
        {
            lost("刚连上就断");
            return Task.FromResult(new FakeSession(lost));
        };

        h.Connection.Connect();
        for (var retry = 1; retry <= 2; retry++)
        {
            await h.WaitForAsync(ConnectionState.WaitingToRetry);
            Assert.Equal(retry, h.Connection.RetryCount);
            h.Time.Advance(TimeSpan.FromSeconds(retry));
        }

        await h.WaitForAsync(ConnectionState.WaitingToRetry);
        Assert.All(h.Sessions, s => Assert.True(s.IsDisposed));
    }

    [Fact]
    public async Task Late_loss_report_from_an_old_session_is_ignored()
    {
        await using var h = new ConnectionHarness();
        var old = await h.ConnectAsync();
        await h.Connection.DisconnectAsync(TestContext.Current.CancellationToken).Guarded();
        var current = await h.ConnectAsync();

        old.ReportLost("迟到的通知");

        await h.Connection.ExecuteAsync((_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);
        Assert.False(current.IsDisposed);
        Assert.Equal(ConnectionState.Connected, h.Connection.State);
    }

    [Fact]
    public async Task Errors_from_handlers_and_session_close_do_not_stop_reconnecting()
    {
        await using var h = new ConnectionHarness();
        h.Connection.StateChanged += _ => throw new InvalidOperationException("界面出错");
        var first = await h.ConnectAsync();
        first.OnDispose = () => throw new InvalidOperationException("关闭出错");

        first.ReportLost("断线");
        await h.WaitForAsync(ConnectionState.WaitingToRetry);
        h.Time.Advance(TimeSpan.FromSeconds(1));

        await h.WaitForAsync(ConnectionState.Connected);
    }

    [Fact]
    public async Task Null_session_from_open_faults_cleanly()
    {
        await using var h = new ConnectionHarness();
        h.Open = (_, _) => Task.FromResult<FakeSession>(null!);

        h.Connection.Connect();

        await h.WaitForAsync(ConnectionState.Faulted);
        Assert.Contains("空对象", h.Connection.LastError);
    }

    [Fact]
    public async Task State_notifications_never_run_out_of_order()
    {
        var logs = new List<string>();
        await using var connection = new ManagedConnection<FakeSession>(
            new ConnectionPolicy(),
            (lost, _) => Task.FromResult(new FakeSession(lost)),
            _ => ErrorKind.OperationFailed,
            logger: new RecordingLogger(logs));
        var connected = TestSignals.Create();
        connection.StateChanged += c =>
        {
            // 故意拖慢首次通知，制造后台先连上的竞态。
            if (logs.Count == 1)
            {
                Thread.SpinWait(50_000);
            }

            if (c.State == ConnectionState.Connected)
            {
                connected.TrySetResult();
            }
        };

        connection.Connect();
        await connected.Task.Guarded();

        Assert.Equal(["通道状态：Connecting", "通道状态：Connected"], logs);
    }

    [Fact]
    public void Invalid_policy_is_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConnectionPolicy { ConnectTimeout = TimeSpan.Zero });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConnectionPolicy { InitialRetryDelay = TimeSpan.Zero });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConnectionPolicy { MaxRetryDelay = TimeSpan.MaxValue });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConnectionPolicy { MaxRetries = -1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ManagedConnection<FakeSession>(
            new ConnectionPolicy
            {
                InitialRetryDelay = TimeSpan.FromSeconds(10),
                MaxRetryDelay = TimeSpan.FromSeconds(5),
            },
            (lost, _) => Task.FromResult(new FakeSession(lost)),
            _ => ErrorKind.OperationFailed));
    }
}
