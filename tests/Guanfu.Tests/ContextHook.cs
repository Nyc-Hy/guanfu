using System.Reflection;
using System.Runtime.ExceptionServices;
using Guanfu.Application;

namespace Guanfu.Tests;

/// <summary>
/// 给 <see cref="IAppDbContext"/> 包一层：别的一律转给真上下文，只有「保存」这一步可以插一手。
/// 测试里用来在事务写到一半之后制造失败或取消，验「中途出事不留半截」——
/// 事务里的保存只有真的跑到一半才测得出回滚，从外面注入不进去。
/// </summary>
internal static class ContextHook
{
    /// <summary>每次保存成功之后执行 <paramref name="afterSave"/>（第几次保存从 1 数起）。</summary>
    public static IAppDbContext AfterSave(this IAppDbContext inner, Action<int> afterSave) => Create(inner, afterSave, null);

    /// <summary>第 <paramref name="failingCall"/> 次保存直接抛 <paramref name="error"/>，根本不到数据库。</summary>
    public static IAppDbContext FailSave(this IAppDbContext inner, int failingCall, Exception error) =>
        Create(inner, null, call => call == failingCall ? error : null);

    private static IAppDbContext Create(IAppDbContext inner, Action<int>? afterSave, Func<int, Exception?>? failOn)
    {
        var proxy = DispatchProxy.Create<IAppDbContext, SaveHook>();
        var hook = (SaveHook)(object)proxy;
        hook.Inner = inner;
        hook.AfterSave = afterSave;
        hook.FailOn = failOn;
        return proxy;
    }

    // DispatchProxy 要求代理类不能是 sealed（它要在运行时继承出一个实现）
    public class SaveHook : DispatchProxy
    {
        public IAppDbContext Inner { get; set; } = null!;
        public Action<int>? AfterSave { get; set; }
        public Func<int, Exception?>? FailOn { get; set; }
        private int _calls;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null)
            {
                return null;
            }

            if (targetMethod.Name == nameof(IAppDbContext.SaveChangesAsync))
            {
                var call = Interlocked.Increment(ref _calls);
                return FailOn?.Invoke(call) is { } error ? Task.FromException<int>(error) : Save(targetMethod, args, call);
            }

            try
            {
                return targetMethod.Invoke(Inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                // 把真实的异常原样抛出去，别裹一层 TargetInvocationException
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        private async Task<int> Save(MethodInfo targetMethod, object?[]? args, int call)
        {
            var count = await (Task<int>)targetMethod.Invoke(Inner, args)!;
            AfterSave?.Invoke(call);
            return count;
        }
    }
}
