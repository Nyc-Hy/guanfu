namespace Guanfu.Web.Components;

/// <summary>
/// 页面改了侧栏上摆的东西（项目列表、待批数）时喊一声，侧栏立刻刷新。
///
/// 侧栏自己每 30 秒刷一次；光靠它的话，刚建完项目侧栏还写着「还没有项目」，
/// 跟主区域里刚出现的项目对不上。
/// </summary>
public sealed class SidebarRefresh
{
    private event Action? Changed;

    /// <summary>侧栏订阅。返回的句柄用来退订（电路断开时）。</summary>
    public IDisposable Subscribe(Action handler)
    {
        Changed += handler;
        return new Subscription(() => Changed -= handler);
    }

    /// <summary>页面改了侧栏上的东西之后调用。</summary>
    public void Notify() => Changed?.Invoke();

    private sealed class Subscription(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
