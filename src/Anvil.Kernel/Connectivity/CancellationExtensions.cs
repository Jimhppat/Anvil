using Microsoft.Extensions.Logging;

namespace Anvil.Kernel.Connectivity;

internal static class CancellationExtensions
{
    /// <summary>发出取消信号，不等回调跑完，避免和调用方互相等死。</summary>
    public static void CancelInBackground(this CancellationTokenSource source, ILogger logger)
    {
        _ = CancelAsync();

        async Task CancelAsync()
        {
            try
            {
                await source.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "取消回调抛出异常");
            }
        }
    }
}
