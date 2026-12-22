using System.Net;
using Anvil.Kernel.Connectivity;

namespace Anvil.Hardware.Channels.Tcp;

/// <summary>TCP 通道的连接与读写参数。</summary>
public sealed record TcpChannelOptions
{
    public required string Host
    {
        get;
        init
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value, nameof(Host));
            field = value.Trim();
        }
    }

    public required int Port
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, IPEndPoint.MinPort + 1, nameof(Port));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, IPEndPoint.MaxPort, nameof(Port));
            field = value;
        }
    }

    public ConnectionPolicy Policy
    {
        get;
        init
        {
            ArgumentNullException.ThrowIfNull(value, nameof(Policy));
            value.ValidatePolicy();
            field = value;
        }
    } = new();

    /// <summary>单次收发的默认超时。</summary>
    public TimeSpan IoTimeout { get; init => field = ChannelIo.PositiveTimeout(value); } = TimeSpan.FromSeconds(3);

    /// <summary>关闭 Nagle 合并，降低小报文延迟。</summary>
    public bool NoDelay { get; init; } = true;

    /// <summary>系统层 TCP 探活间隔，设空则关闭。</summary>
    public TimeSpan? KeepAliveInterval
    {
        get;
        init => field = value is { } interval ? ValidKeepAlive(interval) : null;
    } = TimeSpan.FromSeconds(15);

    /// <summary>每次收发前排空缓冲区残留旧数据。</summary>
    public bool DiscardUnreadBeforeExchange { get; init; } = true;

    private static TimeSpan ValidKeepAlive(TimeSpan value)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.FromSeconds(1), nameof(KeepAliveInterval));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, TimeSpan.FromHours(24), nameof(KeepAliveInterval));
        return value;
    }
}

internal static class PolicyValidationExtensions
{
    public static void ValidatePolicy(this ConnectionPolicy policy) =>
        ArgumentOutOfRangeException.ThrowIfLessThan(policy.MaxRetryDelay, policy.InitialRetryDelay, nameof(policy));
}
