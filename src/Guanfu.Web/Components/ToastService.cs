namespace Guanfu.Web.Components;

/// <summary>
/// 「飘一下就走」的提示（toast）：全站同一时刻只出一条，由布局里的 ToastHost 画出来。
///
/// 页面不直接调它 —— 页面里写 &lt;TransientNotice Error="X" /&gt;，X 换成一条新的它就送进来。
///
/// 必须是电路级（Scoped）：提示只该出现在点按钮的那个浏览器标签页里，
/// 不能像 <see cref="SidebarRefresh"/> 那样广播给所有连着的浏览器。
/// </summary>
public sealed class ToastService
{
    private event Action? Changed;

    /// <summary>此刻摆着的那条；没有就是 null。</summary>
    public PageError? Current { get; private set; }

    /// <summary>第几条了。每送进来一条加一 —— ToastHost 拿它当 key，换了消息 DOM 也换一个新的，入场动画才放得出来。</summary>
    public int Version { get; private set; }

    /// <summary>布局订阅。返回的句柄用来退订（电路断开时）。</summary>
    public IDisposable Subscribe(Action handler)
    {
        Changed += handler;
        return new Subscription(() => Changed -= handler);
    }

    /// <summary>送进来一条新的：上一条还没走的话，直接被它换掉。</summary>
    public void Show(PageError error)
    {
        ArgumentNullException.ThrowIfNull(error);

        Current = error;
        Version++;
        Changed?.Invoke();
    }

    public void Dismiss()
    {
        if (Current is null)
        {
            return;
        }

        Current = null;
        Changed?.Invoke();
    }

    private sealed class Subscription(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
