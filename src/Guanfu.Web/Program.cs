using System.Net;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using Guanfu.Application;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Infrastructure;
using Guanfu.Mcp;
using Guanfu.Web;
using Guanfu.Web.Api;
using Guanfu.Web.Components;
using IpNetwork = Microsoft.AspNetCore.HttpOverrides.IPNetwork;

// 控制台一律按 UTF-8 输出：Git Bash、旧版 Windows 控制台默认按本地代码页（中文 Windows 是 GBK）解码，
// 启动横幅里的中文和人工凭证那行会变成乱码 —— 凭证乱码等于拿不到钥匙。
// 句柄不可用（服务化、没有控制台）时保持默认，不因为这个把服务搞挂。
try
{
    Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    if (!Console.IsInputRedirected)
    {
        Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    }
}
catch (Exception)
{
    // 保持默认编码。
}

if (args is [PluginProcessHost.Switch, .. var command])
{
    Environment.ExitCode = PluginProcessHost.Run(command);
    return;
}

// ContentRoot 默认按**启动时的工作目录**解析 —— 从别的目录起发布包（双击、脚本里先 cd 到别处、
// systemd 的 WorkingDirectory）时 wwwroot 就找不到了，页面样式 404、界面一片素颜。
// 发布包里 wwwroot 就在可执行文件旁边，所以那种形态下改认 AppContext.BaseDirectory。
// 开发时（dotnet run / dotnet Web.dll）输出目录里没有 wwwroot，保持默认行为不动 ——
// 静态资源在开发环境走 static web assets 清单，与 ContentRoot 无关。
//
// 人显式给了 ContentRoot（命令行 --contentRoot，或环境变量 ASPNETCORE_CONTENTROOT / DOTNET_CONTENTROOT）
// 就按人给的来：选项里的 ContentRootPath 会盖过命令行与环境变量，这里不先让开的话，
// 显式给的那个目录会被悄悄换成可执行文件旁边。
var contentRootGiven =
    !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_CONTENTROOT"))
    || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOTNET_CONTENTROOT"))
    || args.Any(arg => arg.Split('=', ':')[0].TrimStart('-', '/')
        .Equals("contentRoot", StringComparison.OrdinalIgnoreCase));
var contentRoot = !contentRootGiven && Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot"))
    ? AppContext.BaseDirectory
    : null;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = contentRoot
});

// 没人指定监听地址（--urls / ASPNETCORE_URLS / Kestrel:Endpoints 都没配）时默认只听本机：
// 观复是给人装在自己电脑上用的，双击 guanfu-server 就该在文档写的那个地址上起来。
// 以前这里没有默认值 —— 直接跑发布包会落到 Kestrel 的 5000 端口，
// 文档里却处处写着 5177。显式配了就按配的来（内网反代、systemd 模板走那条路）。
if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]) &&
    !builder.Configuration.GetSection("Kestrel").GetChildren().Any())
{
    builder.WebHost.UseUrls(LocalDefaults.BaseUrl);
}

// 限流参数：宽松但存在。300 次/分钟/IP —— agent 的正常用量远低于这个数，
// 但足够挡住「脚本无限打审批裁决接口」这种噪声。
const int ApiPermitPerMinute = 300;
const int ApiRateWindowMinutes = 1;

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// 静态资源版本号：开发环境每次启动都换，保证浏览器不会拿着上次的 CSS；
// 生产环境跟随构建版本，重启时仍复用缓存，升级后会重新加载静态资源。
builder.Services.AddSingleton(new StaticAssetsVersion(
    builder.Environment.IsDevelopment()
        ? DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss")
        : typeof(Program).Module.ModuleVersionId.ToString("N")));

// 会话绑定要读 HTTP 头（X-Guanfu-Session / X-Guanfu-Repo），
// 才知道这次 MCP 调用是哪个 agent、哪个仓库发出来的。
builder.Services.AddHttpContextAccessor();

// 成员登录：账号 + 密码 → 签名 Cookie。
//
// **人工凭证没有作废** —— 它是 owner 的万能钥匙，也是「本机引导 / 紧急恢复」用的：
// 第一个管理员账号就是拿它建出来的。
// 团队里每个人走自己的账号，Cookie 里装的是成员身份与角色 —— 事后查得到是谁点的。
builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = MemberAuth.CookieName;
        options.Cookie.HttpOnly = true;
        // 同站才带 —— 跨站的请求不该自动带上「已经登录」的凭据。
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.ExpireTimeSpan = MemberAuth.SessionLifetime;
        options.SlidingExpiration = true;
        options.LoginPath = "/login";
    });

builder.Services.AddAuthorization();

// 让界面能拿到「现在是谁在操作」。
builder.Services.AddCascadingAuthenticationState();

// 当前身份：REST 从认证结果读，Blazor 电路由布局回填。
// 身份是**环境值**（AsyncLocal）：Blazor 页面开新 scope 时身份也得跟过去，
// 否则界面上的读会绕过可见性过滤。单例 + AsyncLocal 才有这个性质。
builder.Services.AddSingleton<CurrentMemberScope>();
builder.Services.AddSingleton<ICurrentMemberScope>(sp => sp.GetRequiredService<CurrentMemberScope>());
builder.Services.AddScoped<MemberIdentityResolver>();
// 页面改了侧栏上的东西（比如刚建了项目）时喊一声，侧栏立刻刷新 —— 不等它的 30 秒定时器
builder.Services.AddSingleton<SidebarRefresh>();
// 「飘一下就走」的提示（点了按钮之后的结果）：全站同一时刻只出一条，画在布局里。
// 电路级 —— 提示只该出现在点按钮的那个浏览器标签页里
builder.Services.AddScoped<ToastService>();
// 按本地路径收文件（doc_upload 的 localPaths / guanfu_add_artifact 的 localPath）：
// 只认从本机直接发出来的调用。
builder.Services.AddSingleton<ILocalFileAccess, LocalFileAccess>();
builder.Services.AddScoped<CircuitHandler, MemberCircuitHandler>();

// 枚举一律输出成字符串（"DocsReady" 而不是 1），
// agent 读到的字段才有意义
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
});

// 观复三层：基础设施（数据）→ 应用（用例）→ MCP 工具
builder.Services.AddGuanfuInfrastructure(builder.Configuration);
builder.Services.AddSingleton<IPluginProcess>(_ => new LocalPluginProcess(
    Environment.ProcessPath!, typeof(Program).Assembly.Location));
builder.Services.AddSingleton(provider => new PluginAuthorization(
    provider.GetRequiredService<HumanTokenAccessor>().Token));
// 原生记忆的来源：读文件由宿主实现（只读、不跟软链、核路径边界），
// 授权签名用人工凭证当密钥 —— 换机或重置凭证后签名对不上，来源要重新确认。
builder.Services.AddSingleton<IMemorySourceFiles, LocalMemorySourceFiles>();
builder.Services.AddSingleton(provider => new MemorySourceAuthorization(
    provider.GetRequiredService<HumanTokenAccessor>().Token));
builder.Services.AddGuanfuApplication();
builder.Services.AddGuanfuMcp();
builder.Services.AddScoped<GuanfuInitializer>();

// 定时备份 SQLite 库。放在 Web 层是因为 BackgroundService 属于 Hosting ——
// 应用层刻意不依赖 Hosting（它只该有业务用例）。
builder.Services.AddHostedService<DatabaseBackupService>();
// 定时检查原生记忆来源（人开了「定时检查」的那些）。同样是 Hosting 的事，放 Web 层。
builder.Services.AddHostedService<MemoryMaintenanceJob>();

// 定时把审计链头归档到观复的数据目录之外。没配路径就什么都不做。
builder.Services.AddHostedService<AuditChainArchiveJob>();
builder.Services.AddHostedService<DocumentIndexJob>();

// 人工凭证：token 落在 数据目录/.human-token（0600），重启不变。
// 用工厂延迟到第一次解析时才读 —— 那时 IOptions<GuanfuOptions> 已经有值了，
// 免得在这里另造一套 数据目录 的路径规则。
builder.Services.AddSingleton(provider =>
{
    var options = provider.GetRequiredService<IOptions<GuanfuOptions>>().Value;
    return new HumanTokenAccessor(new HumanTokenStore(options.HomeDirectory).LoadOrCreate());
});

// 转发头：只信回环上的代理。内网直连时对端不是回环，X-Forwarded-* 一律不认 ——
// 否则谁都能伪造 X-Forwarded-For 把自己的 IP 洗成 127.0.0.1。
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownNetworks.Clear();
    options.KnownNetworks.Add(new IpNetwork(IPAddress.Loopback, 8));
    options.KnownNetworks.Add(new IpNetwork(IPAddress.IPv6Loopback, 128));
    options.KnownProxies.Clear();
});

// 限流：只压 /api/*。UI 页面、MCP 端点、健康检查都不限 ——
// agent 高频调 MCP 是正常用法，限死了整套工具就废了。
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        var response = context.HttpContext.Response;
        response.StatusCode = StatusCodes.Status429TooManyRequests;
        response.ContentType = "application/json; charset=utf-8";

        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
        }

        await response.WriteAsync(
            "{\"ok\":false,\"error\":\"请求过于频繁，请稍后再试。\"}",
            cancellationToken);
    };

    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        if (!context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            return RateLimitPartition.GetNoLimiter("no-limit");
        }

        var key = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = ApiPermitPerMinute,
            Window = TimeSpan.FromMinutes(ApiRateWindowMinutes),
            QueueLimit = 0,
            AutoReplenishment = true
        });
    });
});

// 进程启动时刻。重启对账要用它找出「上次崩在执行中间」的审批 ——
// 那些写操作可能已经生效了，状态却停在 Executing。
var processStartedAt = DateTimeOffset.UtcNow;

var app = builder.Build();

// 先记下转发之前的真实对端地址：人工 token 的「本机引导」靠它判断请求是不是
// 真的从本机发出来的（X-Forwarded-For 能把回环地址伪造出来）。
app.UseMiddleware<OriginalRemoteAddressMiddleware>();

// 转发头必须排在最前面：后面所有的 RemoteIpAddress / IsHttps 都得是真的
app.UseForwardedHeaders();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();

    // HTTPS 重定向：只有真绑了 HTTPS 端口时才挂。
    // 没绑的话每次请求都会打一条 "Failed to determine the https port" 警告，
    // 而重定向本身也无处可去 —— 那种部署（0.0.0.0 + 反代终结 TLS）
    // 靠 X-Forwarded-Proto 把协议还原成 https 就够了。
    app.UseWhen(HasHttpsAddress, branch => branch.UseHttpsRedirection());
}

// 跨站 / DNS rebinding 防护：/api 写方法的 Origin 必须与 Host 同源；
// Host 头必须在允许清单里（默认回环，Guanfu:AllowedHosts 可覆盖）。
// MCP 客户端 / 脚本不带 Origin 头，用 localhost 连接不受影响。
app.UseMiddleware<OriginHostGuardMiddleware>(OriginHostAllowedHosts.Read(builder.Configuration));

app.UseRateLimiter();

// 开发时静态文件别缓存：改完 CSS / JS 刷新就该看到新的。
// 默认中间件会带 Last-Modified，浏览器拿到 304 就继续用本地副本 ——
// 人会以为「改了没生效」，其实拿的是旧文件。
// 生产环境保持默认缓存（那里缓存是对的）。
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        if (app.Environment.IsDevelopment())
        {
            ctx.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
            ctx.Context.Response.Headers.Pragma = "no-cache";
            ctx.Context.Response.Headers.Expires = "0";
        }
    }
});

app.UseAuthentication();
// 成员身份和角色以库中当前值为准。团队模式在进入业务入口前核验身份。
app.UseMiddleware<MemberScopeMiddleware>();
app.UseAuthorization();
app.UseAntiforgery();

// 未知路径要重新执行到 /not-found-handler，让 Blazor 渲染中文 404。
// 直接访问未知 URL 会得到一个空 body（.NET 8 Blazor Web App 的默认行为）。
// /api 与 /mcp 下的 404 不重执行 —— API 缺失路径应该回 404，不是 HTML 页面。
app.UseWhen(
    context => !context.Request.Path.StartsWithSegments("/api")
                && !context.Request.Path.StartsWithSegments("/mcp")
                && !context.Request.Path.StartsWithSegments("/delivery")
                && !context.Request.Path.StartsWithSegments("/login")
                && !context.Request.Path.StartsWithSegments("/health")
                && !context.Request.Path.StartsWithSegments("/_framework"),
    branch => branch.UseStatusCodePagesWithReExecute("/not-found-handler"));

// 人工凭证门禁：敏感端点（裁决审批 / 改项目配置 / 启动 agent /
// 工作区搬迁 / 数据库连接）在团队登录门禁之上另行核验人工权限。
app.UseMiddleware<HumanTokenMiddleware>();

// MCP 端点校验访问凭证，团队为 agent 签发带项目范围的凭证。
app.UseMiddleware<CredentialMiddleware>();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

// REST API：给 CI / webhook / 脚本
app.MapGuanfuApi();

// 成员的登录与成员管理
app.MapMemberApi();

// MCP 端点：给外部 agent（Streamable HTTP）
app.MapMcp("/mcp");

// 健康检查：不泄露任何敏感信息
app.MapGet("/health", () => Results.Ok(new { ok = true, status = "ok" }));

// 初始化数据库（建表 + 默认工作区）
using (var scope = app.Services.CreateScope())
{
    await scope.ServiceProvider.GetRequiredService<GuanfuInitializer>()
        .InitializeAsync(processStartedAt);
}

// 两件事要等库起来才能问：是不是单人形态（没建过成员、没有还在生效的凭证），
// 是不是第一次用（一个项目都没有）—— 横幅怎么说、浏览器开哪一页，都看它们。
bool solo;
bool firstRun;
using (var scope = app.Services.CreateScope())
{
    solo = !await scope.ServiceProvider.GetRequiredService<MemberIdentityResolver>().HasMembersAsync()
        && !await scope.ServiceProvider.GetRequiredService<ICredentialService>().HasLiveAsync();

    firstRun = (await scope.ServiceProvider.GetRequiredService<IProjectService>().ListAsync()).Count == 0;
}

// 启动后自动打开界面：装完双击 guanfu-server 就该看到界面，不用再学「去哪访问」。
// 三种情况不开：带了 --no-open；没有桌面（SSH / 容器 / systemd）；
// 监听地址里没有本机能打开的（内网部署，人的浏览器不在那台机器上）。
var openBrowser = !args.Contains("--no-open") && HasDesktop();

// 启动横幅：人工凭证必须让人看得见 —— 敏感操作（打包 / 导出 / 审批 / 启动 agent …）
// 要你点头时，界面会请你粘贴它，它不能只躺在文件里。
// 监听地址从 IServer.Addresses 取（绑定之后的真实地址），不硬编码。
var humanTokens = app.Services.GetRequiredService<HumanTokenAccessor>();

app.Lifetime.ApplicationStarted.Register(() =>
{
    var server = app.Services.GetRequiredService<IServer>();
    var lines = new List<string>
    {
        string.Empty,
        "===================== 观复已启动 ====================="
    };

    // 绑定之后的真实监听地址（不是配置里写的），从 IServer 的地址特性取
    var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses?.ToArray()
        ?? Array.Empty<string>();
    if (addresses.Length == 0)
    {
        lines.Add("  监听地址：（未报告）");
    }

    foreach (var address in addresses)
    {
        lines.Add(solo
            ? $"  界面：{address}    （本机单人用，不用登录）"
            : $"  监听地址：{address}");

        if (!IsLoopbackAddress(address))
        {
            lines.Add($"  ⚠ 监听地址不是本机（{address}）—— 内网可达。");
            lines.Add("    敏感端点（审批裁决 / 改项目配置 / 启动 agent / 工作区搬迁 / 数据库连接）");
            lines.Add("    需要人工 token 才能调用。");
            app.Logger.LogWarning(
                "观复监听在非本机地址 {Address}，内网可达；敏感端点需要人工 token 保护。",
                address);
        }
    }

    if (solo)
    {
        lines.Add("  接 agent：界面里的「接入 agent」页，复制配置贴进客户端");
    }

    lines.Add(solo
        ? $"  人工凭证：{humanTokens.Token}    （打包 / 导出这类操作要你点头时，粘贴它）"
        : $"  人工 token：{humanTokens.Token}");
    lines.Add($"    请求头：{HumanTokenPolicy.HeaderName}: {humanTokens.Token}");
    lines.Add($"    或 Cookie：{HumanTokenPolicy.CookieName}={humanTokens.Token}");
    lines.Add("======================================================");
    lines.Add(string.Empty);

    Console.WriteLine(string.Join(Environment.NewLine, lines));

    // 本机回环地址里挑一个（绑在所有网卡上时换成 127.0.0.1）；第一次用落到上手清单
    var page = addresses.Select(LocalPageBase).FirstOrDefault(p => p is not null);

    if (openBrowser && page is { } local)
    {
        var target = firstRun ? local + "/start" : local + "/";
        Console.WriteLine($"正在打开界面：{target}（没弹出来就手动访问）");
        Console.WriteLine();
        OpenBrowser(target);
    }
});

app.Run();

// 服务器上真的绑了 HTTPS 地址才做 HTTP→HTTPS 重定向
static bool HasHttpsAddress(HttpContext context)
{
    var addresses = context.Features.Get<IServerAddressesFeature>()?.Addresses;
    if (addresses is null)
    {
        return false;
    }

    foreach (var address in addresses)
    {
        if (address.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
    }

    return false;
}

// 监听地址是不是只在本机可达
static bool IsLoopbackAddress(string address)
{
    if (!Uri.TryCreate(address, UriKind.Absolute, out var uri))
    {
        return false;
    }

    if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
    {
        return true;
    }

    // IPv6 的 Host 带方括号：[::1] → ::1
    var host = uri.Host.Trim('[', ']');
    return IPAddress.TryParse(host, out var ip) && HumanTokenPolicy.IsLoopback(ip);
}

// 有没有桌面可开浏览器。Linux 上看 DISPLAY / WAYLAND_DISPLAY ——
// SSH、容器、systemd 里都没有；Windows 与 macOS 的交互会话默认有（真开不出来时下面自己兜住）。
static bool HasDesktop() =>
    !OperatingSystem.IsLinux()
    || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))
    || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

// 监听地址 → 浏览器打得开的本机地址。绑在所有网卡上（0.0.0.0 / [::]）时换成 127.0.0.1；
// 明确绑在某个内网地址上的不算 —— 人的浏览器不一定在那台机器上。
static string? LocalPageBase(string address)
{
    if (IsLoopbackAddress(address))
    {
        return address.TrimEnd('/');
    }

    if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Port <= 0)
    {
        return null;
    }

    return uri.Host is "0.0.0.0" or "[::]" or "+"
        ? $"{uri.Scheme}://127.0.0.1:{uri.Port}"
        : null;
}

// 用系统默认浏览器打开。开不出来不算启动失败 —— 地址已经打在横幅里了。
static void OpenBrowser(string url)
{
    try
    {
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
    }
    catch (Exception)
    {
        // 没有默认浏览器 / 会话不让开：人照着横幅里的地址自己打开
    }
}

/// <summary>供集成测试引用的入口标记。</summary>
public partial class Program;
