using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Web;

/// <summary>
/// MCP 端点的门禁。
///
/// 三种进法：
/// - **凭证**（团队部署）：签发时绑定了身份（成员名 / agent id）与可见项目；
/// - **共享人工凭证**（本机单人用）：数据目录里那个 token —— 它是 owner，全权；
/// - **什么都不带**（单人形态）：请求是从本机直接发出来的，且这个观复没建过成员、
///   没有还在生效的凭证 —— 那就没有「谁」可分，agent 不需要钥匙。
///
/// 认证通过后，身份放进 <see cref="HttpContext.Items"/>，
/// 工具层拿它当「我是谁」与「我能看哪些项目」。
/// </summary>
public sealed class CredentialMiddleware
{
    /// <summary>认证出来的身份放在这里（HttpContext.Items 的键）。</summary>
    internal const string ItemKey = "guanfu.credential";

    /// <summary>请求头名（agent 客户端配置里写这个）。</summary>
    public const string HeaderName = "X-Guanfu-Token";

    /// <summary>也认标准的 Authorization: Bearer。</summary>
    public const string AuthorizationScheme = "Bearer";

    private const string UnauthorizedBody =
        "{\"ok\":false,\"error\":\"" +
        "MCP 端点要凭证：这个观复建过成员或发过凭证，或者这次带的凭证无效" +
        "（过期 / 已吊销 / 不对）。在请求头 " + HeaderName + "（或 Authorization: Bearer）里" +
        "带一把有效的凭证，可以在「访问凭证」页签签发。" +
        "\"}";

    /// <summary>单人形态下的身份：本机这个人，全权（与 owner 同一个形状）。</summary>
    internal static readonly CredentialIdentity LocalIdentity = new(
        CredentialKind.Member,
        "local",
        [],
        "local",
        MemberId: null,
        MemberRole: MemberRole.Admin);

    private readonly RequestDelegate _next;

    public CredentialMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context)
    {
        if (!IsMcpEndpoint(context.Request.Path))
        {
            await _next(context);
            return;
        }

        var token = ReadToken(context.Request);

        // 带了钥匙就只认钥匙：配错了要说破，不能悄悄当成本人放进去 ——
        // 那样审计里的「是谁」会是假的，agent 也不知道自己的配置已经失效。
        var identity = !string.IsNullOrWhiteSpace(token)
            ? await ResolveKeyAsync(context, token)
            : await ResolveLocalAsync(context);

        if (identity is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsync(UnauthorizedBody, context.RequestAborted);
            return;
        }

        context.Items[ItemKey] = identity;

        await _next(context);
    }

    /// <summary>凭证 → 身份。无效 / 过期 / 已吊销，或者数据目录里那把人工 token。</summary>
    private static async Task<CredentialIdentity?> ResolveKeyAsync(HttpContext context, string token)
    {
        var credentials = context.RequestServices.GetService<ICredentialService>();

        if (credentials is not null)
        {
            var issued = await credentials.AuthenticateAsync(token, context.RequestAborted);

            if (issued is not null)
            {
                return issued;
            }
        }

        // 共享人工凭证也算 —— 本机单人用时，agent 用的就是它（owner，全权）。
        // 比对的是**刚才取出来的那把钥匙**，不限于它出现在哪个头里。
        var owner = context.RequestServices.GetService<HumanTokenAccessor>();

        if (owner is null || !HumanTokenPolicy.TokenMatches(token, owner.Token))
        {
            return null;
        }

        // owner 的钥匙 = 全权（含管理员角色）。
        return new CredentialIdentity(
            CredentialKind.Member,
            "owner",
            [],
            HumanTokenPolicy.Fingerprint(owner.Token) ?? "owner",
            MemberId: null,
            MemberRole: MemberRole.Admin);
    }

    /// <summary>
    /// 一把钥匙都没带：看是不是单人形态。
    ///
    /// 四个条件缺一不可 —— 少一个就是开了一扇门：
    /// 从本机直接发出来的（转发前后是同一个回环地址）、不是浏览器页面发的、
    /// 没建过成员、没有还在生效的凭证。
    /// </summary>
    private static async Task<CredentialIdentity?> ResolveLocalAsync(HttpContext context)
    {
        // 浏览器页面发出来的请求带 Origin；agent 客户端（命令行工具 / 编辑器插件）不带。
        // 挡的是「打开一个网页，它替你去叫本机的 agent 干活」。
        if (context.Request.Headers.ContainsKey("Origin"))
        {
            return null;
        }

        var tokens = context.RequestServices.GetService<HumanTokenAccessor>();
        var credentials = context.RequestServices.GetService<ICredentialService>();
        var members = context.RequestServices.GetService<MemberIdentityResolver>();

        if (tokens is null || credentials is null || members is null ||
            !tokens.IsDirectLoopbackRequest(context))
        {
            return null;
        }

        if (await members.HasMembersAsync(context.RequestAborted) ||
            await credentials.HasLiveAsync(context.RequestAborted))
        {
            return null;
        }

        return LocalIdentity;
    }

    /// <summary>MCP 端点（只有它需要这把钥匙）。</summary>
    private static bool IsMcpEndpoint(PathString path) =>
        path.StartsWithSegments("/mcp");

    /// <summary>
    /// 从请求里取凭证。
    ///
    /// 三处都认：<c>Authorization: Bearer</c>、专用头、旧的
    /// <c>X-Guanfu-Human-Token</c>（agent 的配置里可能还写着它）。
    /// </summary>
    private static string? ReadToken(HttpRequest request)
    {
        var authorization = request.Headers.Authorization.ToString();

        if (!string.IsNullOrWhiteSpace(authorization) &&
            authorization.StartsWith(AuthorizationScheme, StringComparison.OrdinalIgnoreCase))
        {
            var bearer = authorization[AuthorizationScheme.Length..].Trim();
            if (!string.IsNullOrWhiteSpace(bearer))
            {
                return bearer;
            }
        }

        var dedicated = request.Headers[HeaderName].ToString();
        if (!string.IsNullOrWhiteSpace(dedicated))
        {
            return dedicated;
        }

        var legacy = request.Headers[HumanTokenPolicy.LegacyHeaderName].ToString();

        return string.IsNullOrWhiteSpace(legacy)
            ? request.Headers[HumanTokenPolicy.HeaderName].ToString()
            : legacy;
    }
}
