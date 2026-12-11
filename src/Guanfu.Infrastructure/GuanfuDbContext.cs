using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Guanfu.Application;
using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Infrastructure;

public sealed class GuanfuDbContext(DbContextOptions<GuanfuDbContext> options) : DbContext(options), IAppDbContext
{
    public Task<IDbContextTransaction> BeginWriteTransactionAsync(CancellationToken cancellationToken = default) =>
        Database.BeginTransactionAsync(cancellationToken);

    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<ProjectPlugin> ProjectPlugins => Set<ProjectPlugin>();
    public DbSet<TaskItem> Tasks => Set<TaskItem>();
    public DbSet<StatusEvent> StatusEvents => Set<StatusEvent>();
    public DbSet<Document> Documents => Set<Document>();
    public DbSet<DocumentParse> DocumentParses => Set<DocumentParse>();
    public DbSet<Plan> Plans => Set<Plan>();
    public DbSet<Artifact> Artifacts => Set<Artifact>();
    public DbSet<Milestone> Milestones => Set<Milestone>();
    public DbSet<TestRun> TestRuns => Set<TestRun>();
    public DbSet<Approval> Approvals => Set<Approval>();
    public DbSet<SessionWriteGrant> SessionWriteGrants => Set<SessionWriteGrant>();
    public DbSet<ToolCallAudit> ToolCallAudits => Set<ToolCallAudit>();
    public DbSet<DbConnectionConfig> DbConnections => Set<DbConnectionConfig>();
    public DbSet<DbTableRule> DbTableRules => Set<DbTableRule>();
    public DbSet<McpToolSetting> McpToolSettings => Set<McpToolSetting>();
    public DbSet<ReviewRound> ReviewRounds => Set<ReviewRound>();
    public DbSet<ReviewItem> ReviewItems => Set<ReviewItem>();
    public DbSet<TaskDependency> TaskDependencies => Set<TaskDependency>();
    public DbSet<SchemaVersion> SchemaVersions => Set<SchemaVersion>();
    public DbSet<AgentSession> AgentSessions => Set<AgentSession>();
    public DbSet<DbCallRecord> DbCallRecords => Set<DbCallRecord>();
    public DbSet<ProjectSpec> ProjectSpecs => Set<ProjectSpec>();
    public DbSet<MilestoneSpec> MilestoneSpecs => Set<MilestoneSpec>();
    public DbSet<WorkspaceSpec> WorkspaceSpecs => Set<WorkspaceSpec>();

    public DbSet<AccessCredential> AccessCredentials => Set<AccessCredential>();
    public DbSet<SpecVerdict> SpecVerdicts => Set<SpecVerdict>();
    public DbSet<ArtifactRevision> ArtifactRevisions => Set<ArtifactRevision>();
    public DbSet<DeliveryPackage> DeliveryPackages => Set<DeliveryPackage>();
    public DbSet<Member> Members => Set<Member>();
    public DbSet<TaskKeyAlias> TaskKeyAliases => Set<TaskKeyAlias>();
    public DbSet<MemoryEntry> MemoryEntries => Set<MemoryEntry>();
    public DbSet<MemoryVersion> MemoryVersions => Set<MemoryVersion>();
    public DbSet<MemoryCandidate> MemoryCandidates => Set<MemoryCandidate>();
    public DbSet<MemorySource> MemorySources => Set<MemorySource>();
    public DbSet<MemorySourceFile> MemorySourceFiles => Set<MemorySourceFile>();
    public DbSet<MemorySourceLink> MemorySourceLinks => Set<MemorySourceLink>();
    public DbSet<MemoryReadRecord> MemoryReadRecords => Set<MemoryReadRecord>();
    public DbSet<MemoryReference> MemoryReferences => Set<MemoryReference>();
    public DbSet<MemoryImportBatch> MemoryImportBatches => Set<MemoryImportBatch>();
    public DbSet<MemoryImportMap> MemoryImportMaps => Set<MemoryImportMap>();

    /// <inheritdoc />
    public void ClearTracking() => ChangeTracker.Clear();

    /// <summary>
    /// 保存前把编号的归一化列补上。
    ///
    /// 这一列是「同一个项目里不能有两个归一化后相同的编号」的唯一索引的载体，
    /// 补不上就等于那条索引形同虚设。
    /// 在这里统一补，而不是指望每条写入路径都记得填 ——
    /// 少填一处就是一条能悄悄插进来的重号。
    /// </summary>
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        FillKeyNormalized();
        AddEventPositions();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        FillKeyNormalized();
        AddEventPositions();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void AddEventPositions()
    {
        foreach (var entry in ChangeTracker.Entries<StatusEvent>().Where(entry => entry.State == EntityState.Added).ToList())
        {
            if (entry.Entity.Position is null)
            {
                var position = new StatusEventPosition { StatusEventId = entry.Entity.Id };
                entry.Entity.Position = position;
                Add(position);
            }
        }
    }

    private void FillKeyNormalized()
    {
        foreach (var entry in ChangeTracker.Entries<TaskItem>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified)
            {
                entry.Entity.KeyNormalized = entry.Entity.Key is null
                    ? null
                    : TaskKeys.Normalize(entry.Entity.Key);
            }
        }

        // 旧编号别名同一套口径：唯一索引按归一化形式比，
        // 少填一处就等于「req-001」和「REQ-001」能同时登记成两条别名。
        foreach (var entry in ChangeTracker.Entries<TaskKeyAlias>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified)
            {
                entry.Entity.AliasNormalized = string.IsNullOrEmpty(entry.Entity.AliasKey)
                    ? null
                    : TaskKeys.Normalize(entry.Entity.AliasKey);
            }
        }
    }

    /// <summary>
    /// 全局约定：DateTimeOffset 一律以 UTC DateTime 落库。
    /// SQLite 不能对 DateTimeOffset 列排序，不转换的话所有按时间排序的查询都会炸。
    /// </summary>
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<DateTimeOffset>()
            .HaveConversion<UtcDateTimeOffsetConverter>();

        configurationBuilder.Properties<DateTimeOffset?>()
            .HaveConversion<NullableUtcDateTimeOffsetConverter>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ProjectPlugin>(e =>
        {
            e.ToTable("project_plugins");
            e.HasKey(x => new { x.ProjectId, x.PluginId });
            e.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Workspace>(e =>
        {
            e.ToTable("workspaces");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
        });

        modelBuilder.Entity<Project>(e =>
        {
            e.ToTable("projects");
            e.HasKey(x => x.Id);

            // 列名沿用改名前的 —— 改名不该让老库多出一列、数据留在旧列里
            e.Property(x => x.ManagedByGuanfu).HasColumnName("ManagedByWorkbench");
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Description).HasMaxLength(4000);
            e.Property(x => x.RepoPath).HasMaxLength(1000);
            e.Property(x => x.RepoRoot).HasMaxLength(1000);
            e.Property(x => x.RepoRemote).HasMaxLength(500);
            e.Property(x => x.DefaultBranch).HasMaxLength(200);

            // 仓库绑定键。索引是为了反查「这个目录归哪个项目」时不用全表扫 ——
            // agent 每次开工都要查一次。
            e.HasIndex(x => x.RepoRoot);

            e.HasOne(x => x.Workspace)
                .WithMany(w => w.Projects)
                .HasForeignKey(x => x.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasMany(x => x.Tasks)
                .WithOne(t => t.Project!)
                .HasForeignKey(t => t.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TaskItem>(e =>
        {
            e.ToTable("tasks");
            e.HasKey(x => x.Id);
            e.Property(x => x.Title).HasMaxLength(500).IsRequired();
            e.Property(x => x.Description).HasMaxLength(8000);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.ClaimedByAgentId).HasMaxLength(200);
            e.Property(x => x.Assignee).HasMaxLength(200);
            e.Property(x => x.Priority).HasConversion<string>().HasMaxLength(32);

            e.Property(x => x.Key).HasMaxLength(50);
            e.Property(x => x.KeyNormalized).HasMaxLength(50);
            e.Property(x => x.IsArchived).HasDefaultValue(false);

            e.HasIndex(t => t.ProjectId);
            e.HasIndex(t => t.Status);
            e.HasIndex(t => t.AssigneeMemberId);
            e.HasIndex(t => t.ParentTaskId);
            e.HasIndex(t => t.MilestoneId);
            e.HasIndex(t => t.Assignee);

            // 编号在项目内唯一。这条索引是编号并发分配的兜底 ——
            // 内存里的 check-then-act 挡不住两个并发请求算出同一个号。
            // Key 可空，SQLite 的唯一索引不约束多个 NULL，老数据不受影响。
            e.HasIndex(t => new { t.ProjectId, t.Key }).IsUnique();

            // 负责人是成员：可见性按它算（普通成员只看自己的活）。
            // 成员被删了，任务不能跟着删 —— 置空即可（回到「未分派」）。
            e.HasOne(x => x.AssigneeMember)
                .WithMany()
                .HasForeignKey(x => x.AssigneeMemberId)
                .OnDelete(DeleteBehavior.SetNull);

            // 归一化编号的唯一索引：把「req-001」和「REQ-001」也当成同一个号。
            // 上一条索引按原字符串比，拦不住大小写不同的重号；
            // 这一条按业务口径比，重号在数据库这一层就被挡住。
            // KeyNormalized 可空 → 唯一索引不约束多个 NULL，老数据补列后不受影响。
            e.HasIndex(t => new { t.ProjectId, t.KeyNormalized }).IsUnique();
        });

        modelBuilder.Entity<StatusEvent>(e =>
        {
            e.ToTable("status_events");
            e.HasKey(x => x.Id);
            e.Property(x => x.Source).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.Actor).HasMaxLength(200);
            e.Property(x => x.Note).HasMaxLength(4000);
            e.Property(x => x.EventType).HasMaxLength(100);
            e.Property(x => x.Payload).HasMaxLength(16000);

            e.HasOne(x => x.Task)
                .WithMany(t => t.StatusEvents)
                .HasForeignKey(x => x.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(x => new { x.TaskId, x.CreatedAt });

            // 「最近发生的事」是按时间倒序取前几十条：复合索引以 TaskId 打头，
            // 带不上这个排序，账本越长首页刷一次就越慢。
            e.HasIndex(x => x.CreatedAt);
        });

        modelBuilder.Entity<StatusEventPosition>(e =>
        {
            e.ToTable("status_event_positions");
            e.HasKey(position => position.Sequence);
            e.Property(position => position.Sequence).ValueGeneratedOnAdd();
            e.HasOne<StatusEvent>().WithOne(evt => evt.Position)
                .HasForeignKey<StatusEventPosition>(position => position.StatusEventId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Document>(e =>
        {
            e.ToTable("documents");
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.SearchIndexVersion, x.UploadedAt });
            e.Property(x => x.FileName).HasMaxLength(500).IsRequired();
            e.Property(x => x.StoredPath).HasMaxLength(1000).IsRequired();
            e.Property(x => x.ContentType).HasMaxLength(200);
            e.Property(x => x.Format).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.Kind).HasMaxLength(50);
            e.Property(x => x.ParseError).HasMaxLength(2000);

            // 挂在谁身上，三选一（任务 / 迭代版本 / 项目），恰好一条外键有值。
            // 三条的两侧导航都写全：少写一侧，EF 会按约定另造一条带影子外键的关系
            // （规约表上出过这个，见 SpecRelationshipTests）。
            e.HasOne(x => x.Task)
                .WithMany(t => t.Documents)
                .HasForeignKey(x => x.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.Milestone)
                .WithMany(m => m.Documents)
                .HasForeignKey(x => x.MilestoneId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.Project)
                .WithMany(p => p.Documents)
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DocumentParse>(e =>
        {
            e.ToTable("document_parses");
            e.HasKey(x => x.Id);
            e.Property(x => x.Format).HasConversion<string>().HasMaxLength(32);

            e.HasOne(x => x.Document)
                .WithMany()
                .HasForeignKey(x => x.DocumentId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(x => x.DocumentId);
        });

        modelBuilder.Entity<Plan>(e =>
        {
            e.ToTable("plans");
            e.HasKey(x => x.Id);
            e.Property(x => x.Background).HasMaxLength(16000);
            e.Property(x => x.Understanding).HasMaxLength(16000);
            e.Property(x => x.Breakdown).HasMaxLength(16000);
            e.Property(x => x.AcceptanceCriteria).HasMaxLength(16000);
            e.Property(x => x.Risks).HasMaxLength(16000);
            e.Property(x => x.Author).HasMaxLength(200);

            e.HasOne(x => x.Task)
                .WithMany(t => t.Plans)
                .HasForeignKey(x => x.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            // 同一任务的计划版本号唯一 —— 版本重试（并发保存）会算出同一个 Version，
            // 这条索引是兜底。老库已有重复数据时 SchemaUpgrader 会跳过并记警告。
            e.HasIndex(x => new { x.TaskId, x.Version }).IsUnique();
        });

        modelBuilder.Entity<Artifact>(e =>
        {
            e.ToTable("artifacts");
            e.HasKey(x => x.Id);
            e.Property(x => x.Type).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.Title).HasMaxLength(500).IsRequired();
            e.Property(x => x.Content).HasMaxLength(32000);
            e.Property(x => x.ExternalPath).HasMaxLength(1000);
            e.Property(x => x.CommitSha).HasMaxLength(64);
            e.Property(x => x.Author).HasMaxLength(200);
            e.Property(x => x.EditedBy).HasMaxLength(200);

            e.HasOne(x => x.Task)
                .WithMany(t => t.Artifacts)
                .HasForeignKey(x => x.TaskId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // 产物的版本历史：改了也不许抹掉原来那版。
        modelBuilder.Entity<ArtifactRevision>(e =>
        {
            e.ToTable("artifact_revisions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Title).HasMaxLength(500);
            e.Property(x => x.Content).HasMaxLength(32000);
            e.Property(x => x.Editor).HasMaxLength(200);
            e.Property(x => x.Note).HasMaxLength(1000);

            e.HasOne(x => x.Artifact)
                .WithMany()
                .HasForeignKey(x => x.ArtifactId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(x => new { x.ArtifactId, x.Version });
        });

        // 交付包：一次打包的记录（包 + 清单）。
        modelBuilder.Entity<DeliveryPackage>(e =>
        {
            e.ToTable("delivery_packages");
            e.HasKey(x => x.Id);
            e.Property(x => x.FileName).HasMaxLength(500).IsRequired();
            e.Property(x => x.StoredPath).HasMaxLength(1000).IsRequired();
            e.Property(x => x.Items).HasMaxLength(32000);
            e.Property(x => x.Manifest).HasMaxLength(32000);
            e.Property(x => x.CreatedBy).HasMaxLength(200);

            e.HasIndex(x => new { x.MilestoneId, x.CreatedAt });
        });

        // 团队成员：一个人用的时候这张表是空的，团队用的时候「谁在操作」靠它。
        modelBuilder.Entity<Member>(e =>
        {
            e.ToTable("members");
            e.HasKey(x => x.Id);
            e.Property(x => x.UserName).HasMaxLength(100).IsRequired();
            e.Property(x => x.UserNameNormalized).HasMaxLength(100).IsRequired();
            e.Property(x => x.DisplayName).HasMaxLength(200).IsRequired();
            e.Property(x => x.Role).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.PasswordHash).HasMaxLength(500);

            // 登录名唯一 —— 建在**归一化**的那一列上：
            // 「ZhangSan」与「zhangsan」是同一个登录名。
            e.HasIndex(x => x.UserNameNormalized).IsUnique();
        });

        // 凭证归属成员：成员被停用，名下的凭证跟着作废。
        // 表名沿用约定（AccessCredentials）—— 改名会让老库多出一张空表。
        modelBuilder.Entity<AccessCredential>(e =>
        {
            e.HasKey(x => x.Id);

            e.HasOne(x => x.Member)
                .WithMany()
                .HasForeignKey(x => x.MemberId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(x => x.MemberId);
        });

        // 项目级规约：项目与规约是一对一。规约是「人定的规矩」，
        // 跟项目一起走（项目没了，规约也没了）。
        // 两侧的导航都要写进来：只写 WithOne(p => p.Spec) 的话，规约自己那个导航（spec.Project）
        // 会被 EF 按约定另配一条关系 —— 外键成了一列永远为空的影子列（ProjectId1），
        // spec.Project 也从此指向那条空关系。下面工作区、里程碑的两段同理。
        modelBuilder.Entity<ProjectSpec>(e =>
        {
            e.ToTable("project_specs");
            e.HasKey(x => x.ProjectId);
            e.HasOne(x => x.Project)
                .WithOne(p => p.Spec)
                .HasForeignKey<ProjectSpec>(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);

            e.Property(x => x.Purpose).HasMaxLength(4000);
            e.Property(x => x.DefinitionOfDone).HasMaxLength(8000);
            e.Property(x => x.CommitConvention).HasMaxLength(1000);
            e.Property(x => x.TestCommand).HasMaxLength(1000);
            e.Property(x => x.BranchConvention).HasMaxLength(500);
            e.Property(x => x.Guardrails).HasMaxLength(4000);
            e.Property(x => x.UpdatedBy).HasMaxLength(200);
        });

        // 工作区级规约：所有项目通用的底线
        modelBuilder.Entity<WorkspaceSpec>(e =>
        {
            e.ToTable("workspace_specs");
            e.HasKey(x => x.WorkspaceId);
            e.HasOne(x => x.Workspace)
                .WithOne(w => w.Spec)
                .HasForeignKey<WorkspaceSpec>(x => x.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);

            e.Property(x => x.Purpose).HasMaxLength(4000);
            e.Property(x => x.DefinitionOfDone).HasMaxLength(8000);
            e.Property(x => x.CommitConvention).HasMaxLength(1000);
            e.Property(x => x.TestCommand).HasMaxLength(1000);
            e.Property(x => x.BranchConvention).HasMaxLength(500);
            e.Property(x => x.Guardrails).HasMaxLength(4000);
            e.Property(x => x.UpdatedBy).HasMaxLength(200);
        });

        // 里程碑级规约：与项目级规约叠加，但各是各的一张表
        // （混在一张表里，「项目级只有一份」在 NULL 语义下就说不清了）。
        modelBuilder.Entity<MilestoneSpec>(e =>
        {
            e.ToTable("milestone_specs");
            e.HasKey(x => x.MilestoneId);
            e.HasOne(x => x.Milestone)
                .WithOne(m => m.Spec)
                .HasForeignKey<MilestoneSpec>(x => x.MilestoneId)
                .OnDelete(DeleteBehavior.Cascade);

            e.Property(x => x.Purpose).HasMaxLength(4000);
            e.Property(x => x.DefinitionOfDone).HasMaxLength(8000);
            e.Property(x => x.CommitConvention).HasMaxLength(1000);
            e.Property(x => x.TestCommand).HasMaxLength(1000);
            e.Property(x => x.Guardrails).HasMaxLength(4000);
            e.Property(x => x.UpdatedBy).HasMaxLength(200);
        });

        modelBuilder.Entity<Milestone>(e =>
        {
            e.ToTable("milestones");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Description).HasMaxLength(2000);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(32);

            e.HasOne(x => x.Project)
                .WithMany(p => p.Milestones)
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);

            // 父里程碑。用 Restrict 而不是 Cascade：删掉一个版本不该把
            // 底下的需求组连带删掉 —— 那些组里还有任务。
            e.HasOne(x => x.Parent)
                .WithMany(m => m.Children)
                .HasForeignKey(x => x.ParentId)
                .OnDelete(DeleteBehavior.Restrict);

            e.HasIndex(x => new { x.ProjectId, x.Order });
            e.HasIndex(x => x.ParentId);
        });

        modelBuilder.Entity<TaskKeyAlias>(e =>
        {
            e.ToTable("task_key_aliases");
            e.HasKey(x => x.Id);
            e.Property(x => x.AliasKey).HasMaxLength(50).IsRequired();
            e.Property(x => x.AliasNormalized).HasMaxLength(50);
            e.Property(x => x.Note).HasMaxLength(1000);
            e.Property(x => x.CreatedBy).HasMaxLength(200);

            // 任务删了，旧号别名跟着走 —— 留着就是指向空气的旧号
            e.HasOne(x => x.Task)
                .WithMany()
                .HasForeignKey(x => x.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            // 同一个项目里旧号唯一：「req-001」与「REQ-001」算同一个号（规矩 12 的同一口径）
            e.HasIndex(x => new { x.ProjectId, x.AliasNormalized }).IsUnique();
            e.HasIndex(x => x.TaskId);
        });

        modelBuilder.Entity<TaskDependency>(e =>
        {
            e.ToTable("task_dependencies");
            e.HasKey(x => x.Id);
            e.Property(x => x.Type).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.Note).HasMaxLength(1000);

            e.HasOne(x => x.Task)
                .WithMany(t => t.Dependencies)
                .HasForeignKey(x => x.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            // 前置任务被删了，依赖关系必须跟着消失 —— 留着就是指向空气的依赖
            e.HasOne(x => x.DependsOn)
                .WithMany()
                .HasForeignKey(x => x.DependsOnTaskId)
                .OnDelete(DeleteBehavior.Cascade);

            // 同一对任务只能有一条依赖
            e.HasIndex(x => new { x.TaskId, x.DependsOnTaskId }).IsUnique();
            e.HasIndex(x => x.DependsOnTaskId);
        });

        modelBuilder.Entity<SchemaVersion>(e =>
        {
            e.ToTable("schema_versions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Fingerprint).HasMaxLength(64).IsRequired();
            e.Property(x => x.Note).HasMaxLength(4000);

            e.HasIndex(x => x.Fingerprint);
        });

        modelBuilder.Entity<TestRun>(e =>
        {
            e.ToTable("test_runs");
            e.HasKey(x => x.Id);
            e.Property(x => x.Failures).HasMaxLength(32000);
            e.Property(x => x.Author).HasMaxLength(200);

            e.HasOne(x => x.Task)
                .WithMany(t => t.TestRuns)
                .HasForeignKey(x => x.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(x => new { x.TaskId, x.ReportedAt });
        });

        modelBuilder.Entity<Approval>(e =>
        {
            e.ToTable("approvals");
            e.HasKey(x => x.Id);
            e.Property(x => x.ToolName).HasMaxLength(200).IsRequired();

            // 审批归谁批 / 代批时被代的人。
            // 成员被删了不影响审批 —— 置空即可（回到「没人认领」）。
            e.HasOne(x => x.AssigneeMember)
                .WithMany()
                .HasForeignKey(x => x.AssigneeMemberId)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(x => x.OnBehalfOfMember)
                .WithMany()
                .HasForeignKey(x => x.OnBehalfOfMemberId)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasIndex(x => x.AssigneeMemberId);
            e.Property(x => x.Kind).HasMaxLength(100).IsRequired();
            e.Property(x => x.Payload).HasMaxLength(16000);
            e.Property(x => x.PayloadHash).HasMaxLength(64);
            e.Property(x => x.Summary).HasMaxLength(1000);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.RequestedBy).HasMaxLength(200);
            e.Property(x => x.DecidedBy).HasMaxLength(200);
            e.Property(x => x.DecidedByCredential).HasMaxLength(64);
            e.Property(x => x.DecisionReason).HasMaxLength(2000);
            e.Property(x => x.ResultSummary).HasMaxLength(4000);

            e.HasIndex(x => x.Status);
            e.HasIndex(x => x.CreatedAt);

            // 「这条审批来自哪个会话」—— 批准时据此决定授权挂在谁头上。
            e.HasIndex(x => x.SessionId);
        });

        modelBuilder.Entity<SessionWriteGrant>(e =>
        {
            e.ToTable("session_write_grants");
            e.HasKey(x => x.Id);
            e.Property(x => x.Server).HasMaxLength(500).IsRequired();
            e.Property(x => x.Database).HasMaxLength(200).IsRequired();
            e.Property(x => x.GrantedBy).HasMaxLength(200).IsRequired();
            e.Property(x => x.RevokedBy).HasMaxLength(200);

            // 最常见的问法：「这个会话在这个库上还剩多少授权」。
            e.HasIndex(x => new { x.ProjectId, x.SessionId, x.ConnectionId });

            // 过期回收与列表排序都按时间走。
            e.HasIndex(x => x.ExpiresAt);
        });

        modelBuilder.Entity<ToolCallAudit>(e =>
        {
            e.ToTable("tool_call_audit");
            e.HasKey(x => x.Id);
            e.Property(x => x.ToolName).HasMaxLength(200).IsRequired();
            e.Property(x => x.CallerId).HasMaxLength(200);
            e.Property(x => x.Arguments).HasMaxLength(16000);
            e.Property(x => x.Outcome).HasMaxLength(50);
            e.Property(x => x.ResultSummary).HasMaxLength(4000);
            e.Property(x => x.PrevHash).HasMaxLength(64);
            e.Property(x => x.Hash).HasMaxLength(64);

            // 审计表原来一个索引都没有 —— 查一次调用记录就是全表扫
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => x.ToolName);
            e.HasIndex(x => x.TaskId);
            e.HasIndex(x => x.Hash);
            e.HasIndex(x => x.Sequence);

            // 项目用量是按项目查的：没有它就是整表扫（这是库里最大的一张表）
            e.HasIndex(x => x.ProjectId);
        });

        modelBuilder.Entity<DbConnectionConfig>(e =>
        {
            e.ToTable("db_connections");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.Server).HasMaxLength(500).IsRequired();
            e.Property(x => x.Database).HasMaxLength(200).IsRequired();
            e.Property(x => x.UserId).HasMaxLength(200);
            e.Property(x => x.EncryptedPassword).HasMaxLength(2000);

            e.HasOne(x => x.Project)
                .WithMany(p => p.DbConnections)
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ReviewRound>(e =>
        {
            e.ToTable("review_rounds");
            e.HasKey(x => x.Id);
            e.Property(x => x.Verdict).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.Summary).HasMaxLength(8000);
            e.Property(x => x.Reviewer).HasMaxLength(200);

            e.HasOne(x => x.Task)
                .WithMany(t => t.ReviewRounds)
                .HasForeignKey(x => x.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            // 同一任务的轮次号不能重复 —— 并发开轮时两个请求会算出同一个号，
            // 门禁取轮顺序就会不稳，可能判错轮
            e.HasIndex(x => new { x.TaskId, x.Round }).IsUnique();
        });

        modelBuilder.Entity<ReviewItem>(e =>
        {
            e.ToTable("review_items");
            e.HasKey(x => x.Id);
            e.Property(x => x.Dimension).HasMaxLength(100).IsRequired();
            e.Property(x => x.DimensionName).HasMaxLength(200).IsRequired();
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.Findings).HasMaxLength(8000);
            e.Property(x => x.Evidence).HasMaxLength(8000);
            e.Property(x => x.Recommendation).HasMaxLength(8000);
            e.Property(x => x.Reviewer).HasMaxLength(200);

            e.HasOne(x => x.Round)
                .WithMany(r => r.Items)
                .HasForeignKey(x => x.ReviewRoundId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(x => new { x.ReviewRoundId, x.Order });
            e.HasIndex(x => x.TaskId);
        });

        modelBuilder.Entity<McpToolSetting>(e =>
        {
            e.ToTable("mcp_tool_settings");
            e.HasKey(x => x.ToolName);
            e.Property(x => x.ToolName).HasMaxLength(200).IsRequired();
        });

        modelBuilder.Entity<DbTableRule>(e =>
        {
            e.ToTable("db_table_rules");
            e.HasKey(x => x.Id);
            e.Property(x => x.SchemaName).HasMaxLength(128).IsRequired();
            e.Property(x => x.TableName).HasMaxLength(256).IsRequired();

            e.HasOne(x => x.Connection)
                .WithMany(c => c.Rules)
                .HasForeignKey(x => x.ConnectionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentSession>(e =>
        {
            e.ToTable("agent_sessions");
            e.HasKey(x => x.Id);
            e.Property(x => x.AgentId).HasMaxLength(200).IsRequired();
            e.Property(x => x.RepoPath).HasMaxLength(1000).IsRequired();
            e.Property(x => x.McpSessionId).HasMaxLength(200);

            e.HasOne(x => x.Project)
                .WithMany()
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.Task)
                .WithMany()
                .HasForeignKey(x => x.TaskId)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasIndex(x => x.ProjectId);
            e.HasIndex(x => x.LastSeenAt);

            // 同一个 MCP 协议会话只对应一条 agent 会话。
            e.HasIndex(x => x.McpSessionId);
        });

        // 项目记忆：一条记忆的当前状态。正文与状态的历史在 memory_versions 里，逐版不可变。
        // 三条所属关系都不设导航，两侧在这里写全 —— 理由同下面的版本表。
        modelBuilder.Entity<MemoryEntry>(e =>
        {
            e.ToTable("memory_entries");
            e.HasKey(x => x.Id);
            e.Property(x => x.Title).HasMaxLength(MemoryRules.TitleMaxLength).IsRequired();
            e.Property(x => x.Summary).HasMaxLength(MemoryRules.SummaryMaxLength);
            e.Property(x => x.Body).HasMaxLength(MemoryRules.BodyMaxLength).IsRequired();
            e.Property(x => x.Scope).HasMaxLength(MemoryRules.ScopeMaxLength);
            e.Property(x => x.Origin).HasMaxLength(100).IsRequired();
            e.Property(x => x.OriginAuthor).HasMaxLength(200).IsRequired();
            e.Property(x => x.Author).HasMaxLength(200).IsRequired();
            e.Property(x => x.ConfirmedBy).HasMaxLength(200);
            e.Property(x => x.ProposalHash).HasMaxLength(64);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);

            e.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.RelatedTaskId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<MemoryEntry>().WithMany().HasForeignKey(x => x.SupersededById).OnDelete(DeleteBehavior.SetNull);

            // 三个最常见的问法：某个项目里有哪些使用中的记忆、某个活得出的经验、待确认的有几条。
            e.HasIndex(x => new { x.ProjectId, x.Status });
            e.HasIndex(x => new { x.ProjectId, x.RelatedTaskId });

            // agent 提议的幂等键。可空：唯一索引不约束多个空值（人写的、从来源收进来的没有这个键）。
            e.HasIndex(x => new { x.ProjectId, x.ProposalHash }).IsUnique();
        });

        // 记忆的版本历史：每一版都不可变，交接引用的是版本 —— 条目后来改了，旧交接仍看得到当时的文字。
        modelBuilder.Entity<MemoryVersion>(e =>
        {
            e.ToTable("memory_versions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Title).HasMaxLength(MemoryRules.TitleMaxLength).IsRequired();
            e.Property(x => x.Summary).HasMaxLength(MemoryRules.SummaryMaxLength);
            e.Property(x => x.Body).HasMaxLength(MemoryRules.BodyMaxLength).IsRequired();
            e.Property(x => x.Scope).HasMaxLength(MemoryRules.ScopeMaxLength);
            e.Property(x => x.SourceExcerpt).HasMaxLength(MemoryRules.ExcerptMaxLength);
            e.Property(x => x.Author).HasMaxLength(200).IsRequired();
            e.Property(x => x.ConfirmedBy).HasMaxLength(200);
            e.Property(x => x.ContentHash).HasMaxLength(64).IsRequired();
            e.Property(x => x.Note).HasMaxLength(MemoryRules.NoteMaxLength);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);

            // 两侧都不设导航：所属关系在这里写全，EF 不会再按约定另造一条带影子外键的关系
            // （规约表上出过，见 SpecRelationshipTests）。
            e.HasOne<MemoryEntry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Cascade);

            // 同一条记忆的版本号唯一 —— 并发改写时两个请求会算出同一个号，这条索引是兜底。
            e.HasIndex(x => new { x.EntryId, x.Number }).IsUnique();
            e.HasIndex(x => new { x.ProjectId, x.EntryId });
        });

        // 等人裁决的候选：已确认的版本在候选处理之前照常可读。
        modelBuilder.Entity<MemoryCandidate>(e =>
        {
            e.ToTable("memory_candidates");
            e.HasKey(x => x.Id);
            e.Property(x => x.Title).HasMaxLength(MemoryRules.TitleMaxLength);
            e.Property(x => x.Summary).HasMaxLength(MemoryRules.SummaryMaxLength);
            e.Property(x => x.Body).HasMaxLength(MemoryRules.BodyMaxLength).IsRequired();
            e.Property(x => x.Scope).HasMaxLength(MemoryRules.ScopeMaxLength);
            e.Property(x => x.SourceExcerpt).HasMaxLength(MemoryRules.ExcerptMaxLength);
            e.Property(x => x.SubmittedBy).HasMaxLength(200);
            e.Property(x => x.SourceHash).HasMaxLength(64);
            e.Property(x => x.RequestHash).HasMaxLength(64).IsRequired();
            e.Property(x => x.DecidedBy).HasMaxLength(200);
            e.Property(x => x.Reason).HasMaxLength(MemoryRules.NoteMaxLength);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);

            e.HasOne<MemoryEntry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Cascade);

            // 同一条记忆上内容相同的候选只建一次：忽略过的原文不变就不再打扰。
            e.HasIndex(x => new { x.EntryId, x.RequestHash }).IsUnique();
            e.HasIndex(x => new { x.ProjectId, x.Status });
        });

        // 原生记忆来源 + 它在本机的授权。授权签名绑着人工凭证：换机（或凭证重置）后签名对不上，要重新确认。
        modelBuilder.Entity<MemorySource>(e =>
        {
            e.ToTable("memory_sources");
            e.HasKey(x => x.Id);
            e.Property(x => x.Tool).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.RootPath).HasMaxLength(MemoryRules.SourcePathMaxLength).IsRequired();
            e.Property(x => x.RootKey).HasMaxLength(MemoryRules.SourcePathMaxLength).IsRequired();
            e.Property(x => x.Scope).HasConversion<string>().HasMaxLength(200);
            e.Property(x => x.Authorization).HasMaxLength(200).IsRequired();
            e.Property(x => x.AuthorizedBy).HasMaxLength(200).IsRequired();

            e.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);

            // 同一个项目里同一个目录只用同一种工具收一次
            e.HasIndex(x => new { x.ProjectId, x.Tool, x.RootKey }).IsUnique();
            e.HasIndex(x => new { x.ProjectId, x.AutoSync, x.Paused });
        });

        // 读取记录：只记实际返回的（正文一段一笔、清单与索引只记这一页里的项），不记内容。
        // 明细按保留期清理，所以时间也要有索引。
        modelBuilder.Entity<MemoryReadRecord>(e =>
        {
            e.ToTable("memory_read_records");
            e.HasKey(x => x.Id);
            e.Property(x => x.Tool).HasMaxLength(100).IsRequired();
            e.Property(x => x.AgentId).HasMaxLength(200);
            e.Property(x => x.CallerName).HasMaxLength(200);
            e.Property(x => x.Form).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.Outcome).HasConversion<string>().HasMaxLength(32);

            e.HasOne<MemoryEntry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.ProjectId, x.EntryId, x.At });
            e.HasIndex(x => x.At);
        });

        // 任务对记忆版本的显式引用。随项目保存，不按保留期清理 —— 它是旧任务还原当时依据的那条线。
        modelBuilder.Entity<MemoryReference>(e =>
        {
            e.ToTable("memory_references");
            e.HasKey(x => x.Id);
            e.Property(x => x.Reason).HasMaxLength(MemoryRules.NoteMaxLength);
            e.Property(x => x.By).HasMaxLength(200).IsRequired();

            e.HasOne<MemoryEntry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);

            // 同一方对同一个活的同一条记忆同一版只记一次：重试、重报不会攒出一串一样的引用
            e.HasIndex(x => new { x.TaskId, x.EntryId, x.VersionId, x.By }).IsUnique();
            e.HasIndex(x => new { x.ProjectId, x.TaskId });
        });

        // 单项目记忆包的导入批次。批次标识是算出来的，所以主键就是幂等键。
        modelBuilder.Entity<MemoryImportBatch>(e =>
        {
            e.ToTable("memory_import_batches");
            e.HasKey(x => x.Id);
            e.Property(x => x.PackageHash).HasMaxLength(64).IsRequired();
            e.Property(x => x.SelectionHash).HasMaxLength(64).IsRequired();
            e.Property(x => x.SourceName).HasMaxLength(200).IsRequired();
            e.Property(x => x.By).HasMaxLength(200).IsRequired();
            e.Property(x => x.Result).IsRequired();

            e.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.ProjectId, x.At });
        });

        // 来源谱系 → 本地对象的映射。同一个目标项目里，一个来源对象只对应一个本地对象。
        modelBuilder.Entity<MemoryImportMap>(e =>
        {
            e.ToTable("memory_import_maps");
            e.HasKey(x => x.Id);

            e.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.ProjectId, x.SourceLineage, x.SourceId }).IsUnique();
        });

        // 扫描游标：增量检查与「文件消失」都看它
        modelBuilder.Entity<MemorySourceFile>(e =>
        {
            e.ToTable("memory_source_files");
            e.HasKey(x => x.Id);
            e.Property(x => x.RelativePath).HasMaxLength(MemoryRules.SourcePathMaxLength).IsRequired();
            e.Property(x => x.ContentHash).HasMaxLength(64);
            e.Property(x => x.Error).HasMaxLength(500);

            e.HasOne<MemorySource>().WithMany().HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.SourceId, x.RelativePath }).IsUnique();
        });

        // 条目 ↔ 来源片段的出处。换机后来源记录可能不在了，出处还在：EntryId / SourceId 都可空。
        modelBuilder.Entity<MemorySourceLink>(e =>
        {
            e.ToTable("memory_source_links");
            e.HasKey(x => x.Id);
            e.Property(x => x.Tool).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.RootKey).HasMaxLength(MemoryRules.SourcePathMaxLength).IsRequired();
            e.Property(x => x.RelativePath).HasMaxLength(MemoryRules.SourcePathMaxLength).IsRequired();
            e.Property(x => x.Fragment).HasMaxLength(MemoryRules.SourcePathMaxLength).IsRequired();
            e.Property(x => x.CapturedHash).HasMaxLength(64);
            e.Property(x => x.LastSeenHash).HasMaxLength(64);
            e.Property(x => x.IgnoredHash).HasMaxLength(64);

            e.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<MemoryEntry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<MemorySource>().WithMany().HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.SetNull);

            // 一个片段在一个项目里只有一条出处：并发同步、中断后重试都不会造出第二条
            e.HasIndex(x => new { x.ProjectId, x.Tool, x.RootKey, x.RelativePath, x.Fragment }).IsUnique();
            e.HasIndex(x => new { x.Tool, x.RootKey, x.RelativePath, x.Fragment });
            e.HasIndex(x => new { x.ProjectId, x.EntryId });
        });

        modelBuilder.Entity<DbCallRecord>(e =>
        {
            e.ToTable("db_call_records");
            e.HasKey(x => x.Id);
            e.Property(x => x.ToolName).HasMaxLength(200).IsRequired();
            e.Property(x => x.Server).HasMaxLength(500);
            e.Property(x => x.Database).HasMaxLength(200);
            e.Property(x => x.Sql).HasMaxLength(DbCallService.SqlMaxChars);
            e.Property(x => x.Kind).HasMaxLength(32);
            e.Property(x => x.TargetTables).HasMaxLength(DbCallService.TargetTablesMaxChars);
            e.Property(x => x.Outcome).HasMaxLength(50);
            e.Property(x => x.CallerId).HasMaxLength(200);

            e.HasOne(x => x.Project)
                .WithMany()
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.Task)
                .WithMany()
                .HasForeignKey(x => x.TaskId)
                .OnDelete(DeleteBehavior.SetNull);

            // 查库调用记录最常见的三个问法：某个项目干了什么、某个库被碰过没有、
            // 某张表被哪些任务改过。索引就照这三个问法建。
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => new { x.ProjectId, x.CreatedAt });
            e.HasIndex(x => x.ConnectionId);
            e.HasIndex(x => x.TargetTables);
            e.HasIndex(x => x.TaskId);
        });
    }
}
