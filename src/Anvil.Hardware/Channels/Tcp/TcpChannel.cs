using System.Net.Sockets;
using Anvil.Kernel.Connectivity;
using Microsoft.Extensions.Logging;

namespace Anvil.Hardware.Channels.Tcp;

/// <summary>基于 TCP 长连接的字节流硬件通道。</summary>
public sealed class TcpChannel : IByteChannel
{
    private readonly TcpChannelOptions _options;
    private readonly TimeProvider _time;
    private readonly ManagedConnection<TcpSession> _connection;

    public TcpChannel(TcpChannelOptions options, ILogger? logger = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options;
        _time = time ?? TimeProvider.System;
        _connection = new ManagedConnection<TcpSession>(
            options.Policy,
            (_, token) => TcpSession.OpenAsync(_options, token),
            ClassifyError,
            logger,
            _time);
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
            (session, sessionToken) =>
            {
                session.PrepareForExchange(_options.DiscardUnreadBeforeExchange);
                return ChannelIo.RunWithTimeoutAsync(
                    session.Stream,
                    exchange,
                    effectiveTimeout,
                    _time,
                    sessionToken);
            },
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
        SocketException se when IsPermanentSocketError(se.SocketErrorCode) => ErrorKind.ChannelPermanent,
        SocketException or IOException or ObjectDisposedException => ErrorKind.ChannelTransient,
        _ => ErrorKind.OperationFailed,
    };

    private static bool IsPermanentSocketError(SocketError error) => error is
        SocketError.AddressFamilyNotSupported or
        SocketError.ProtocolNotSupported or
        SocketError.SocketNotSupported or
        SocketError.InvalidArgument or
        SocketError.AccessDenied;
}
