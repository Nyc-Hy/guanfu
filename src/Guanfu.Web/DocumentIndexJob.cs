using Guanfu.Application.Services;

namespace Guanfu.Web;

internal sealed class DocumentIndexJob(IServiceScopeFactory scopeFactory, ILogger<DocumentIndexJob> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        const int batchSize = 20;
        // 先让宿主开始接请求，再按小批补齐旧文档和新上传的文档。
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(5);
            try
            {
                using var scope = scopeFactory.CreateScope();
                var documents = scope.ServiceProvider.GetRequiredService<IDocumentService>();
                if (await documents.IndexPendingAsync(batchSize, stoppingToken) == batchSize)
                {
                    delay = TimeSpan.FromMilliseconds(200);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "回填文档搜索索引失败，将重试。");
            }

            await Task.Delay(delay, stoppingToken);
        }
    }
}
