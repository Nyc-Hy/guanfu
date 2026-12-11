using Guanfu.Application.Services;

namespace Guanfu.Web;

/// <summary>
/// 记忆的两件后台杂事：定时检查原生记忆来源有没有更新（只跑人开了「定时检查」的来源，
/// 读的范围仍然是人确认过的那一些），以及清掉过了保留期的读取明细。
///
/// 放在 Web 层是因为 BackgroundService 属于 Hosting —— 应用层刻意不依赖 Hosting（它只该有业务用例）。
/// 日志里只记个数：来源里可能是别的项目、甚至个人的内容，不往日志里抄。
/// </summary>
public sealed class MemoryMaintenanceJob(
    IServiceScopeFactory scopeFactory,
    IConfiguration configuration,
    ILogger<MemoryMaintenanceJob> logger) : BackgroundService
{
    /// <summary>多久检查一遍。</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    /// <summary>读取明细默认留多少天（配置 Guanfu:MemoryReadRetentionDays；0 = 不清理）。</summary>
    public const int DefaultReadRetentionDays = 90;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 启动后先等一会儿：刚起来时来源跟启动前一样，马上查一遍没有意义
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CheckOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // 一轮失败不能拖垮服务 —— 记日志，下一轮再来
                logger.LogWarning(ex, "记忆的定时检查失败。");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>跑一遍。公开出来是为了能手动触发与测试。</summary>
    public async Task<(int Synced, int ReadsRemoved)> CheckOnceAsync(CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var sources = scope.ServiceProvider.GetRequiredService<MemorySourceService>();
        var synced = await sources.SyncDueAsync(cancellationToken);
        if (synced > 0)
        {
            logger.LogInformation("定时检查记忆来源：同步了 {Count} 个。", synced);
        }

        // 读取明细按保留期清理；任务对记忆版本的引用不清 —— 它是旧任务还原当时依据的那条线
        var days = configuration.GetValue<int?>("Guanfu:MemoryReadRetentionDays") ?? DefaultReadRetentionDays;
        if (days <= 0)
        {
            return (synced, 0);
        }

        var removed = await scope.ServiceProvider.GetRequiredService<MemoryService>()
            .CleanupReadsAsync(DateTimeOffset.UtcNow.AddDays(-days), cancellationToken);
        if (removed > 0)
        {
            logger.LogInformation("清理了 {Count} 条过期的记忆读取记录。", removed);
        }

        return (synced, removed);
    }
}
