using System.Net;

namespace Guanfu.Web;

/// <summary>
/// 敏感端点的人工凭证门禁。
///
/// 放在最前面（静态文件 / 路由之前）：敏感端点没凭证就别让它走到业务代码。
/// </summary>
public sealed class HumanTokenMiddleware
{
    private readonly RequestDelegate _next;
    private readonly HumanTokenAccessor _tokens;

    public HumanTokenMiddleware(RequestDelegate next, HumanTokenAccessor tokens)
    {
        _next = next;
        _tokens = tokens;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!HumanTokenPolicy.IsSensitiveEndpoint(context.Request.Method, context.Request.Path.Value))
        {
            // 普通端点保持开放：读 + 普通任务写，agent / CI 都要用
            await _next(context);
            return;
        }

        // owner 的万能钥匙
        if (_tokens.IsAuthorized(context.Request))
        {
            await _next(context);
            return;
        }

        // 成员会话：团队成员在自己电脑上用的是**自己的账号**，
        // 不是 owner 的钥匙 —— 敏感端点不能只认人工凭证。
        if (context.User.Identity?.IsAuthenticated == true)
        {
            var method = context.Request.Method;
            var path = context.Request.Path.Value;

            if (MemberSessionPolicy.AllowsMember(method, path))
            {
                await _next(context);
                return;
            }

            if (MemberSessionPolicy.AllowsAdmin(method, path) &&
                MemberAuth.IsAdmin(context.User))
            {
                await _next(context);
                return;
            }
        }

        // 钥匙文件落在哪只告诉本机直连的调用方：远程拿到的是不含路径的那一份。
        var body = _tokens.IsDirectLoopbackRequest(context)
            ? HumanTokenPolicy.UnauthorizedBodyLocal
            : HumanTokenPolicy.UnauthorizedBody;

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(body, context.RequestAborted);
    }
}

/// <summary>
/// 记下转发头生效之前的真实对端地址。
///
/// 必须排在 UseForwardedHeaders 之前：不然「本机引导」接口会被 X-Forwarded-For
/// 骗过去 —— 远程攻击者只要带一个 X-Forwarded-For: 127.0.0.1 就能伪装成本机。
/// </summary>
public sealed class OriginalRemoteAddressMiddleware
{
    internal const string ItemKey = "guanfu.original-remote-address";

    private readonly RequestDelegate _next;

    public OriginalRemoteAddressMiddleware(RequestDelegate next) => _next = next;

    public Task InvokeAsync(HttpContext context)
    {
        context.Items[ItemKey] = context.Connection.RemoteIpAddress;
        return _next(context);
    }

    /// <summary>转发之前的对端地址；中间件没跑过就是 null。</summary>
    public static IPAddress? Get(HttpContext context) =>
        context.Items.TryGetValue(ItemKey, out var value) ? value as IPAddress : null;
}
