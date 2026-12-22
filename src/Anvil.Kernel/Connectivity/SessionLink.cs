using Microsoft.Extensions.Logging;

namespace Anvil.Kernel.Connectivity;

/// <summary>一个会话从打开、读写排队到关闭的全过程，用完即弃。</summary>
internal sealed class SessionLink<TSession>(
    Func<Action<string>, CancellationToken, Task<TSession>> openAsync,
    Func<Exception, ErrorKind> classifyError,
    ILogger logger)
    where TSession : IAsyncDisposable
{
    // 每个会话一个信号，避免旧通知误伤新会话。
    private readonly TaskCompletionSource<ChannelFailure> _lost =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    // 不释放信号量和取消源，迟到的调用方可能还在用。
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly CancellationTokenSource _closing = new();
    private TSession? _session;

    /// <summary>断线时完成。</summary>
    public Task<ChannelFailure> Lost => _lost.Task;

    private bool IsUsable => !_closing.IsCancellationRequested && !_lost.Task.IsCompleted;

    /// <summary>打开会话，失败时返回原因。</summary>
    public async Task<ChannelFailure?> OpenAsync(TimeSpan connectTimeout, TimeProvider time, CancellationToken stop)
    {
        using var timeout = new CancellationTokenSource(connectTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, timeout.Token);

        try
        {
            var session = await openAsync(
                reason => _lost.TrySetResult(new ChannelFailure(ErrorKind.ChannelTransient, reason, null)),
                linked.Token).ConfigureAwait(false);
            if (session is null)
            {
                return new ChannelFailure(ErrorKind.ChannelPermanent, "打开会话返回了空对象。", null);
            }

            _session = session;
            return null;
        }
        catch (Exception ex) when (stop.IsCancellationRequested)
        {
            if (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "断开时，正在进行的连接报错");
            }

            throw new OperationCanceledException("连接已被主动断开中止。", ex, stop);
        }
        catch (Exception ex) when (timeout.IsCancellationRequested)
        {
            return new ChannelFailure(
                ErrorKind.ChannelTransient, $"连接超时（{connectTimeout.TotalSeconds:0.###} 秒）。", ex);
        }
        catch (Exception ex)
        {
            // 打开时的 OperationFailed 按临时问题重试。
            return Classify(ex, opening: true);
        }
    }

    public async Task<TResult> ExecuteAsync<TResult>(
        Func<TSession, CancellationToken, Task<TResult>> action,
        CancellationToken cancellationToken)
    {
        ThrowIfUnusable();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);

        try
        {
            await _turn.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw Interrupted(ex);
        }

        try
        {
            // 排队期间通道可能已经断了。
            ThrowIfUnusable();

            // 取消和轮到执行可能同时发生。
            cancellationToken.ThrowIfCancellationRequested();

            return await RunAsync(action, linked.Token, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>拒绝新操作并取消在途操作（立即返回）。</summary>
    public void BeginClose() => _closing.CancelInBackground(logger);

    public async Task CloseAsync()
    {
        BeginClose();

        // 等在途操作退出并占住，不再放行。
        await _turn.WaitAsync(CancellationToken.None).ConfigureAwait(false);

        try
        {
            await _session!.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "关闭会话时报错");
        }
    }

    private async Task<TResult> RunAsync<TResult>(
        Func<TSession, CancellationToken, Task<TResult>> action,
        CancellationToken linkedToken,
        CancellationToken callerToken)
    {
        try
        {
            return await action(_session!, linkedToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (_closing.IsCancellationRequested)
        {
            throw Interrupted(ex);
        }
        catch (Exception ex) when (IsUsable)
        {
            var failure = Classify(ex, opening: false);
            if (failure is not null)
            {
                _lost.TrySetResult(failure);
            }

            throw;
        }
    }

    private ChannelFailure? Classify(Exception ex, bool opening)
    {
        try
        {
            var kind = classifyError(ex);
            if (!opening && kind == ErrorKind.OperationFailed)
            {
                return null;
            }

            return new ChannelFailure(
                kind == ErrorKind.ChannelPermanent ? ErrorKind.ChannelPermanent : ErrorKind.ChannelTransient,
                ex.Message,
                ex);
        }
        catch (Exception classifierError)
        {
            logger.LogError(classifierError, "错误分类器抛出异常");
            return new ChannelFailure(ErrorKind.ChannelPermanent, classifierError.Message, classifierError);
        }
    }

    private void ThrowIfUnusable()
    {
        if (!IsUsable)
        {
            throw new IOException("通道未连接。");
        }
    }

    private static IOException Interrupted(Exception inner) => new("通道已断开，操作中止。", inner);
}
