namespace Anvil.Kernel.Connectivity;

/// <summary>报错的影响范围。</summary>
public enum ErrorKind
{
    /// <summary>通道临时问题，自动重连。</summary>
    ChannelTransient,

    /// <summary>通道硬错误，停止重试。</summary>
    ChannelPermanent,

    /// <summary>单次读写失败，不影响通道。</summary>
    OperationFailed,
}
