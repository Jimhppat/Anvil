using Microsoft.Extensions.Logging;

namespace Anvil.Kernel.Connectivity;

/// <summary>按入队顺序串行派发状态变化日志与事件。</summary>
internal sealed class StateEvents(IConnection owner, ILogger logger)
{
    private readonly Lock _gate = new();
    private readonly Queue<ConnectionState> _queue = new();
    private bool _publishing;

    public event Action<IConnection>? Changed;

    public void Enqueue(ConnectionState state)
    {
        lock (_gate)
        {
            _queue.Enqueue(state);
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            if (_publishing || _queue.Count == 0)
            {
                return;
            }

            _publishing = true;
        }

        while (true)
        {
            ConnectionState state;
            lock (_gate)
            {
                if (!_queue.TryDequeue(out state))
                {
                    _publishing = false;
                    return;
                }
            }

            Publish(state);
        }
    }

    private void Publish(ConnectionState state)
    {
        logger.LogInformation("通道状态：{State}", state);

        foreach (var handler in Delegate.EnumerateInvocationList(Changed))
        {
            try
            {
                handler(owner);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "状态变化的处理方抛出异常");
            }
        }
    }
}
