namespace Anvil.Kernel.Connectivity;

public sealed record ConnectionPolicy
{
    public TimeSpan ConnectTimeout { get; init => field = Positive(value); } = TimeSpan.FromSeconds(5);

    /// <summary>首次重连前的等待，之后逐次翻倍。</summary>
    public TimeSpan InitialRetryDelay { get; init => field = Positive(value); } = TimeSpan.FromSeconds(1);

    public TimeSpan MaxRetryDelay { get; init => field = Positive(value); } = TimeSpan.FromSeconds(30);

    /// <summary>最多连续重试几次，不填则一直试。</summary>
    public int? MaxRetries
    {
        get;
        init
        {
            if (value is { } count)
            {
                ArgumentOutOfRangeException.ThrowIfNegative(count, nameof(MaxRetries));
            }

            field = value;
        }
    }

    internal TimeSpan GetRetryDelay(int retry)
    {
        Validate();
        return TimeSpan.FromTicks(
            (long)Math.Min(InitialRetryDelay.Ticks * Math.Pow(2, retry - 1), MaxRetryDelay.Ticks));
    }

    /// <summary>校验重试参数组合是否合法。</summary>
    public void Validate() =>
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxRetryDelay, InitialRetryDelay, nameof(MaxRetryDelay));

    // 上限是 .NET 定时器能接受的最大值。
    private static TimeSpan Positive(
        TimeSpan value,
        [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero, name);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, TimeSpan.FromMilliseconds(uint.MaxValue - 1), name);
        return value;
    }
}
