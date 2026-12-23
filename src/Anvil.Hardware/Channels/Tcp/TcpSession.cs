using System.Net.Sockets;

namespace Anvil.Hardware.Channels.Tcp;

/// <summary>单次建立的 TCP 套接字会话。</summary>
internal sealed class TcpSession : IAsyncDisposable
{
    private readonly Socket _socket;
    private readonly TcpSocketStream _stream;
    private int _disposed;

    private TcpSession(Socket socket)
    {
        _socket = socket;
        _stream = new TcpSocketStream(socket);
    }

    public Stream Stream => _stream;

    public static async Task<TcpSession> OpenAsync(TcpChannelOptions options, CancellationToken cancellationToken)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.NoDelay = options.NoDelay;
            ConfigureKeepAlive(socket, options.KeepAliveInterval);
            await socket.ConnectAsync(options.Host, options.Port, cancellationToken).ConfigureAwait(false);
            return new TcpSession(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>收发前排空旧字节并检查对端是否已断开。</summary>
    public void PrepareForExchange(bool discardUnread)
    {
        if (discardUnread)
        {
            Span<byte> scratch = stackalloc byte[256];
            while (_socket.Available > 0)
            {
                if (_socket.Receive(scratch, SocketFlags.None) == 0)
                {
                    throw new EndOfStreamException("远端已关闭 TCP 连接。");
                }
            }
        }

        if (_socket.Poll(0, SelectMode.SelectRead) && _socket.Available == 0)
        {
            throw new EndOfStreamException("远端已关闭 TCP 连接。");
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _stream.Dispose();
            _socket.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private static void ConfigureKeepAlive(Socket socket, TimeSpan? keepAliveInterval)
    {
        if (keepAliveInterval is not { } interval)
        {
            return;
        }

        var seconds = Math.Max(1, (int)Math.Ceiling(interval.TotalSeconds));
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, seconds);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, seconds);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
    }

    private sealed class TcpSocketStream(Socket socket) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty)
            {
                return 0;
            }

            var read = await socket.ReceiveAsync(buffer, SocketFlags.None, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("远端已关闭 TCP 连接。");
            }

            return read;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            if (count == 0)
            {
                return 0;
            }

            var read = socket.Receive(buffer, offset, count, SocketFlags.None);
            if (read == 0)
            {
                throw new EndOfStreamException("远端已关闭 TCP 连接。");
            }

            return read;
        }

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            while (!buffer.IsEmpty)
            {
                var sent = await socket.SendAsync(buffer, SocketFlags.None, cancellationToken).ConfigureAwait(false);
                buffer = buffer[sent..];
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            var remaining = buffer.AsSpan(offset, count);
            while (!remaining.IsEmpty)
            {
                var sent = socket.Send(remaining, SocketFlags.None);
                remaining = remaining[sent..];
            }
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
