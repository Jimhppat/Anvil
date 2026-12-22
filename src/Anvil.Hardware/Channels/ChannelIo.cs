using System.Runtime.CompilerServices;

namespace Anvil.Hardware.Channels;

internal static class ChannelIo
{
    private static readonly TimeSpan MaxTimerSpan = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    public static TimeSpan PositiveTimeout(TimeSpan value, [CallerMemberName] string? name = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero, name);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, MaxTimerSpan, name);
        return value;
    }

    public static TimeSpan NonNegativeDelay(TimeSpan value, [CallerMemberName] string? name = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero, name);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, MaxTimerSpan, name);
        return value;
    }

    /// <summary>为单次读写套上独立超时，与通道关闭取消区分开。</summary>
    public static async Task<TResult> RunWithTimeoutAsync<TResult>(
        Stream stream,
        Func<Stream, CancellationToken, Task<TResult>> exchange,
        TimeSpan timeout,
        TimeProvider time,
        CancellationToken sessionToken)
    {
        using var timeoutCts = new CancellationTokenSource(timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, timeoutCts.Token);

        try
        {
            return await exchange(stream, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
            when (timeoutCts.IsCancellationRequested && !sessionToken.IsCancellationRequested)
        {
            throw new TimeoutException($"单次读写超时（{timeout.TotalSeconds:0.###} 秒）。", ex);
        }
    }
}
