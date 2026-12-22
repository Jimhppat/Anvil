using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Anvil.Kernel.Connectivity;

/// <summary>通用受管连接，管一条通道的状态流转和自动重连。</summary>
public sealed class ManagedConnection<TSession> : IConnection, IAsyncDisposable
    where TSession : IAsyncDisposable
{
    private readonly ConnectionPolicy _policy;
    private readonly Func<Action<string>, CancellationToken, Task<TSession>> _openAsync;
    private readonly Func<Exception, ErrorKind> _classifyError;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;

    // 保护下面所有可变状态；持锁时不调用外部代码。
    private readonly Lock _gate = new();
    private ConnectionState _state;
    private int _retryCount;
    private string? _lastError;
    private SessionLink<TSession>? _link;
    private Task _run = Task.CompletedTask;
    private CancellationTokenSource _stop = new();
    private bool _connectAfterDisconnect;
    private bool _disposed;

    /// <param name="openAsync">打开会话（须响应取消），断线时调用传入的回调。</param>
    public ManagedConnection(
        ConnectionPolicy policy,
        Func<Action<string>, CancellationToken, Task<TSession>> openAsync,
        Func<Exception, ErrorKind> classifyError,
        ILogger? logger = null,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(openAsync);
        ArgumentNullException.ThrowIfNull(classifyError);

        _policy = policy;
        _openAsync = openAsync;
        _classifyError = classifyError;
        _logger = logger ?? NullLogger.Instance;
        _time = time ?? TimeProvider.System;
    }

    public event Action<IConnection>? StateChanged;

    public ConnectionState State
    {
        get { lock (_gate) { return _state; } }
    }

    public int RetryCount
    {
        get { lock (_gate) { return _retryCount; } }
    }

    public string? LastError
    {
        get { lock (_gate) { return _lastError; } }
    }

    public void Connect()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_state == ConnectionState.Disconnecting)
            {
                _connectAfterDisconnect = true;
                return;
            }

            if (_state is not (ConnectionState.Disconnected or ConnectionState.Faulted))
            {
                return;
            }

            StartRun();
        }

        Publish(ConnectionState.Connecting);
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default) =>
        StopAsync(dispose: false).WaitAsync(cancellationToken);

    /// <summary>断开通道，之后不能再连接。</summary>
    public ValueTask DisposeAsync() => new(StopAsync(dispose: true));

    /// <summary>排队执行一次硬件操作。</summary>
    /// <param name="action">硬件操作（须响应取消，不可嵌套调用）。</param>
    /// <param name="cancellationToken">取消本次操作，不影响通道。</param>
    /// <exception cref="IOException">通道未连接或中途断开。</exception>
    public async Task<TResult> ExecuteAsync<TResult>(
        Func<TSession, CancellationToken, Task<TResult>> action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        SessionLink<TSession>? link;
        lock (_gate)
        {
            link = _link;
        }

        if (link is null)
        {
            throw new IOException("通道未连接。");
        }

        return await link.ExecuteAsync(action, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc cref="ExecuteAsync{TResult}" />
    public Task ExecuteAsync(
        Func<TSession, CancellationToken, Task> action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        return ExecuteAsync<object?>(
            async (session, token) =>
            {
                await action(session, token).ConfigureAwait(false);
                return null;
            },
            cancellationToken);
    }

    // 调用方须持有 _gate。
    private void StartRun()
    {
        _state = ConnectionState.Connecting;
        _retryCount = 0;
        _lastError = null;
        _connectAfterDisconnect = false;
        _stop = new CancellationTokenSource();

        // 放到线程池，避免打开代码卡住调用方。
        var stop = _stop.Token;
        _run = Task.Run(() => RunAsync(stop), CancellationToken.None);
    }

    private Task StopAsync(bool dispose)
    {
        Task run;
        CancellationTokenSource? stop = null;
        ConnectionState state;

        lock (_gate)
        {
            _disposed |= dispose;
            _connectAfterDisconnect = false;

            switch (_state)
            {
                case ConnectionState.Disconnected:
                    return Task.CompletedTask;

                case ConnectionState.Disconnecting:
                    return _run;

                case ConnectionState.Faulted:
                    // 进入 Faulted 前会话已经关干净。
                    SetDisconnected();
                    run = Task.CompletedTask;
                    break;

                default:
                    _state = ConnectionState.Disconnecting;
                    _link?.BeginClose();
                    stop = _stop;
                    run = _run;
                    break;
            }

            state = _state;
        }

        Publish(state);
        stop?.CancelInBackground(_logger);
        return run;
    }

    private async Task RunAsync(CancellationToken stop)
    {
        ChannelFailure? failure = null;

        try
        {
            while (true)
            {
                failure = await RunSessionAsync(stop).ConfigureAwait(false);

                if (!TryBeginRetry(failure, out var delay))
                {
                    break;
                }

                // 先计时再通知，避免通知耗时拉长等待。
                var wait = Task.Delay(delay, _time, stop);
                _logger.LogWarning(failure.Exception, "通道不可用：{Error}，{Delay} 后重连", failure.Message, delay);
                Publish(ConnectionState.WaitingToRetry);
                await wait.ConfigureAwait(false);

                if (!TryBeginConnecting())
                {
                    break;
                }

                Publish(ConnectionState.Connecting);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // 主动断开，正常收尾。
        }
        catch (Exception ex)
        {
            // 错误分类本身出错，重试没用。
            failure = new ChannelFailure(ErrorKind.ChannelPermanent, ex.Message, ex);
        }

        FinishRun(failure);
    }

    // 退出时会话一定已关闭。
    private async Task<ChannelFailure> RunSessionAsync(CancellationToken stop)
    {
        var link = new SessionLink<TSession>(_openAsync, _classifyError, _logger);

        var failure = await link.OpenAsync(_policy.ConnectTimeout, _time, stop).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        try
        {
            if (TryBeginConnected(link))
            {
                Publish(ConnectionState.Connected);
            }

            return await link.Lost.WaitAsync(stop).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _link = null;
            }

            await link.CloseAsync().ConfigureAwait(false);
        }
    }

    private bool TryBeginConnected(SessionLink<TSession> link)
    {
        lock (_gate)
        {
            // 刚打开就断了的不算连上。
            if (_state != ConnectionState.Connecting || link.Lost.IsCompleted)
            {
                return false;
            }

            _link = link;
            _state = ConnectionState.Connected;
            _retryCount = 0;
            _lastError = null;
            return true;
        }
    }

    private bool TryBeginRetry(ChannelFailure failure, out TimeSpan delay)
    {
        lock (_gate)
        {
            delay = default;
            if (_state == ConnectionState.Disconnecting
                || failure.Kind == ErrorKind.ChannelPermanent
                || _retryCount >= _policy.MaxRetries)
            {
                return false;
            }

            _state = ConnectionState.WaitingToRetry;
            _retryCount++;
            _lastError = failure.Message;
            delay = _policy.GetRetryDelay(_retryCount);
            return true;
        }
    }

    private bool TryBeginConnecting()
    {
        lock (_gate)
        {
            if (_state == ConnectionState.Disconnecting)
            {
                return false;
            }

            _state = ConnectionState.Connecting;
            return true;
        }
    }

    private void FinishRun(ChannelFailure? failure)
    {
        ConnectionState state;
        lock (_gate)
        {
            if (_state != ConnectionState.Disconnecting)
            {
                _state = ConnectionState.Faulted;
                _lastError = failure?.Message;
            }
            else if (_connectAfterDisconnect)
            {
                StartRun();
            }
            else
            {
                SetDisconnected();
            }

            state = _state;
        }

        if (state == ConnectionState.Faulted)
        {
            _logger.LogError(failure?.Exception, "通道故障，停止重试：{Error}", failure?.Message);
        }

        Publish(state);
    }

    // 调用方须持有 _gate。
    private void SetDisconnected()
    {
        _state = ConnectionState.Disconnected;
        _retryCount = 0;
        _lastError = null;
    }

    private void Publish(ConnectionState state)
    {
        _logger.LogInformation("通道状态：{State}", state);

        foreach (var handler in Delegate.EnumerateInvocationList(StateChanged))
        {
            try
            {
                handler(this);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "状态变化的处理方抛出异常");
            }
        }
    }
}
