using Anvil.Kernel.Connectivity;

namespace Anvil.Hardware.Channels;

/// <summary>一条可串行收发字节流的硬件通道。</summary>
public interface IByteChannel : IAsyncDisposable
{
    IConnection Connection { get; }

    /// <summary>排队执行一次带返回值的字节流收发。</summary>
    Task<TResult> ExchangeAsync<TResult>(
        Func<Stream, CancellationToken, Task<TResult>> exchange,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);

    /// <summary>排队执行一次无返回值的字节流收发。</summary>
    Task ExchangeAsync(
        Func<Stream, CancellationToken, Task> exchange,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);
}
