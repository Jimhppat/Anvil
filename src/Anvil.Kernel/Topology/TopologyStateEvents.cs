using System.Collections.Immutable;
using Microsoft.Extensions.Logging;

namespace Anvil.Kernel.Topology;

/// <summary>单节点启停状态变更事件参数。</summary>
public readonly record struct TopologyStateChangedEventArgs(
    TopologyNode TargetNode,
    bool IsSelfEnabled,
    bool IsEnabled,
    ImmutableArray<TopologyNode> EffectiveChangedNodes);

/// <summary>按入队顺序串行派发拓扑启停日志与事件。</summary>
internal sealed class TopologyStateEvents(TopologyState owner, ILogger logger)
{
    private readonly Lock _gate = new();
    private readonly Queue<TopologyStateChangedEventArgs> _queue = new();
    private bool _publishing;

    public event Action<TopologyState, TopologyStateChangedEventArgs>? Changed;

    public void Enqueue(TopologyStateChangedEventArgs args)
    {
        lock (_gate)
        {
            _queue.Enqueue(args);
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
            TopologyStateChangedEventArgs args;
            lock (_gate)
            {
                if (!_queue.TryDequeue(out args))
                {
                    _publishing = false;
                    return;
                }
            }

            Publish(args);
        }
    }

    private void Publish(TopologyStateChangedEventArgs args)
    {
        logger.LogInformation(
            "节点 {Address} 启停变更：自身={SelfEnabled}，有效={Effective}，级联数={CascadedCount}。",
            args.TargetNode.Address,
            args.IsSelfEnabled,
            args.IsEnabled,
            args.EffectiveChangedNodes.Length);

        foreach (var handler in Delegate.EnumerateInvocationList(Changed))
        {
            try
            {
                handler(owner, args);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "拓扑状态变化的处理方抛出异常。");
            }
        }
    }
}
