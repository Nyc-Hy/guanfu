using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Guanfu.Infrastructure;

namespace Guanfu.Tests;

/// <summary>
/// 数一数一个 DbContext 一共发了几条查询 —— 用来钉住「没有 N+1」「同一件事不重复查」。
/// 只数读（SELECT）；写不经过这里。
/// </summary>
internal sealed class QueryCounter : DbCommandInterceptor
{
    public int Selects { get; set; }

    /// <summary>和 <paramref name="owner"/> 共用一条连接、但挂上计数器的选项。</summary>
    public static DbContextOptions<GuanfuDbContext> OptionsFor(GuanfuDbContext owner, QueryCounter counter) =>
        new DbContextOptionsBuilder<GuanfuDbContext>()
            .UseSqlite(owner.Database.GetDbConnection())
            .AddInterceptors(counter)
            .Options;

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Selects++;
        return result;
    }

    // 异步查询走的是这条，不经过上面那个同步方法
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Selects++;
        return new ValueTask<InterceptionResult<DbDataReader>>(result);
    }
}
