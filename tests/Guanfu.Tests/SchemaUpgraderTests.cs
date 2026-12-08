using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Guanfu.Infrastructure;

namespace Guanfu.Tests;

/// <summary>
/// schema 升级。
///
/// 这个项目用 `EnsureCreated` 建表，不走 EF Migrations —— 但 SQLite 的
/// `EnsureCreated` 在库已存在时**整个是 no-op**：不补表，也不补列。
/// 不补的话，升级后老库一查就报 "no such table: review_rounds" /
/// "no such column: t.Key"。所以必须有个幂等的升级步骤。
///
/// 这里的升级是从 EF 模型推出来的，不维护手写清单 ——
/// 手写清单漏过（补列清单里只有 tasks 表两列，projects 四个列和五张新表全漏了）。
/// </summary>
public class SchemaUpgraderTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(
        Path.GetTempPath(), "wb-schema-" + Guid.NewGuid().ToString("N") + ".db");

    public void Dispose()
    {
        if (File.Exists(_dbPath))
        {
            TestDirectory.Delete(_dbPath);
        }
    }

    /// <summary>
    /// 造一个「最初版本」的老库：有 workspaces / projects / tasks / status_events，
    /// 但没有后来加的列（tasks.Key、tasks.MilestoneId、tasks.Type、
    /// projects 的四个配置列）和后来加的表。
    /// </summary>
    private void CreateLegacyDatabase()
    {
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA foreign_keys=OFF;

            CREATE TABLE workspaces (
                "Id" TEXT NOT NULL CONSTRAINT "PK_workspaces" PRIMARY KEY,
                "Name" TEXT NOT NULL,
                "Description" TEXT NULL,
                "CreatedAt" TEXT NOT NULL
            );

            CREATE TABLE projects (
                "Id" TEXT NOT NULL CONSTRAINT "PK_projects" PRIMARY KEY,
                "WorkspaceId" TEXT NOT NULL,
                "Name" TEXT NOT NULL,
                "Description" TEXT NULL,
                "RepoPath" TEXT NULL,
                "RepoRemote" TEXT NULL,
                "DefaultBranch" TEXT NULL,
                "ManagedByGuanfu" INTEGER NOT NULL,
                "CreatedAt" TEXT NOT NULL,
                "UpdatedAt" TEXT NOT NULL
            );

            CREATE TABLE tasks (
                "Id" TEXT NOT NULL CONSTRAINT "PK_tasks" PRIMARY KEY,
                "ProjectId" TEXT NOT NULL,
                "ParentTaskId" TEXT NULL,
                "Title" TEXT NOT NULL,
                "Description" TEXT NULL,
                "Status" TEXT NOT NULL,
                "Weight" REAL NOT NULL,
                "CreatedAt" TEXT NOT NULL,
                "UpdatedAt" TEXT NOT NULL,
                "LastActivityAt" TEXT NULL,
                "ClaimedByAgentId" TEXT NULL,
                "LeaseExpiresAt" TEXT NULL
            );

            CREATE TABLE status_events (
                "Id" TEXT NOT NULL CONSTRAINT "PK_status_events" PRIMARY KEY,
                "TaskId" TEXT NOT NULL,
                "FromStatus" INTEGER NULL,
                "ToStatus" INTEGER NULL,
                "Source" TEXT NOT NULL,
                "Actor" TEXT NULL,
                "Note" TEXT NULL,
                "CreatedAt" TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();

        // 塞一条老数据，验证升级不丢东西
        using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO workspaces (Id, Name, CreatedAt) VALUES ('11111111-1111-1111-1111-111111111111', '默认工作区', '2026-01-01 00:00:00');
            INSERT INTO projects (Id, WorkspaceId, Name, ManagedByGuanfu, CreatedAt, UpdatedAt)
                VALUES ('22222222-2222-2222-2222-222222222222', '11111111-1111-1111-1111-111111111111', '老项目', 0, '2026-01-01 00:00:00', '2026-01-01 00:00:00');
            INSERT INTO tasks (Id, ProjectId, Title, Status, Weight, CreatedAt, UpdatedAt)
                VALUES ('33333333-3333-3333-3333-333333333333', '22222222-2222-2222-2222-222222222222', '老任务', 'Draft', 1, '2026-01-01 00:00:00', '2026-01-01 00:00:00');
            """;
        insert.ExecuteNonQuery();
    }

    private DbContextOptions<GuanfuDbContext> Options() =>
        new DbContextOptionsBuilder<GuanfuDbContext>()
            .UseSqlite($"Data Source={_dbPath}")
            .Options;

    [Fact]
    public async Task 老库会被补上类型与分支两列()
    {
        CreateLegacyDatabase();

        await using var db = new GuanfuDbContext(Options());
        await SchemaUpgrader.UpgradeAsync(db);

        var columns = await ReadColumnsAsync("tasks");

        Assert.Contains("Type", columns);
        Assert.Contains("Status", columns);
    }

    [Fact]
    public async Task 重复执行不会报错()
    {
        CreateLegacyDatabase();

        await using var db = new GuanfuDbContext(Options());
        await SchemaUpgrader.UpgradeAsync(db);
        await SchemaUpgrader.UpgradeAsync(db);

        var columns = await ReadColumnsAsync("tasks");

        Assert.Contains("Type", columns);
        Assert.Contains("AssigneeMemberId", columns);
    }

    [Fact]
    public async Task 补丁不会动已有数据()
    {
        CreateLegacyDatabase();

        await using var db = new GuanfuDbContext(Options());
        await SchemaUpgrader.UpgradeAsync(db);

        using var check = new SqliteConnection($"Data Source={_dbPath}");
        check.Open();
        using var read = check.CreateCommand();
        read.CommandText = "SELECT Title FROM tasks WHERE Id = '33333333-3333-3333-3333-333333333333';";
        Assert.Equal("老任务", (string?)read.ExecuteScalar());
    }

    [Fact]
    public async Task 老库会补齐后来新增的表()
    {
        CreateLegacyDatabase();

        await using var db = new GuanfuDbContext(Options());
        await SchemaUpgrader.UpgradeAsync(db);

        foreach (var table in new[]
                 {
                     "milestones", "test_runs", "mcp_tool_settings",
                     "review_rounds", "review_items"
                 })
        {
            Assert.True(await TableExistsAsync(table), $"缺表: {table}");
        }
    }

    [Fact]
    public async Task 老库会补齐后来新增的列()
    {
        CreateLegacyDatabase();

        await using var db = new GuanfuDbContext(Options());
        await SchemaUpgrader.UpgradeAsync(db);

        var taskColumns = await ReadColumnsAsync("tasks");
        Assert.Contains("Key", taskColumns);
        Assert.Contains("MilestoneId", taskColumns);
        Assert.Contains("Type", taskColumns);
        Assert.Contains("Status", taskColumns);

        var projectColumns = await ReadColumnsAsync("projects");
        Assert.Contains("AllowedCommandsJson", projectColumns);
        Assert.Contains("AgentCommand", projectColumns);
        Assert.Contains("NotificationWebhookUrl", projectColumns);
        Assert.Contains("NotificationFormat", projectColumns);

        var approvalColumns = await ReadColumnsAsync("approvals");
        Assert.Contains("PayloadHash", approvalColumns);
    }

    [Fact]
    public async Task 升级后老库能正常查询()
    {
        CreateLegacyDatabase();

        await using (var db = new GuanfuDbContext(Options()))
        {
            await SchemaUpgrader.UpgradeAsync(db);
        }

        // 升级前这三张表/列都不存在，一查就报 no such table / no such column
        await using var check = new GuanfuDbContext(Options());

        var task = await check.Tasks.FirstOrDefaultAsync(t => t.Id == Guid.Parse("33333333-3333-3333-3333-333333333333"));
        Assert.NotNull(task);
        Assert.Equal("老任务", task!.Title);

        var project = await check.Projects.FirstOrDefaultAsync(p => p.Id == Guid.Parse("22222222-2222-2222-2222-222222222222"));
        Assert.NotNull(project);

        // 这两张表是升级后才建的
        Assert.Empty(await check.ReviewRounds.ToListAsync());
        Assert.Empty(await check.Milestones.ToListAsync());
    }

    [Fact]
    public async Task 升级会建出编号唯一索引()
    {
        CreateLegacyDatabase();

        await using var db = new GuanfuDbContext(Options());
        await SchemaUpgrader.UpgradeAsync(db);

        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='IX_tasks_ProjectId_Key';";
        var count = Convert.ToInt64(await command.ExecuteScalarAsync());
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task 老库会补上首页热路径的两个索引()
    {
        // 「最近发生的事」按时间倒序取前几十条 —— 复合索引以 TaskId 打头带不上这个排序；
        // 项目用量按项目查 —— 审计表是库里最大的一张表。
        // 两个索引都是后来加的，老库升级时要从模型里推出来补上。
        CreateLegacyDatabase();

        await using var db = new GuanfuDbContext(Options());
        await SchemaUpgrader.UpgradeAsync(db);

        Assert.Contains(
            await ReadIndexDefinitionsAsync("status_events"),
            d => Normalize(d).EndsWith("(CreatedAt)", StringComparison.Ordinal));
        Assert.Contains(
            await ReadIndexDefinitionsAsync("tool_call_audit"),
            d => Normalize(d).EndsWith("(ProjectId)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 解析器能认出模型里的每一张表()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<GuanfuDbContext>().UseSqlite(connection).Options;
        await using var db = new GuanfuDbContext(options);

        var model = SchemaUpgrader.ParseModel(db.Database.GenerateCreateScript());

        // 模型里的表一张都不能漏 —— 漏了就等于升级时不会建它
        var expected = db.Model.GetEntityTypes()
            .Select(e => e.GetTableName())
            .Where(t => t is not null)
            .Select(t => t!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var actual = model.Tables.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Equal(expected, actual);
    }

    // ---------- 补列默认值（按 CLR 类型，不毒化老数据） ----------

    /// <summary>
    /// 在老库基础上造「缺列」的 milestones / plans：
    /// 都缺 NOT NULL 的 CreatedAt（DateTimeOffset）。以前按 SQL 文本补 DEFAULT ''，
    /// 老行一读就抛 FormatException。
    /// </summary>
    private void CreateLegacyPlansAndMilestones(bool duplicatePlanVersions = false)
    {
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE milestones (
                "Id" TEXT NOT NULL CONSTRAINT "PK_milestones" PRIMARY KEY,
                "ProjectId" TEXT NOT NULL,
                "Name" TEXT NOT NULL,
                "Kind" TEXT NOT NULL,
                "Order" INTEGER NOT NULL
            );

            CREATE TABLE plans (
                "Id" TEXT NOT NULL CONSTRAINT "PK_plans" PRIMARY KEY,
                "TaskId" TEXT NOT NULL,
                "Version" INTEGER NOT NULL
            );

            INSERT INTO milestones (Id, ProjectId, Name, Kind, "Order")
                VALUES ('44444444-4444-4444-4444-444444444444', '22222222-2222-2222-2222-222222222222', '老里程碑', 'Release', 1);

            INSERT INTO plans (Id, TaskId, Version)
                VALUES ('55555555-5555-5555-5555-555555555555', '33333333-3333-3333-3333-333333333333', 1);
            """;
        command.ExecuteNonQuery();

        if (duplicatePlanVersions)
        {
            using var dup = connection.CreateCommand();
            dup.CommandText = """
                INSERT INTO plans (Id, TaskId, Version)
                    VALUES ('66666666-6666-6666-6666-666666666666', '33333333-3333-3333-3333-333333333333', 1);
                CREATE INDEX "IX_plans_TaskId_Version" ON "plans" ("TaskId", "Version");
                """;
            dup.ExecuteNonQuery();
        }
    }

    [Fact]
    public async Task 补列默认值按CLR类型_老行读得回来()
    {
        CreateLegacyDatabase();
        CreateLegacyPlansAndMilestones();

        await using (var db = new GuanfuDbContext(Options()))
        {
            await SchemaUpgrader.UpgradeAsync(db);
        }

        await using var check = new GuanfuDbContext(Options());

        // DateTimeOffset 列补的默认值必须是合法时间文本（'0001-01-01 00:00:00'），
        // 不能是 '' —— 否则这里直接抛 FormatException
        var milestone = await check.Milestones.FirstAsync(m => m.Id == Guid.Parse("44444444-4444-4444-4444-444444444444"));
        Assert.Equal(default(DateTimeOffset), milestone.CreatedAt);
        Assert.Equal("老里程碑", milestone.Name);

        var plan = await check.Plans.FirstAsync(p => p.Id == Guid.Parse("55555555-5555-5555-5555-555555555555"));
        Assert.Equal(default(DateTimeOffset), plan.CreatedAt);
        Assert.Equal(1, plan.Version);
    }

    [Fact]
    public async Task 各类型补列默认值都合法()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<GuanfuDbContext>().UseSqlite(connection).Options;
        await using var db = new GuanfuDbContext(options);

        var model = db.Model;
        Microsoft.EntityFrameworkCore.Metadata.IProperty Prop<T>(string name) =>
            model.FindEntityType(typeof(T))!.FindProperty(name)!;

        // DateTimeOffset → EF SQLite 的 DateTime 存储格式（与 UtcDateTimeOffsetConverter 一致）
        Assert.Equal(
            "\"CreatedAt\" TEXT NOT NULL DEFAULT '0001-01-01 00:00:00'",
            SchemaUpgrader.SchemaModel.BuildAlterDefinition("CreatedAt", "TEXT NOT NULL", Prop<Domain.TaskItem>("CreatedAt")));

        // Guid → 全零
        Assert.Equal(
            "\"Id\" TEXT NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000'",
            SchemaUpgrader.SchemaModel.BuildAlterDefinition("Id", "TEXT NOT NULL", Prop<Domain.TaskItem>("Id")));

        // 枚举配了字符串转换器 → 转换后的默认值（不是数字 0）
        Assert.Equal(
            "\"Status\" TEXT NOT NULL DEFAULT 'Draft'",
            SchemaUpgrader.SchemaModel.BuildAlterDefinition("Status", "TEXT NOT NULL", Prop<Domain.TaskItem>("Status")));

        // 枚举没配转换器 → 0
        Assert.Equal(
            "\"Type\" INTEGER NOT NULL DEFAULT 0",
            SchemaUpgrader.SchemaModel.BuildAlterDefinition("Type", "INTEGER NOT NULL", Prop<Domain.TaskItem>("Type")));

        // bool → 0
        Assert.Equal(
            "\"IsArchived\" INTEGER NOT NULL DEFAULT 0",
            SchemaUpgrader.SchemaModel.BuildAlterDefinition("IsArchived", "INTEGER NOT NULL", Prop<Domain.TaskItem>("IsArchived")));

        // 数值 → 0
        Assert.Equal(
            "\"Weight\" REAL NOT NULL DEFAULT 0",
            SchemaUpgrader.SchemaModel.BuildAlterDefinition("Weight", "REAL NOT NULL", Prop<Domain.TaskItem>("Weight")));

        // 字符串 → ''
        Assert.Equal(
            "\"Title\" TEXT NOT NULL DEFAULT ''",
            SchemaUpgrader.SchemaModel.BuildAlterDefinition("Title", "TEXT NOT NULL", Prop<Domain.TaskItem>("Title")));
    }

    [Theory]
    [InlineData("TEXT NOT NULL DEFAULT 'hello world'", "'hello world'")]
    [InlineData("TEXT NOT NULL DEFAULT 'it''s ok'", "'it''s ok'")]
    [InlineData("TEXT NOT NULL DEFAULT (CURRENT_TIMESTAMP)", "(CURRENT_TIMESTAMP)")]
    [InlineData("INTEGER NOT NULL DEFAULT 0", "0")]
    [InlineData("TEXT NOT NULL DEFAULT 'a b' ", "'a b'")]
    public void 多词默认值不被首个空格截断(string rest, string expected)
    {
        Assert.Equal(expected, SchemaUpgrader.SchemaModel.ExtractDefault(rest));
    }

    // ---------- Plans 唯一索引 ----------

    [Fact]
    public async Task 新库的Plans版本索引是唯一的()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<GuanfuDbContext>().UseSqlite(connection).Options;
        await using var db = new GuanfuDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var workspace = new Domain.Workspace { Name = "w" };
        var project = new Domain.Project { Workspace = workspace, Name = "p" };
        var task = new Domain.TaskItem { Project = project, Title = "t" };
        db.Tasks.Add(task);
        await db.SaveChangesAsync();

        db.Plans.Add(new Domain.Plan { TaskId = task.Id, Version = 1 });
        await db.SaveChangesAsync();

        // 同一任务同一版本再来一条 → 唯一索引必须拦下（版本重试的兜底）
        db.Plans.Add(new Domain.Plan { TaskId = task.Id, Version = 1 });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task 唯一索引撞上老库重复数据_跳过并记警告不改数据()
    {
        CreateLegacyDatabase();
        CreateLegacyPlansAndMilestones(duplicatePlanVersions: true);

        await using var db = new GuanfuDbContext(Options());
        var report = await SchemaUpgrader.UpgradeAsync(db);

        // 警告要点名这条索引
        Assert.Contains(report.Warnings, w => w.Contains("IX_plans_TaskId_Version"));

        // 不崩启动、不静默改数据：两条重复计划都还在
        await using var check = new GuanfuDbContext(Options());
        Assert.Equal(2, await check.Plans.CountAsync());

        // 旧（非唯一）索引原样保留 —— savepoint 回滚了重建
        await using var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT sql FROM sqlite_master WHERE type='index' AND name='IX_plans_TaskId_Version';";
        var sql = (string?)await cmd.ExecuteScalarAsync();
        Assert.NotNull(sql);
        Assert.DoesNotContain("UNIQUE", sql);
    }

    [Fact]
    public async Task 无重复数据时老索引升级成唯一()
    {
        CreateLegacyDatabase();
        CreateLegacyPlansAndMilestones();  // 只有一条计划，但先建非唯一索引模拟老库

        await using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE INDEX \"IX_plans_TaskId_Version\" ON \"plans\" (\"TaskId\", \"Version\");";
            await cmd.ExecuteNonQueryAsync();
        }

        await using var db = new GuanfuDbContext(Options());
        var report = await SchemaUpgrader.UpgradeAsync(db);

        Assert.Contains("IX_plans_TaskId_Version", report.CreatedIndexes);
        Assert.Empty(report.Warnings);

        await using var check = new SqliteConnection($"Data Source={_dbPath}");
        await check.OpenAsync();
        await using var verify = check.CreateCommand();
        verify.CommandText = "SELECT sql FROM sqlite_master WHERE type='index' AND name='IX_plans_TaskId_Version';";
        var sql = (string?)await verify.ExecuteScalarAsync();
        Assert.NotNull(sql);
        Assert.Contains("UNIQUE", sql);
    }

    // ---------- 索引定义漂移 ----------

    [Fact]
    public async Task 同名索引定义不同会重建()
    {
        CreateLegacyDatabase();

        // 老库里 IX_tasks_Branch 建在了错误的列上（模拟定义漂移）
        await using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE INDEX \"IX_tasks_AssigneeMemberId\" ON \"tasks\" (\"Title\");";
            await cmd.ExecuteNonQueryAsync();
        }

        await using var db = new GuanfuDbContext(Options());
        await SchemaUpgrader.UpgradeAsync(db);

        await using var check = new SqliteConnection($"Data Source={_dbPath}");
        await check.OpenAsync();
        await using var verify = check.CreateCommand();
        verify.CommandText = "SELECT sql FROM sqlite_master WHERE type='index' AND name='IX_tasks_AssigneeMemberId';";
        var sql = (string?)await verify.ExecuteScalarAsync();

        Assert.NotNull(sql);
        Assert.Contains("AssigneeMemberId", sql);
        Assert.DoesNotContain("Title", sql);
    }

    // ---------- WAL ----------

    [Fact]
    public async Task 升级会开启WAL()
    {
        CreateLegacyDatabase();

        await using var db = new GuanfuDbContext(Options());
        await SchemaUpgrader.UpgradeAsync(db);

        await using var check = new SqliteConnection($"Data Source={_dbPath}");
        await check.OpenAsync();
        await using var cmd = check.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode;";
        Assert.Equal("wal", (string?)await cmd.ExecuteScalarAsync());
    }

    private async Task<List<string>> ReadIndexDefinitionsAsync(string table)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(sql, '') FROM sqlite_master WHERE type='index' AND tbl_name=$table;";
        command.Parameters.AddWithValue("$table", table);

        var definitions = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            definitions.Add(reader.GetString(0));
        }

        return definitions;
    }

    // ---- 列放宽：整张表重建 ------------------------------------------------------

    /// <summary>
    /// 造一个「文档的类别是必填」的老库：模型里 Kind 可空，老库里是 NOT NULL ——
    /// 这正是「属性从必填改成可空」在老库上留下的样子。
    /// 同时放一篇文档、一条它的解析缓存（子表的外键指向 documents）和一个索引：
    /// 重建之后这些都得原样在。
    /// </summary>
    private void CreateLegacyDatabaseWithRequiredDocumentKind(bool withFileName = true)
    {
        CreateLegacyDatabase();

        // 老库缺「文件名」这一列时（模型里必填、没有默认值），建表和插入都不带它
        var fileNameColumn = withFileName ? "FileName TEXT NOT NULL," : string.Empty;
        var fileNameInsertColumns = withFileName ? "FileName, " : string.Empty;
        var fileNameInsertValues = withFileName ? "'需求.md', " : string.Empty;

        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE documents (
                Id TEXT NOT NULL CONSTRAINT PK_documents PRIMARY KEY,
                TaskId TEXT NOT NULL,
                {fileNameColumn}
                StoredPath TEXT NOT NULL,
                SizeBytes INTEGER NOT NULL,
                ContentType TEXT NOT NULL,
                Format TEXT NOT NULL,
                Kind TEXT NOT NULL,
                Parsed INTEGER NOT NULL,
                ParseError TEXT NULL,
                UploadedAt TEXT NOT NULL,
                CONSTRAINT FK_documents_tasks_TaskId FOREIGN KEY (TaskId) REFERENCES tasks (Id) ON DELETE CASCADE
            );
            CREATE INDEX IX_documents_TaskId ON documents (TaskId);

            CREATE TABLE document_parses (
                Id TEXT NOT NULL CONSTRAINT PK_document_parses PRIMARY KEY,
                DocumentId TEXT NOT NULL,
                Format TEXT NOT NULL,
                ParserVersion INTEGER NOT NULL,
                Json TEXT NOT NULL,
                ParsedAt TEXT NOT NULL,
                CONSTRAINT FK_document_parses_documents_DocumentId FOREIGN KEY (DocumentId) REFERENCES documents (Id) ON DELETE CASCADE
            );
            CREATE INDEX IX_document_parses_DocumentId ON document_parses (DocumentId);

            INSERT INTO documents (Id, TaskId, {fileNameInsertColumns}StoredPath, SizeBytes, ContentType, Format, Kind, Parsed, UploadedAt)
            VALUES ('{LegacyDocumentId}',
                    '{LegacyTaskId}',
                    {fileNameInsertValues}
                    'documents/x/需求.md', 10, 'text/markdown', 'Markdown', 'prd', 1, '2026-11-01 00:00:00');
            INSERT INTO document_parses (Id, DocumentId, Format, ParserVersion, Json, ParsedAt)
            VALUES ('55555555-5555-5555-5555-555555555555', '{LegacyDocumentId}',
                    'Markdown', 1, '[]', '2026-11-01 00:00:00');
            """;
        command.ExecuteNonQuery();
    }

    private const string LegacyTaskId = "33333333-3333-3333-3333-333333333333";
    private const string LegacyDocumentId = "44444444-4444-4444-4444-444444444444";

    [Fact]
    public async Task 列从必填放宽成可空_老库的表会被重建()
    {
        CreateLegacyDatabaseWithRequiredDocumentKind();

        SchemaUpgrader.UpgradeReport report;
        await using (var db = new GuanfuDbContext(Options()))
        {
            report = await SchemaUpgrader.UpgradeAsync(db);
        }

        Assert.Equal(["documents"], report.RebuiltTables);
        Assert.Empty(report.Warnings);

        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();

        // 类别这一列现在是可空的
        Assert.Equal(0L, await ScalarAsync(connection,
            "SELECT [notnull] FROM pragma_table_info('documents') WHERE name = 'Kind';"));

        // 老数据原样在：文档自己、它的解析缓存（子表的外键没断）
        Assert.Equal(1L, await ScalarAsync(connection,
            $"SELECT COUNT(*) FROM documents WHERE Id = '{LegacyDocumentId}' AND FileName = '需求.md' AND Kind = 'prd';"));
        Assert.Equal(1L, await ScalarAsync(connection,
            $"SELECT COUNT(*) FROM document_parses WHERE DocumentId = '{LegacyDocumentId}';"));

        // 模型里新增的列（老库还没有的）跟着重建一并有了，老行按补列时的默认值填 ——
        // 不因为「老库缺一个必填列」就把这次放宽推到下一次启动
        Assert.Equal(1L, await ScalarAsync(connection,
            "SELECT COUNT(*) FROM pragma_table_info('documents') WHERE name = 'IsDeprecated';"));
        Assert.Equal(0L, await ScalarAsync(connection,
            $"SELECT IsDeprecated FROM documents WHERE Id = '{LegacyDocumentId}';"));

        // 表上的索引跟着旧表一起没了，又按名字补了回来
        Assert.Equal(1L, await ScalarAsync(connection,
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'IX_documents_TaskId';"));

        // 现在能放一篇没有类别的文档了 —— 这正是放宽的目的。
        // 重建出来的表就是模型那张建表语句（必填列不带默认值；EF 写行时每列都给值），
        // 手写 SQL 得把模型里新加的必填列也带上
        await ExecuteAsync(connection,
            $"""
             INSERT INTO documents (Id, TaskId, FileName, StoredPath, SizeBytes, ContentType, Format, Parsed, UploadedAt, IsDeprecated)
             VALUES ('66666666-6666-6666-6666-666666666666', '{LegacyTaskId}', '说明.md', 'documents/y/说明.md',
                     1, 'text/markdown', 'Markdown', 0, '2026-11-02 00:00:00', 0);
             """);

        // 外键检查是开着的（重建时临时关过）：挂到不存在的任务上会被拒
        var rejected = await Assert.ThrowsAsync<SqliteException>(() => ExecuteAsync(connection,
            $"""
             INSERT INTO documents (Id, TaskId, FileName, StoredPath, SizeBytes, ContentType, Format, Parsed, UploadedAt, IsDeprecated)
             VALUES ('77777777-7777-7777-7777-777777777777', '99999999-9999-9999-9999-999999999999', 'x.md', 'documents/z/x.md',
                     1, 'text/markdown', 'Markdown', 0, '2026-11-02 00:00:00', 0);
             """));
        Assert.Contains("FOREIGN KEY", rejected.Message);

        // 新表上的外键还是模型里那一条（级联删除）：任务没了，它的文档跟着没
        await ExecuteAsync(connection, $"DELETE FROM tasks WHERE Id = '{LegacyTaskId}';");
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM documents;"));
    }

    [Fact]
    public async Task 重建只做一次()
    {
        CreateLegacyDatabaseWithRequiredDocumentKind();

        await using var db = new GuanfuDbContext(Options());
        var first = await SchemaUpgrader.UpgradeAsync(db);
        var second = await SchemaUpgrader.UpgradeAsync(db);

        Assert.Equal(["documents"], first.RebuiltTables);
        Assert.Empty(second.RebuiltTables);
        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM documents WHERE Id = '{LegacyDocumentId}';"));
    }

    [Fact]
    public async Task 列本来就是可空的_不重建任何表()
    {
        CreateLegacyDatabase();

        await using var db = new GuanfuDbContext(Options());
        var report = await SchemaUpgrader.UpgradeAsync(db);

        Assert.Empty(report.RebuiltTables);
    }

    [Fact]
    public async Task 模型里必填的列老库还没有_照样重建并按补列的默认值填()
    {
        // 老库的 documents：类别必填，而且缺「文件名」这一列（模型里必填）。
        // 以前这里是「缺必填列就不敢重建、只警告」—— 往一张等着放宽的表上加一个必填列
        // （给 documents、artifacts 加 IsDeprecated 就是），放宽就得等到下一次启动，
        // 而那一次启动里新模型已经按「可空」在写了。现在搬数据时按补列的默认值填
        // （与第 2 步给别的表补列是同一个值），一次启动就放宽到位。
        CreateLegacyDatabaseWithRequiredDocumentKind(withFileName: false);

        SchemaUpgrader.UpgradeReport report;
        await using (var db = new GuanfuDbContext(Options()))
        {
            report = await SchemaUpgrader.UpgradeAsync(db);
        }

        Assert.Equal(["documents"], report.RebuiltTables);
        Assert.Empty(report.Warnings);

        // 缺的列有了，老行填的是补列时的默认值（空串）；类别这一列也放宽成可空了
        Assert.Contains("FileName", await ReadColumnsAsync("documents"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM documents WHERE Id = '{LegacyDocumentId}' AND FileName = '' AND Kind = 'prd';"));
        Assert.Equal(0L, await ScalarAsync(
            "SELECT [notnull] FROM pragma_table_info('documents') WHERE name = 'Kind';"));
    }

    [Fact]
    public async Task 模型的主键列老库里没有_认不出这张表就不动它只警告()
    {
        CreateLegacyDatabase();

        // 老库的 documents 主键叫 DocumentId（模型里是 Id）：搬过去主键会撞在一起 —— 认不出就不动
        using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            connection.Open();

            using var command = connection.CreateCommand();
            command.CommandText = $"""
                CREATE TABLE documents (
                    DocumentId TEXT NOT NULL CONSTRAINT PK_documents PRIMARY KEY,
                    TaskId TEXT NOT NULL,
                    FileName TEXT NOT NULL,
                    StoredPath TEXT NOT NULL,
                    SizeBytes INTEGER NOT NULL,
                    ContentType TEXT NOT NULL,
                    Format TEXT NOT NULL,
                    Kind TEXT NOT NULL,
                    Parsed INTEGER NOT NULL,
                    UploadedAt TEXT NOT NULL
                );
                INSERT INTO documents (DocumentId, TaskId, FileName, StoredPath, SizeBytes, ContentType, Format, Kind, Parsed, UploadedAt)
                VALUES ('{LegacyDocumentId}', '{LegacyTaskId}', '需求.md', 'documents/x/需求.md', 10, 'text/markdown', 'Markdown', 'prd', 1, '2026-11-01 00:00:00');
                """;
            command.ExecuteNonQuery();
        }

        SchemaUpgrader.UpgradeReport report;
        await using (var db = new GuanfuDbContext(Options()))
        {
            report = await SchemaUpgrader.UpgradeAsync(db);
        }

        Assert.Empty(report.RebuiltTables);
        var warning = Assert.Single(report.Warnings);
        Assert.Contains("主键", warning);

        // 老表原样在
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM documents WHERE DocumentId = '{LegacyDocumentId}';"));
    }

    /// <summary>
    /// 真实的升级路径：老库里文档只能挂在任务上（TaskId 必填），
    /// 新模型里文档还能挂在迭代版本 / 项目上（TaskId 可空，多出两列）。
    /// </summary>
    private void CreateLegacyDatabaseWithTaskOnlyDocuments()
    {
        CreateLegacyDatabase();

        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE documents (
                Id TEXT NOT NULL CONSTRAINT PK_documents PRIMARY KEY,
                TaskId TEXT NOT NULL,
                FileName TEXT NOT NULL,
                StoredPath TEXT NOT NULL,
                SizeBytes INTEGER NOT NULL,
                ContentType TEXT NOT NULL,
                Format TEXT NOT NULL,
                Kind TEXT NULL,
                Parsed INTEGER NOT NULL,
                ParseError TEXT NULL,
                UploadedAt TEXT NOT NULL,
                CONSTRAINT FK_documents_tasks_TaskId FOREIGN KEY (TaskId) REFERENCES tasks (Id) ON DELETE CASCADE
            );
            CREATE INDEX IX_documents_TaskId ON documents (TaskId);
            CREATE TABLE document_parses (
                Id TEXT NOT NULL CONSTRAINT PK_document_parses PRIMARY KEY,
                DocumentId TEXT NOT NULL,
                Format TEXT NOT NULL,
                ParserVersion INTEGER NOT NULL,
                Json TEXT NOT NULL,
                ParsedAt TEXT NOT NULL,
                CONSTRAINT FK_document_parses_documents_DocumentId FOREIGN KEY (DocumentId) REFERENCES documents (Id) ON DELETE CASCADE
            );
            CREATE INDEX IX_document_parses_DocumentId ON document_parses (DocumentId);
            INSERT INTO documents (Id, TaskId, FileName, StoredPath, SizeBytes, ContentType, Format, Kind, Parsed, UploadedAt)
            VALUES ('{LegacyDocumentId}', '{LegacyTaskId}', '需求.md', 'documents/x/需求.md', 10, 'text/markdown', 'Markdown', 'prd', 1, '2026-11-01 00:00:00');
            INSERT INTO document_parses (Id, DocumentId, Format, ParserVersion, Json, ParsedAt)
            VALUES ('55555555-5555-5555-5555-555555555555', '{LegacyDocumentId}', 'Markdown', 1, '[]', '2026-11-01 00:00:00');
            """;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task 老库的文档从只能挂任务升级到也能挂迭代版本和项目()
    {
        CreateLegacyDatabaseWithTaskOnlyDocuments();

        SchemaUpgrader.UpgradeReport report;
        await using (var db = new GuanfuDbContext(Options()))
        {
            report = await SchemaUpgrader.UpgradeAsync(db);
        }

        Assert.Equal(["documents"], report.RebuiltTables);

        await using var connection = OpenRaw();

        // 归属那一列放宽成可空，新增的两列也在
        Assert.Equal(0L, await ScalarAsync(connection,
            "SELECT [notnull] FROM pragma_table_info('documents') WHERE name = 'TaskId';"));
        Assert.Contains("MilestoneId", await ReadColumnsAsync("documents"));
        Assert.Contains("ProjectId", await ReadColumnsAsync("documents"));

        // 老文档还挂在原来的任务上，它的解析缓存也还在
        Assert.Equal(1L, await ScalarAsync(connection,
            $"SELECT COUNT(*) FROM documents WHERE Id = '{LegacyDocumentId}' AND TaskId = '{LegacyTaskId}' AND FileName = '需求.md';"));
        Assert.Equal(1L, await ScalarAsync(connection,
            $"SELECT COUNT(*) FROM document_parses WHERE DocumentId = '{LegacyDocumentId}';"));
    }

    private SqliteConnection OpenRaw()
    {
        var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        return connection;
    }

    /// <summary>
    /// 开一条连接读一个值，读完就关。测试里的连接必须关干净：Windows 上文件被占着删不掉，
    /// Dispose 里清临时目录那一步会炸（macOS 上文件开着也能删，所以只在它上面暴露）。
    /// </summary>
    private async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = OpenRaw();
        return await ScalarAsync(connection, sql);
    }

    private static async Task<object?> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>去掉引号和空白，索引定义怎么写引号不重要，只看它建在哪一列上。</summary>
    private static string Normalize(string definition) =>
        definition.Replace("\"", "").Replace("[", "").Replace("]", "").Replace(" ", "");

    private async Task<HashSet<string>> ReadColumnsAsync(string table)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\");";

        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private async Task<bool> TableExistsAsync(string table)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=@name;";
        command.Parameters.AddWithValue("@name", table);

        return Convert.ToInt64(await command.ExecuteScalarAsync()) > 0;
    }
}
