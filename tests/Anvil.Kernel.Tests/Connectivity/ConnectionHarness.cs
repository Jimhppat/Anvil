using System.Collections.Concurrent;
using System.Threading.Channels;
using Anvil.Kernel.Connectivity;
using Microsoft.Extensions.Time.Testing;

namespace Anvil.Kernel.Tests.Connectivity;

internal sealed class FakeSession(Action<string> reportLost) : IAsyncDisposable
{
    private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Action<string> ReportLost { get; } = reportLost;

    public Func<Task> OnDispose { get; set; } = () => Task.CompletedTask;

    public bool IsDisposed => _disposed.Task.IsCompleted;

    public async ValueTask DisposeAsync()
    {
        _disposed.TrySetResult();
        await OnDispose();
    }
}

internal sealed class TransientException(string message = "拔线") : Exception(message);

internal sealed class PermanentException(string message = "参数错") : Exception(message);

internal sealed class RecordingTimeProvider : FakeTimeProvider
{
    public ConcurrentQueue<TimeSpan> Timers { get; } = new();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Timers.Enqueue(dueTime);
        return base.CreateTimer(callback, state, dueTime, period);
    }
}

internal sealed class RecordingLogger(List<string> messages) : Microsoft.Extensions.Logging.ILogger
{
    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public void Log<TState>(
        Microsoft.Extensions.Logging.LogLevel logLevel,
        Microsoft.Extensions.Logging.EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        lock (messages)
        {
            messages.Add(formatter(state, exception));
        }
    }
}

/// <summary>一条用假时钟和假会话搭起来的通道。</summary>
internal sealed class ConnectionHarness : IAsyncDisposable
{
    // 保底超时，避免出错时一直挂着。
    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private readonly Channel<ConnectionState> _states = Channel.CreateUnbounded<ConnectionState>();
    private int _opens;

    public ConnectionHarness(ConnectionPolicy? policy = null)
    {
        Connection = new ManagedConnection<FakeSession>(
            policy ?? new ConnectionPolicy(),
            async (reportLost, token) =>
            {
                Interlocked.Increment(ref _opens);
                var session = await Open(reportLost, token);
                Sessions.Enqueue(session);
                return session;
            },
            ex => ex switch
            {
                TransientException => ErrorKind.ChannelTransient,
                PermanentException => ErrorKind.ChannelPermanent,
                _ => ErrorKind.OperationFailed,
            },
            time: Time);
        Connection.StateChanged += c => _states.Writer.TryWrite(c.State);
    }

    public RecordingTimeProvider Time { get; } = new();

    public ManagedConnection<FakeSession> Connection { get; }

    public ConcurrentQueue<FakeSession> Sessions { get; } = new();

    public int Opens => Volatile.Read(ref _opens);

    public Func<Action<string>, CancellationToken, Task<FakeSession>> Open { get; set; } =
        (reportLost, _) => Task.FromResult(new FakeSession(reportLost));

    /// <summary>等到下一次指定状态的通知。</summary>
    public async Task WaitForAsync(ConnectionState expected)
    {
        using var guard = new CancellationTokenSource(Guard);
        try
        {
            while (await _states.Reader.ReadAsync(guard.Token) != expected)
            {
            }
        }
        catch (OperationCanceledException)
        {
            Assert.Fail($"没有等到 {expected}，当前是 {Connection.State}。");
        }
    }

    public async Task<FakeSession> ConnectAsync()
    {
        Connection.Connect();
        await WaitForAsync(ConnectionState.Connected);
        return Sessions.Last();
    }

    public async ValueTask DisposeAsync() => await Connection.DisposeAsync().AsTask().WaitAsync(Guard);
}

internal static class TestSignals
{
    public static TaskCompletionSource Create() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static Task Guarded(this Task task) =>
        task.WaitAsync(ConnectionHarness.Guard, TestContext.Current.CancellationToken);
}
