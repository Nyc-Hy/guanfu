using Guanfu.Web.Components;

namespace Guanfu.Tests;

/// <summary>
/// toast 的中转站：全站同一时刻只出一条 —— 布局里的 ToastHost 靠它的通知画出来、靠 Version 换 DOM。
/// </summary>
public class ToastServiceTests
{
    [Fact]
    public void 送进来一条就是当前这条并且通知布局()
    {
        var toast = new ToastService();
        var notified = 0;
        using var subscription = toast.Subscribe(() => notified++);

        var first = PageError.Notice("已保存。");
        toast.Show(first);

        Assert.Same(first, toast.Current);
        Assert.Equal(1, notified);
        Assert.Equal(1, toast.Version);
    }

    [Fact]
    public void 新的一条直接换掉上一条()
    {
        var toast = new ToastService();
        toast.Show(PageError.Notice("已保存。"));
        toast.Show(PageError.Simple("保存项目设置失败。"));

        Assert.Equal("保存项目设置失败。", toast.Current?.Message);
        Assert.Equal(2, toast.Version);
    }

    [Fact]
    public void 没有提示时收走不惊动布局()
    {
        var toast = new ToastService();
        var notified = 0;
        using var subscription = toast.Subscribe(() => notified++);

        toast.Dismiss();

        Assert.Null(toast.Current);
        Assert.Equal(0, notified);
    }

    [Fact]
    public void 退订之后不再收到通知()
    {
        var toast = new ToastService();
        var notified = 0;
        var subscription = toast.Subscribe(() => notified++);
        subscription.Dispose();

        toast.Show(PageError.Notice("已保存。"));

        Assert.Equal(0, notified);
        // 通知没人收，提示本身还在：晚一步订阅的布局照样画得出当前这条
        Assert.NotNull(toast.Current);
    }
}
