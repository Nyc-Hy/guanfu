using System.Collections.Concurrent;

namespace Guanfu.Application.Services;

/// <summary>
/// 一个项目的记忆合并 / 撤销的互斥锁。
///
/// 合并是「先认批次、再算计划、后写」，写在事务里 —— 但事务是读完才升级成写的：两个请求同时导同一个包，
/// 都读到「没导过」，先写的提交了，后写的再去写就撞上锁报错。批次标识本来就保证重试幂等，
/// 缺的只是让后进来的**等前者提交再认批次**，而不是各读各的。
///
/// 观复只有 Web 进程一个写者（规矩 1），进程内按项目串行就够了（与 <see cref="TaskKeySpaceLock"/> 同一个道理）。
/// 合并与撤销都是顶层入口，不互相嵌套 —— 信号量不可重入。
/// </summary>
public static class MemoryImportLock
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Gates = new();

    /// <summary>拿到这个项目的记忆合并锁，用完 <c>using</c> 释放。别的项目不受影响。</summary>
    public static async Task<IDisposable> AcquireAsync(Guid projectId, CancellationToken cancellationToken = default)
    {
        var gate = Gates.GetOrAdd(projectId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }
}
