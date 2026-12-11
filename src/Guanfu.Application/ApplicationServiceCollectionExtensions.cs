using Microsoft.Extensions.DependencyInjection;
using Guanfu.Application.Services;

namespace Guanfu.Application;

public static class ApplicationServiceCollectionExtensions
{
    public static IServiceCollection AddGuanfuApplication(this IServiceCollection services)
    {
        services.AddSingleton<IClock, SystemClock>();

        services.AddScoped<IProjectService, ProjectService>();
        services.AddScoped<ITaskService, TaskService>();
        services.AddScoped<IDocumentService, DocumentService>();
        services.AddScoped<IApprovalService, ApprovalService>();
        services.AddScoped<IApprovalGate, ApprovalGate>();
        // 会话级写授权：人批准时勾一下，同一会话内的同类写就免逐条审批。
        // 授权只能由人签产生 —— agent 没有任何口子能给自己发授权。
        services.AddScoped<ISessionWriteGrantService, SessionWriteGrantService>();
        services.AddScoped<IToolAuditService, ToolAuditService>();
        services.AddScoped<IDbConnectionService, DbConnectionService>();
        services.AddScoped<IMilestoneService, MilestoneService>();
        services.AddScoped<IMetricsService, MetricsService>();

        services.AddScoped<ReviewService>();
        services.AddScoped<IReviewService>(sp => sp.GetRequiredService<ReviewService>());
        services.AddScoped<ProjectPluginService>();

        // 项目记忆：agent 只能提议，状态由人裁决；上下文包 / 交接包 / 工作包都带它的小份索引
        services.AddScoped<MemoryService>();
        services.AddScoped<MemorySourceService>();
        services.AddScoped<MemoryPackageService>();
        // 评审服务同时是门禁的实现 —— 注册同一个实例，别造两份
        services.AddScoped<IReviewGate>(sp => sp.GetRequiredService<IReviewService>());
        services.AddScoped<ITaskDependencyService, TaskDependencyService>();
        // 任务的旧编号别名：迁移 / 重排之后旧号仍能查到任务
        services.AddScoped<ITaskKeyAliasService, TaskKeyAliasService>();
        services.AddScoped<IExportService, ExportService>();

        // agent 会话：把「agent 这次干活」跟「项目 / 任务」接上。
        services.AddScoped<IAgentSessionService, AgentSessionService>();

        // 作用域解析：一次工具调用算在谁头上。宿主（HTTP 层）提供当前会话，
        // 这里只管解析规则。
        services.AddScoped<IProjectScopeResolver, ProjectScopeResolver>();

        // 数据库调用记录：把 SQL 原文、目标库、目标表摊成列，查得动。
        services.AddScoped<IDbCallService, DbCallService>();

        // 首页总览：现在什么在动、等我批什么、最近产出了什么、最近碰了什么库。
        services.AddScoped<IOverviewService, OverviewService>();
        services.AddScoped<TaskRecapService>();

        // 项目级规约：人填、agent 读
        services.AddScoped<IProjectSpecService, ProjectSpecService>();

        // 调度视图：现在什么能干、什么卡着、谁在干
        services.AddScoped<IDispatchService, DispatchService>();

        // 用量与开销：观复自己数得出来的（工具调用次数）+ agent 自报的（token / 费用）
        services.AddScoped<ITaskUsageService, TaskUsageService>();

        // 交接包：把散在各处的事实打成一份，接手的人一次拿全
        services.AddScoped<IHandoffService, HandoffService>();

        // agent 的工作包：「我现在该干什么」一次给全
        services.AddScoped<IMyWorkService, MyWorkService>();

        // 凭证：团队部署时「谁在操作」必须是真的 —— 签发时绑身份与可见范围
        services.AddScoped<ICredentialService, CredentialService>();

        // 成员：一个人用的时候是空表，团队用的时候「谁在操作」靠它
        services.AddScoped<IMemberService, MemberService>();

        // 产物：人能改 AI 写出来的东西，改完留版本。
        services.AddScoped<IArtifactService, ArtifactService>();

        // 交付打包：把迭代版本要发出去的东西打成一个 zip + 一份清单。
        // 存储实现（写盘）由宿主提供 —— 应用层不碰文件系统布局。
        services.AddScoped<IDeliveryPackageService, DeliveryPackageService>();

        // 通知：单例 HttpClient（HttpClient 复用是对的，每次 new 才会耗尽端口）
        // 超时压短，通知失败不能拖住审批请求。
        services.AddSingleton<INotifier>(_ => new WebhookNotifier(new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(10)
        }));

        return services;
    }
}
