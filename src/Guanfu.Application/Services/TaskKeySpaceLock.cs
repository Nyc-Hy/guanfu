using System.Collections.Concurrent;

namespace Guanfu.Application.Services;

/// <summary>
/// 项目「编号空间」的互斥锁（规矩 12）。
///
/// 现行编号（<c>tasks.Key</c>）与旧编号别名（<c>task_key_aliases</c>）在两张表里，
/// 各自有唯一索引兜底，但**拦不住跨表的冲突** —— 「别名不能占用现行编号、现行编号也不能占用别名」
/// 这条只能靠「查完再写」中间不许别人插进来。两边都是先查后写，
/// 两个请求同时来就可能都通过检查：一个登记了旧号 REQ-002，另一个建了现行编号 REQ-002，
/// 同一个号同时指两条任务，「按编号找任务」就有歧义了。
///
/// 观复只有 Web 进程一个写者（规矩 1），所以进程内按项目串行就够了 ——
/// 数据库自己的锁只保证不写坏，不保证「查的时候别人没刚写」。
///
/// **别在已经拿着这把锁的调用里再调会拿锁的方法**：信号量不可重入，会自己把自己锁死。
/// 两个调用方（建任务、登记旧号）都是顶层入口，工具与界面不会互相嵌套。
/// </summary>
public static class TaskKeySpaceLock
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Gates = new();

    /// <summary>
    /// 拿到这个项目编号空间的锁，用完 <c>using</c> 释放。别的项目不受影响。
    /// </summary>
    public static async Task<IDisposable> AcquireAsync(
        Guid projectId, CancellationToken cancellationToken = default)
    {
        var gate = Gates.GetOrAdd(projectId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;

        public void Dispose()
        {
            // 重复 Dispose 不该把信号量放两次（会抛 SemaphoreFullException）。
            Interlocked.Exchange(ref _gate, null)?.Release();
        }
    }
}
