using Anvil.Kernel.Connectivity;
using Microsoft.Extensions.Logging;

namespace Anvil.Hardware.Channels.Serial;

/// <summary>基于串口或 RS-485 总线的字节流硬件通道。</summary>
public sealed class SerialChannel : IByteChannel
{
    private readonly SerialChannelOptions _options;
    private readonly ManagedConnection<SerialSession> _connection;

    public SerialChannel(SerialChannelOptions options, ILogger? logger = null, TimeProvider? time = null)
        : this(options, static o => new SystemSerialPort(o), logger, time)
    {
    }

    internal SerialChannel(
        SerialChannelOptions options,
        Func<SerialChannelOptions, ISerialPort> createPort,
        ILogger? logger = null,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(createPort);

        _options = options;
        var clock = time ?? TimeProvider.System;
        _connection = new ManagedConnection<SerialSession>(
            options.Policy,
            (_, token) => SerialSession.OpenAsync(_options, createPort, clock, token),
            ClassifyError,
            logger,
            clock);
    }

    public IConnection Connection => _connection;

    public Task<TResult> ExchangeAsync<TResult>(
        Func<Stream, CancellationToken, Task<TResult>> exchange,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        var effectiveTimeout = timeout is { } custom
            ? ChannelIo.PositiveTimeout(custom, nameof(timeout))
            : _options.IoTimeout;

        return _connection.ExecuteAsync(
            (session, sessionToken) => session.ExchangeAsync(_options, exchange, effectiveTimeout, sessionToken),
            cancellationToken);
    }

    public Task ExchangeAsync(
        Func<Stream, CancellationToken, Task> exchange,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exchange);

        return ExchangeAsync<object?>(
            async (stream, token) =>
            {
                await exchange(stream, token).ConfigureAwait(false);
                return null;
            },
            timeout,
            cancellationToken);
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    internal static ErrorKind ClassifyError(Exception exception) => exception switch
    {
        TimeoutException or InvalidDataException => ErrorKind.OperationFailed,
        ArgumentException or NotSupportedException => ErrorKind.ChannelPermanent,
        UnauthorizedAccessException or IOException or ObjectDisposedException => ErrorKind.ChannelTransient,
        _ => ErrorKind.OperationFailed,
    };
}
