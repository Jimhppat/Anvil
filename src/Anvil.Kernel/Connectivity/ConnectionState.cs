namespace Anvil.Kernel.Connectivity;

public enum ConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    WaitingToRetry,
    Disconnecting,

    /// <summary>连接故障，已停止重试。</summary>
    Faulted,
}
