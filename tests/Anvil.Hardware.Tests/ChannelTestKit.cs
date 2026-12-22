using System.Threading.Channels;
using Anvil.Hardware.Channels.Serial;
using Anvil.Kernel.Connectivity;

namespace Anvil.Hardware.Tests;

internal static class ChannelTestKit
{
    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    public static Task Guarded(this Task task) =>
        task.WaitAsync(Guard, TestContext.Current.CancellationToken);

    public static Task<T> Guarded<T>(this Task<T> task) =>
        task.WaitAsync(Guard, TestContext.Current.CancellationToken);

    public static Channel<ConnectionState> TrackStates(IConnection connection)
    {
        var states = Channel.CreateUnbounded<ConnectionState>();
        connection.StateChanged += c => states.Writer.TryWrite(c.State);
        return states;
    }

    public static async Task WaitForAsync(
        Channel<ConnectionState> states,
        IConnection connection,
        ConnectionState expected)
    {
        using var guard = new CancellationTokenSource(Guard);
        try
        {
            while (await states.Reader.ReadAsync(guard.Token) != expected)
            {
            }
        }
        catch (OperationCanceledException)
        {
            Assert.Fail($"未等到状态 {expected}，当前为 {connection.State}。");
        }
    }
}

/// <summary>内存模拟串口，用来在无真机环境下测试串口收发与异常。</summary>
internal sealed class FakeSerialPort : ISerialPort
{
    private readonly Channel<byte> _rx = Channel.CreateUnbounded<byte>();
    private readonly FakePortStream _stream;

    public FakeSerialPort()
    {
        _stream = new FakePortStream(this);
    }

    public bool IsOpen { get; set; }

    public bool IsDisposed { get; private set; }

    public int DiscardCount { get; private set; }

    public Action? OnOpen { get; set; }

    public Func<ReadOnlyMemory<byte>, CancellationToken, Task>? OnWriteAsync { get; set; }

    public Stream Stream => IsOpen ? _stream : throw new IOException("串口未打开。");

    public void Open()
    {
        OnOpen?.Invoke();
        IsOpen = true;
    }

    public void EnqueueIncoming(ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
        {
            _rx.Writer.TryWrite(b);
        }
    }

    public void DiscardInputBuffer()
    {
        if (!IsOpen)
        {
            throw new IOException("串口已关闭。");
        }

        DiscardCount++;
        while (_rx.Reader.TryRead(out _))
        {
        }
    }

    public void Dispose()
    {
        IsOpen = false;
        IsDisposed = true;
        _rx.Writer.TryComplete();
    }

    private async ValueTask<int> ReadCoreAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (!IsOpen)
        {
            throw new IOException("串口已断开。");
        }

        if (buffer.IsEmpty)
        {
            return 0;
        }

        if (!await _rx.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new IOException("串口已关闭。");
        }

        var count = 0;
        while (count < buffer.Length && _rx.Reader.TryRead(out var value))
        {
            buffer.Span[count++] = value;
        }

        return count;
    }

    private async ValueTask WriteCoreAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsOpen)
        {
            throw new IOException("串口已断开。");
        }

        if (OnWriteAsync is not null)
        {
            await OnWriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class FakePortStream(FakeSerialPort owner) : Stream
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

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            owner.ReadCoreAsync(buffer, cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            owner.WriteCoreAsync(buffer, cancellationToken);

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
