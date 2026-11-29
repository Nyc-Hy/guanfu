using System.Net;
using Guanfu.Web;
using Microsoft.AspNetCore.Http;

namespace Guanfu.Tests;

/// <summary>
/// 造一个「从本机直接发出来的」请求上下文，给要判本机直连的门用
/// （MCP 免凭证、按本地路径收文件）。
///
/// 「转发之前的对端地址」由真正的 <see cref="OriginalRemoteAddressMiddleware"/> 记下 ——
/// 这里不手填内部键，中间件改了键名测试也不会悄悄失真。
/// </summary>
internal static class LocalRequest
{
    public static DefaultHttpContext Create(string path = "/mcp", IPAddress? remote = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        context.Connection.RemoteIpAddress = remote ?? IPAddress.Loopback;

        // 只为让它把对端地址记进 Items：它往下调的是个空终点
        new OriginalRemoteAddressMiddleware(_ => Task.CompletedTask)
            .InvokeAsync(context)
            .GetAwaiter()
            .GetResult();

        return context;
    }
}
