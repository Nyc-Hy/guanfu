using Guanfu.Application.Services;

namespace Guanfu.Tests;

/// <summary>
/// 项目编号空间的互斥锁（规矩 12）。
///
/// 现行编号与旧编号别名在两张表里，唯一索引拦不住跨表的冲突，
/// 只能靠这把锁把「查完再写」串起来。这里钉住它确实串行、确实会放、确实不误伤别的项目。
/// </summary>
public sealed class TaskKeySpaceLockTests
{
    [Fact]
    public async Task 同一个项目串行()
    {
        var projectId = Guid.NewGuid();
        var first = await TaskKeySpaceLock.AcquireAsync(projectId);

        var second = TaskKeySpaceLock.AcquireAsync(projectId);
        await Task.Delay(100);
        Assert.False(second.IsCompleted, "第一把锁没放之前，同一个项目的第二把不该拿到。");

        first.Dispose();

        using var acquired = await second.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task 别的项目不受影响()
    {
        using var mine = await TaskKeySpaceLock.AcquireAsync(Guid.NewGuid());

        // 别的项目要等的话就是串错了：编号空间是按项目分的
        using var other = await TaskKeySpaceLock.AcquireAsync(Guid.NewGuid())
            .WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task 重复释放不会把信号量放两次()
    {
        var projectId = Guid.NewGuid();
        var first = await TaskKeySpaceLock.AcquireAsync(projectId);
        first.Dispose();
        first.Dispose();

        // 放两次的话信号量会变成 2，后面就可能两个人同时进临界区
        using var again = await TaskKeySpaceLock.AcquireAsync(projectId).WaitAsync(TimeSpan.FromSeconds(5));
        var third = TaskKeySpaceLock.AcquireAsync(projectId);
        await Task.Delay(100);
        Assert.False(third.IsCompleted, "信号量被多放了一次 —— 互斥已经漏了。");

        again.Dispose();
        using var thirdAcquired = await third.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task 取消时不再等()
    {
        var projectId = Guid.NewGuid();
        using var held = await TaskKeySpaceLock.AcquireAsync(projectId);

        using var cts = new CancellationTokenSource();
        var waiting = TaskKeySpaceLock.AcquireAsync(projectId, cts.Token);
        await Task.Delay(50);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }
}
