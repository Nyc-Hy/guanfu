using System.Net;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Guanfu.Tests;

/// <summary>
/// MCP 端点的门。
///
/// 核心承诺：**单人形态下本机的 agent 不用带钥匙**（装上就能用），
/// 而且免钥匙只在四个条件同时成立时才发生 —— 少一个都得拦：
/// 本机直连、不是浏览器页面发的、没建过成员、没有还在生效的凭证。
/// 带了钥匙就只认钥匙：配错了要说破，不能悄悄当成本人放进去。
/// </summary>
public sealed class CredentialMiddlewareTests : IDisposable
{
    private const string OwnerToken = "owner-token-for-tests";

    private readonly GuanfuTestHost _host = new();
    private readonly ServiceProvider _services;

    public CredentialMiddlewareTests()
    {
        _services = new ServiceCollection()
            .AddSingleton<ICredentialService>(new CredentialService(_host.Db, _host.Clock))
            .AddSingleton(new MemberIdentityResolver(new HttpContextAccessor(), _host.Db))
            .AddSingleton(new HumanTokenAccessor(OwnerToken))
            .BuildServiceProvider();
    }

    public void Dispose()
    {
        _services.Dispose();
        _host.Dispose();
    }

    // ---- 单人形态：不带钥匙 ----

    [Fact]
    public async Task 单人形态_本机直连不带钥匙放行()
    {
        var result = await RunAsync(LocalRequest.Create());

        Assert.Equal(StatusCodes.Status200OK, result.Status);
        Assert.True(result.Reached);

        // 身份是「本机这个人」，全权 —— 与 owner 同一个形状
        Assert.NotNull(result.Identity);
        Assert.Equal("local", result.Identity!.Subject);
        Assert.True(result.Identity.IsAdmin);
        Assert.True(result.Identity.AllowsProject(Guid.NewGuid()));
    }

    [Fact]
    public async Task 单人形态_带了不对的钥匙照样拒()
    {
        // 配置里留着一把旧钥匙的 agent 不能悄悄当成本人放进去 ——
        // 那样审计里的「是谁」是假的，agent 也不知道自己的配置已经失效
        var context = LocalRequest.Create();
        context.Request.Headers[CredentialMiddleware.HeaderName] = "不对的钥匙";

        var result = await RunAsync(context);

        Assert.Equal(StatusCodes.Status401Unauthorized, result.Status);
        Assert.False(result.Reached);
    }

    [Fact]
    public async Task 单人形态_人工凭证也认()
    {
        var context = LocalRequest.Create();
        context.Request.Headers[HumanTokenPolicy.HeaderName] = OwnerToken;

        var result = await RunAsync(context);

        Assert.Equal(StatusCodes.Status200OK, result.Status);
        Assert.Equal("owner", result.Identity!.Subject);
    }

    [Fact]
    public async Task 发过凭证之后_不带钥匙要拒_带对钥匙放行()
    {
        // 试用过凭证就进了「发钥匙」的形态：之后不带钥匙的调用是漏配，不是单人形态
        var issued = await _services.GetRequiredService<ICredentialService>()
            .IssueAsync(CredentialKind.Agent, "agent-a");

        var bare = await RunAsync(LocalRequest.Create());
        Assert.Equal(StatusCodes.Status401Unauthorized, bare.Status);
        Assert.False(bare.Reached);

        var withKey = LocalRequest.Create();
        withKey.Request.Headers[CredentialMiddleware.HeaderName] = issued.Token;
        var keyed = await RunAsync(withKey);

        Assert.Equal(StatusCodes.Status200OK, keyed.Status);
        Assert.Equal("agent-a", keyed.Identity!.Subject);
        Assert.Equal(CredentialKind.Agent, keyed.Identity.Kind);
    }

    [Fact]
    public async Task 吊销之后回到单人形态()
    {
        var credentials = _services.GetRequiredService<ICredentialService>();
        var issued = await credentials.IssueAsync(CredentialKind.Agent, "agent-a");

        await credentials.RevokeAsync(issued.Id);

        var result = await RunAsync(LocalRequest.Create());

        // 否则试用过一次凭证的人永远回不到单人形态
        Assert.Equal(StatusCodes.Status200OK, result.Status);
        Assert.Equal("local", result.Identity!.Subject);
    }

    // ---- 四个条件里少一个就不放行 ----

    [Fact]
    public async Task 建过成员就不放行()
    {
        await new MemberService(_host.Db, _host.Clock).CreateAsync("zhangsan", "张三", "correct-horse");

        var result = await RunAsync(LocalRequest.Create());

        Assert.Equal(StatusCodes.Status401Unauthorized, result.Status);
        Assert.False(result.Reached);
    }

    [Fact]
    public async Task 不是本机直连不放行()
    {
        // 内网可达的部署：别的机器上的 agent 不能因为「没发过钥匙」就进来
        var context = LocalRequest.Create(remote: IPAddress.Parse("192.168.1.9"));

        var result = await RunAsync(context);

        Assert.Equal(StatusCodes.Status401Unauthorized, result.Status);
        Assert.False(result.Reached);
    }

    [Fact]
    public async Task 转发头伪装的本机不算()
    {
        // X-Forwarded-For 能把回环地址伪造出来：真实对端是内网地址（转发前记下的那个），
        // 带上 X-Forwarded-For: 127.0.0.1 之后「变成」了本机 —— 转发前后不一致，不算直连
        var context = LocalRequest.Create(remote: IPAddress.Parse("192.168.1.9"));
        context.Connection.RemoteIpAddress = IPAddress.Loopback;

        var result = await RunAsync(context, reRecordOriginal: false);

        Assert.Equal(StatusCodes.Status401Unauthorized, result.Status);
        Assert.False(result.Reached);
    }

    [Fact]
    public async Task 浏览器页面发来的不放行()
    {
        // 挡的是「打开一个网页，它替你去叫本机的 agent 干活」——
        // agent 客户端不带 Origin，浏览器页面带
        var context = LocalRequest.Create();
        context.Request.Headers.Origin = "http://evil.example";

        var result = await RunAsync(context);

        Assert.Equal(StatusCodes.Status401Unauthorized, result.Status);
        Assert.False(result.Reached);
    }

    // ---- 门只设在 MCP 端点上 ----

    [Fact]
    public async Task 别的端点不设这道门()
    {
        var context = LocalRequest.Create("/api/tasks", remote: IPAddress.Parse("192.168.1.9"));

        var result = await RunAsync(context);

        // REST 有自己的门（人工凭证 / 成员会话），不归这里管
        Assert.True(result.Reached);
        Assert.Null(result.Identity);
    }

    private async Task<(int Status, bool Reached, CredentialIdentity? Identity)> RunAsync(
        DefaultHttpContext context,
        bool reRecordOriginal = true)
    {
        context.RequestServices = _services;

        var reached = false;
        CredentialIdentity? identity = null;

        RequestDelegate terminal = ctx =>
        {
            reached = true;
            identity = ctx.Items.Values.OfType<CredentialIdentity>().FirstOrDefault();
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        };

        // 正常走完整的两道：先记「转发之前的对端地址」，再过门。
        // 模拟转发头的那条不重记 —— Create 里已经按真实对端记过了。
        RequestDelegate pipeline = reRecordOriginal
            ? new OriginalRemoteAddressMiddleware(new CredentialMiddleware(terminal).InvokeAsync).InvokeAsync
            : new CredentialMiddleware(terminal).InvokeAsync;

        await pipeline(context);

        return (context.Response.StatusCode, reached, identity);
    }
}
