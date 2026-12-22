using System.IO.Ports;
using Anvil.Hardware.Channels.Tcp;
using Anvil.Kernel.Connectivity;

namespace Anvil.Hardware.Channels.Serial;

/// <summary>串口或 RS-485 总线通道的连接与读写参数。</summary>
public sealed record SerialChannelOptions
{
    public required string PortName
    {
        get;
        init
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value, nameof(PortName));
            field = value.Trim();
        }
    }

    public int BaudRate
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value, nameof(BaudRate));
            field = value;
        }
    } = 9600;

    public int DataBits
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 5, nameof(DataBits));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 8, nameof(DataBits));
            field = value;
        }
    } = 8;

    public Parity Parity
    {
        get;
        init => field = ValidEnum(value, nameof(Parity));
    } = Parity.None;

    public StopBits StopBits
    {
        get;
        init
        {
            if (value is not (StopBits.One or StopBits.Two or StopBits.OnePointFive))
            {
                throw new ArgumentOutOfRangeException(nameof(StopBits), value, "停止位设置无效。");
            }

            field = value;
        }
    } = StopBits.One;

    public Handshake Handshake
    {
        get;
        init => field = ValidEnum(value, nameof(Handshake));
    } = Handshake.None;

    public bool DtrEnable { get; init; }

    public bool RtsEnable { get; init; }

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
    public TimeSpan IoTimeout { get; init => field = ChannelIo.PositiveTimeout(value); } = TimeSpan.FromSeconds(1);

    /// <summary>两次收发之间的最小静默间隔（如 RS-485 帧间隔）。</summary>
    public TimeSpan InterFrameDelay { get; init => field = ChannelIo.NonNegativeDelay(value); } = TimeSpan.Zero;

    /// <summary>每次收发前排空缓冲区残留旧数据。</summary>
    public bool DiscardUnreadBeforeExchange { get; init; } = true;

    private static TEnum ValidEnum<TEnum>(TEnum value, string name)
        where TEnum : struct, Enum
    {
        if (!Enum.IsDefined(value))
        {
            throw new ArgumentOutOfRangeException(name, value, "枚举值无效。");
        }

        return value;
    }
}
