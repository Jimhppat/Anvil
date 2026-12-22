namespace Anvil.Hardware.Channels.Serial;

/// <summary>单次打开的串口会话，管理帧间隔与关闭。</summary>
internal sealed class SerialSession : IAsyncDisposable
{
    private readonly ISerialPort _port;
    private readonly TimeProvider _time;
    private long _lastExchangeEnd;
    private bool _hasLastExchange;
    private int _disposed;

    private SerialSession(ISerialPort port, TimeProvider time)
    {
        _port = port;
        _time = time;
    }

    public static Task<SerialSession> OpenAsync(
        SerialChannelOptions options,
        Func<SerialChannelOptions, ISerialPort> createPort,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var port = createPort(options);
        try
        {
            port.Open();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new SerialSession(port, time));
        }
        catch
        {
            port.Dispose();
            throw;
        }
    }

    public async Task<TResult> ExchangeAsync<TResult>(
        SerialChannelOptions options,
        Func<Stream, CancellationToken, Task<TResult>> exchange,
        TimeSpan timeout,
        CancellationToken sessionToken)
    {
        await WaitInterFrameDelayAsync(options.InterFrameDelay, sessionToken).ConfigureAwait(false);

        if (!_port.IsOpen)
        {
            throw new IOException("串口已关闭。");
        }

        if (options.DiscardUnreadBeforeExchange)
        {
            _port.DiscardInputBuffer();
        }

        try
        {
            return await ChannelIo.RunWithTimeoutAsync(
                _port.Stream,
                exchange,
                timeout,
                _time,
                sessionToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (!_port.IsOpen)
        {
            throw new IOException("串口已断开。", ex);
        }
        finally
        {
            _lastExchangeEnd = _time.GetTimestamp();
            _hasLastExchange = true;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _port.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private async Task WaitInterFrameDelayAsync(TimeSpan interFrameDelay, CancellationToken cancellationToken)
    {
        if (interFrameDelay <= TimeSpan.Zero || !_hasLastExchange)
        {
            return;
        }

        var elapsed = _time.GetElapsedTime(_lastExchangeEnd);
        if (elapsed < interFrameDelay)
        {
            await Task.Delay(interFrameDelay - elapsed, _time, cancellationToken).ConfigureAwait(false);
        }
    }
}
