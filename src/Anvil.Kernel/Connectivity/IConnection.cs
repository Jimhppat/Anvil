namespace Anvil.Kernel.Connectivity;

/// <summary>一条通道的连接控制与状态（线程安全）。</summary>
public interface IConnection
{
    ConnectionState State { get; }

    int RetryCount { get; }

    /// <summary>最近一次通道报错，恢复后清空。</summary>
    string? LastError { get; }

    /// <summary>请求连接通道（立即返回）。</summary>
    void Connect();

    /// <summary>断开通道并等资源释放干净。</summary>
    /// <param name="cancellationToken">只取消等待，不取消断开。</param>
    Task DisconnectAsync(CancellationToken cancellationToken = default);

    /// <summary>状态变化后触发（任意线程，不要在回调里阻塞）。</summary>
    event Action<IConnection>? StateChanged;
}
