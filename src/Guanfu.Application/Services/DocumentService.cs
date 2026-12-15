using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Guanfu.Application.Contracts;
using Guanfu.Documents;
using Guanfu.Domain;

namespace Guanfu.Application.Services;

public sealed record StoredFile(string RelativePath, long SizeBytes);

/// <summary>
/// 文档挂在谁身上：任务 / 迭代版本 / 项目，三者必填其一、也只填一个。
/// 任务自己的文档之外，迭代和项目也能放 —— 「先有迭代再有任务」的流程里，
/// 拆任务之前需求文档就得有地方放。
/// </summary>
public readonly record struct DocumentOwner(Guid? TaskId, Guid? MilestoneId, Guid? ProjectId)
{
    public static DocumentOwner OfTask(Guid taskId) => new(taskId, null, null);

    public static DocumentOwner OfMilestone(Guid milestoneId) => new(null, milestoneId, null);

    public static DocumentOwner OfProject(Guid projectId) => new(null, null, projectId);

    /// <summary>恰好填一个才算数：都不填或填了两个，说不清挂在谁身上。</summary>
    public bool IsValid => new[] { TaskId, MilestoneId, ProjectId }.Count(id => id is not null) == 1;

    /// <summary>实际填着的那个归属的 id（文件按它分目录）。归属无效时为空。</summary>
    public Guid? Id => TaskId ?? MilestoneId ?? ProjectId;
}

/// <summary>文档原件的落盘位置。相对路径相对 数据目录，换机可整体搬迁。</summary>
public interface IDocumentStore
{
    /// <param name="ownerId">挂在谁身上（任务 / 迭代版本 / 项目的 id）—— 只用来分目录。</param>
    Task<StoredFile> SaveAsync(Guid ownerId, string fileName, Stream content, CancellationToken cancellationToken = default);
    string ResolveAbsolutePath(string relativePath);
    bool Exists(string relativePath);
}

public interface IDocumentService
{
    Task<DocumentDto> UploadAsync(
        Guid taskId,
        string fileName,
        Stream content,
        string? kind = null,
        CancellationToken cancellationToken = default);

    /// <summary>把文档挂到任务 / 迭代版本 / 项目上（三选一，见 <see cref="DocumentOwner"/>）。</summary>
    Task<DocumentDto> UploadToAsync(
        DocumentOwner owner,
        string fileName,
        Stream content,
        string? kind = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 批量上传。<b>一个文件失败不影响其它文件</b> ——
    /// 批量导入的价值就在这：一个不允许的扩展名不该把整批打回来。
    /// 成功的进 Uploaded，失败的进 Failed（带文件名与原因）。
    /// </summary>
    Task<DocumentBatchDto> UploadBatchAsync(
        Guid taskId,
        IReadOnlyList<DocumentUploadInput> items,
        CancellationToken cancellationToken = default);

    Task<DocumentBatchDto> UploadBatchToAsync(
        DocumentOwner owner,
        IReadOnlyList<DocumentUploadInput> items,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 列任务自己挂的文档。默认不带收起来（废弃）的 —— 要看得显式给 includeDeprecated。
    /// includeDeprecated 放在 cancellationToken 之后，不破坏按位置传参的老调用。
    /// </summary>
    Task<IReadOnlyList<DocumentDto>> ListAsync(
        Guid taskId,
        CancellationToken cancellationToken = default,
        bool includeDeprecated = false);

    /// <summary>挂在某个迭代版本上的文档（不挂在某个任务上的那一类）。默认不带废弃的。</summary>
    Task<IReadOnlyList<DocumentDto>> ListForMilestoneAsync(
        Guid milestoneId,
        CancellationToken cancellationToken = default,
        bool includeDeprecated = false);

    /// <summary>直接挂在某个项目上的文档（不分迭代的那一类）。默认不带废弃的。</summary>
    Task<IReadOnlyList<DocumentDto>> ListForProjectAsync(
        Guid projectId,
        CancellationToken cancellationToken = default,
        bool includeDeprecated = false);

    /// <summary>
    /// 给 agent 用的「列文档」：按归属筛（任务 / 迭代版本 / 项目，不给就列全部看得见的），
    /// 按文件名筛，有上限。拆任务之前 agent 靠它拿到迭代版本上的需求文档 ——
    /// 那时候任务还不存在，取任务上下文那条路走不通。
    /// </summary>
    /// <param name="owner">挂在谁身上；null（或什么都不填）= 不限。给了两个说不清才拒。</param>
    /// <param name="keyword">文件名包含（不分大小写）；空 = 不限。</param>
    /// <param name="limit">最多列几篇（1 ~ <see cref="MaxListCount"/>）。</param>
    /// <param name="allowedProjectIds">
    /// 只列这些项目里的文档（凭证的项目范围）；null 或空 = 不限。
    /// </param>
    /// <param name="includeDeprecated">true 时连收起来（废弃）的一起列。</param>
    Task<IReadOnlyList<DocumentDto>> ListDocumentsAsync(
        DocumentOwner? owner,
        string? keyword,
        int limit,
        IReadOnlyList<Guid>? allowedProjectIds,
        CancellationToken cancellationToken = default,
        bool includeDeprecated = false);

    Task<DocumentDto?> GetAsync(Guid documentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 把文档收起来（废弃）或者放回来（恢复）。**不是删除**：原件与解析结果都在，
    /// 只是列表、搜索、上下文包、评审包、打包候选默认不再带它。
    /// 状态没变就什么都不做；变了的话，挂在任务上的留一条流水，
    /// 挂在迭代版本 / 项目上的（没有任务可记）由文档自己带着谁、何时、为什么。
    /// 可见性跟着归属走：挂在任务上的只有看得见这个任务的人能动。
    /// </summary>
    Task<DocumentDto> SetDeprecatedAsync(
        Guid documentId,
        bool deprecated,
        string? actor,
        string? reason,
        CancellationToken cancellationToken = default,
        TaskEventSource source = TaskEventSource.Human);

    Task<ParsedDocDto> ParseAsync(Guid documentId, bool force = false, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ParsedOutlineDto>> GetOutlineAsync(Guid documentId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ParsedRevisionDto>> GetRevisionsAsync(Guid documentId, CancellationToken cancellationToken = default);

    /// <summary>列出文档里所有删除线内容——「这份文档里被划掉的东西」。</summary>
    Task<IReadOnlyList<StruckContentDto>> ListStruckAsync(Guid documentId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SearchHitDto>> SearchAsync(Guid documentId, string query, CancellationToken cancellationToken = default);

    /// <summary>
    /// 跨任务搜文档：先比文件名（全量，不碰内容），再对有限篇做内容匹配。
    /// 文档一条查询取回、解析缓存成批读 —— 别在调用方里逐任务、逐文档地各查两次，
    /// 那样一次搜索就是几百条查询。
    /// </summary>
    Task<DocumentSearchResultDto> SearchGlobalAsync(string query, int limit, CancellationToken cancellationToken = default);

    Task<int> IndexPendingAsync(int limit, CancellationToken cancellationToken = default);

    Task<DocumentSearchResultDto> SearchAcrossTasksAsync(
        DocumentSearchScope scope, string query, CancellationToken cancellationToken = default);

    Task<string> GetTextAsync(Guid documentId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ParserCapability>> GetCapabilitiesAsync(CancellationToken cancellationToken = default);
}

public sealed record StruckContentDto(string Text, string Context);

public sealed record SearchHitDto(int BlockIndex, string Kind, string Text);

/// <summary>
/// 一篇文档的搜索结果：文件名命中、内容命中，可以两者都中。
/// 挂在谁身上看 <see cref="Document"/> 里带的三个归属（任务 / 迭代版本 / 项目）。
/// </summary>
public sealed record DocumentSearchHitDto(
    Guid? TaskId,
    DocumentDto Document,
    bool NameMatch,
    IReadOnlyList<SearchHitDto> Hits);

/// <summary>
/// 跨任务搜文档的范围与上限。每一项都是量闸门 —— 内容匹配要真去读解析后的正文，
/// 不设上限就是全库检索。
/// </summary>
public sealed record DocumentSearchScope(
    /// <summary>在哪些任务下找，按这个顺序扫。</summary>
    IReadOnlyList<Guid> TaskIds,
    /// <summary>文件名命中最多收多少条。</summary>
    int MaxNameHits = int.MaxValue,
    /// <summary>内容命中最多收多少条。</summary>
    int MaxContentHits = int.MaxValue,
    /// <summary>最多对多少篇文档做内容匹配。</summary>
    int MaxScanDocuments = int.MaxValue,
    /// <summary>文件名命中 + 内容命中到了这个数，就不再往下做内容匹配。</summary>
    int StopAfter = int.MaxValue,
    /// <summary>把不挂在任务上的文档（挂在迭代版本 / 项目上的那一类）也纳入搜索，排在任务的文档前面。</summary>
    bool IncludeShared = false);

/// <param name="Hits">按扫描顺序排好的命中。</param>
/// <param name="Skipped">有几篇文档读不了（解析失败），没参与内容匹配。</param>
public sealed record DocumentSearchResultDto(
    IReadOnlyList<DocumentSearchHitDto> Hits, int Skipped, int Pending = 0);

public sealed class DocumentService(
    IAppDbContext db,
    IDocumentParserRegistry registry,
    IDocumentStore store,
    IClock clock,
    ICurrentMemberScope? currentMember = null,
    IAgentSessionAccessor? agentSessions = null) : IDocumentService
{
    /// <summary>一次批量上传的文件数上限。</summary>
    private const int MaxBatchFiles = 50;

    /// <summary>搜索时解析缓存每批读多少篇。批太大就得把几百篇的正文同时握在内存里。</summary>
    private const int ParseCacheChunkSize = 25;

    // 正文索引的文本结构有变化时递增。旧文档会从已有解析缓存或原件回填。
    // 第 2 版：表格的表头与单元格进了索引（以前只收标题与段落，xlsx 整篇搜不到）。
    private const int CurrentSearchIndexVersion = 2;

    private static readonly JsonSerializerOptions JsonOptions = GuanfuJson.Options;

    /// <summary>
    /// 允许上传的扩展名。
    ///
    /// 以前什么都能传 —— 上传是外部输入口，agent 传什么都照收，
    /// 白名单一收紧，存一堆没人能解析的东西就进不来了。
    ///
    /// 覆盖两类：能解析的文档（md/docx/pdf/xlsx/txt/diff/patch/json/html/csv）
    /// 与需要留档但没法解析的二进制（图片、压缩包、旧版 .xls）。
    /// </summary>
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // 文档
        ".md", ".markdown", ".mdown", ".mkd",
        ".docx",
        ".pdf",
        // 表格：.xlsx 能解析成结构化表格；旧版 .xls 只留档（解析结果里会说清为什么没内容）
        ".xlsx", ".xls",
        ".txt", ".log", ".text",
        ".diff", ".patch",
        ".json",
        ".html", ".htm",
        ".csv",
        // 图片（截图类产物）
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp",
        // 其它留档
        ".zip",

        // 交付脚本：SQL 是最常见的一类（要发给项管去生产环境执行），
        // 别的脚本也照收 —— 它们本来就是「要交付出去的东西」。
        ".sql", ".tsql", ".psql",
        ".sh", ".bash", ".zsh", ".bat", ".cmd", ".ps1",
        ".py", ".rb", ".pl", ".js", ".mjs", ".ts"
    };

    /// <summary>扩展名是否在白名单里。没扩展名的文件一律拒 —— 判不出来的东西不该进来。</summary>
    internal static bool IsExtensionAllowed(string fileName)
    {
        var extension = Path.GetExtension(fileName);
        return !string.IsNullOrEmpty(extension) && AllowedExtensions.Contains(extension);
    }

    /// <summary>
    /// 从文件名猜文档类别。界面、REST、MCP 共用这一份 ——
    /// 分类是给人看的标签，各处自己写一套就会互相打架。
    /// </summary>
    public static string GuessKind(string fileName) => Path.GetFileName(fileName).ToLowerInvariant() switch
    {
        var n when n.Contains("prd") || n.Contains("需求") => DocumentKinds.Prd,
        var n when n.Contains("test") || n.Contains("用例") => DocumentKinds.TestCase,
        var n when n.Contains("api") || n.Contains("接口") => DocumentKinds.ApiDoc,
        // 交付物：脚本、发布说明、配置 —— 要随版本发出去的东西
        var n when n.Contains("交付")
            || n.Contains("deliver")
            || n.Contains("发布")
            || n.Contains("release")
            || n.Contains("deploy")
            || n.Contains("上线")
            || n.Contains("脚本")
            || n.Contains("script")
            || n.EndsWith(".sql")
            => DocumentKinds.Delivery,
        _ => DocumentKinds.Other
    };

    private static void EnsureExtensionAllowed(string fileName)
    {
        if (IsExtensionAllowed(fileName))
        {
            return;
        }

        var extension = Path.GetExtension(fileName);
        var shown = string.IsNullOrEmpty(extension) ? "(无扩展名)" : extension;

        throw new GuanfuException(
            $"不支持的文件类型: {shown}。允许的类型: {string.Join("、", AllowedExtensions.OrderBy(e => e))}");
    }

    public Task<DocumentDto> UploadAsync(
        Guid taskId,
        string fileName,
        Stream content,
        string? kind = null,
        CancellationToken cancellationToken = default)
        => UploadToAsync(DocumentOwner.OfTask(taskId), fileName, content, kind, cancellationToken);

    public async Task<DocumentDto> UploadToAsync(
        DocumentOwner owner,
        string fileName,
        Stream content,
        string? kind = null,
        CancellationToken cancellationToken = default)
    {
        var ownerId = await EnsureOwnerExistsAsync(owner, cancellationToken);

        var safeName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(safeName))
        {
            throw new GuanfuException("文件名不能为空。");
        }

        EnsureExtensionAllowed(safeName);

        var stored = await store.SaveAsync(ownerId, safeName, content, cancellationToken);
        var format = DetectFormat(safeName);

        var document = new Document
        {
            TaskId = owner.TaskId,
            MilestoneId = owner.MilestoneId,
            ProjectId = owner.ProjectId,
            FileName = safeName,
            StoredPath = stored.RelativePath,
            SizeBytes = stored.SizeBytes,
            ContentType = GuessContentType(safeName),
            Format = format,
            // 没指定类别就按文件名猜 —— 界面、REST、MCP 共用这一份，
            // 不然同一份文档从哪进来就带着不同的类别
            Kind = string.IsNullOrWhiteSpace(kind) ? GuessKind(safeName) : kind.Trim(),
            UploadedAt = clock.UtcNow
        };

        db.Documents.Add(document);
        await db.SaveChangesAsync(cancellationToken);

        // 入库即格式化：立刻解析并把带语义标记的结果（~~废弃~~ / ==强调==）缓存下来。
        // doc_upload / 界面上传之后，doc_get_text、搜索、上下文包这些下游入口立刻读到带标记的文本，
        // 不用等后台回填，也不靠「文档里刚好没有删除线」这种运气。
        // 解析失败不拦上传：原件已经留档，错误留给解析接口/后台回填去报。
        await TryParseOnIngestAsync(document.Id, cancellationToken);

        return TaskService.ToDocumentDto(document);
    }

    private async Task TryParseOnIngestAsync(Guid documentId, CancellationToken cancellationToken)
    {
        try
        {
            await ParseAsync(documentId, force: false, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // 解析器抛出来的意外异常：上传照常成功（文档还在，搜索索引待后台回填重试）
        }
    }

    /// <summary>
    /// 归属得真有这个人（任务 / 迭代版本 / 项目），而且它的项目没归档 ——
    /// 人已经不看了的项目，不该再往里放东西（与建任务同一个口径）。
    /// 返回实际填着的那个 id，文件按它分目录。
    /// </summary>
    private async Task<Guid> EnsureOwnerExistsAsync(DocumentOwner owner, CancellationToken cancellationToken)
    {
        if (!owner.IsValid)
        {
            throw new GuanfuException(
                "文档得挂在任务、迭代版本或项目三者之一上：taskId / milestoneId / projectId 恰好给一个。");
        }

        if (owner.TaskId is { } taskId)
        {
            var task = await db.Tasks.AsNoTracking()
                .Where(t => t.Id == taskId)
                .Select(t => new { t.Id, Archived = db.Projects.Any(p => p.Id == t.ProjectId && p.IsArchived) })
                .FirstOrDefaultAsync(cancellationToken);

            if (task is null)
            {
                throw new NotFoundException("任务", taskId);
            }

            return EnsureNotArchived(taskId, task.Archived, "这个任务所在的项目");
        }

        if (owner.MilestoneId is { } milestoneId)
        {
            var milestone = await db.Milestones.AsNoTracking()
                .Where(m => m.Id == milestoneId)
                .Select(m => new { m.Id, Archived = db.Projects.Any(p => p.Id == m.ProjectId && p.IsArchived) })
                .FirstOrDefaultAsync(cancellationToken);

            if (milestone is null)
            {
                throw new NotFoundException("里程碑", milestoneId);
            }

            return EnsureNotArchived(milestoneId, milestone.Archived, "这个迭代版本所在的项目");
        }

        var project = await db.Projects.AsNoTracking()
            .Where(p => p.Id == owner.ProjectId)
            .Select(p => new { p.Id, p.IsArchived })
            .FirstOrDefaultAsync(cancellationToken);

        if (project is null)
        {
            throw new NotFoundException("项目", owner.ProjectId!.Value);
        }

        return EnsureNotArchived(project.Id, project.IsArchived, "这个项目");
    }

    private static Guid EnsureNotArchived(Guid ownerId, bool archived, string what)
    {
        if (archived)
        {
            throw new GuanfuException($"{what}已归档 —— 先取消归档，再往里传文档。");
        }

        return ownerId;
    }

    public Task<DocumentBatchDto> UploadBatchAsync(
        Guid taskId,
        IReadOnlyList<DocumentUploadInput> items,
        CancellationToken cancellationToken = default)
        => UploadBatchToAsync(DocumentOwner.OfTask(taskId), items, cancellationToken);

    public async Task<DocumentBatchDto> UploadBatchToAsync(
        DocumentOwner owner,
        IReadOnlyList<DocumentUploadInput> items,
        CancellationToken cancellationToken = default)
    {
        if (items.Count == 0)
        {
            return new DocumentBatchDto([], []);
        }

        if (items.Count > MaxBatchFiles)
        {
            throw new GuanfuException($"一次最多上传 {MaxBatchFiles} 个文件，收到 {items.Count} 个。");
        }

        // 整批先验一次归属（都不对就别白循环了）；单个文件的失败照旧不牵连其它的
        await EnsureOwnerExistsAsync(owner, cancellationToken);

        var uploaded = new List<DocumentDto>();
        var failed = new List<DocumentBatchFailureDto>();

        foreach (var item in items)
        {
            try
            {
                uploaded.Add(await UploadToAsync(owner, item.FileName, item.Content, item.Kind, cancellationToken));
            }
            catch (Exception ex)
            {
                // 一个文件不行不该把整批打回来 —— 批量导入的价值就在这
                failed.Add(new DocumentBatchFailureDto(
                    Path.GetFileName(item.FileName) is { Length: > 0 } safe ? safe : item.FileName,
                    ex.Message));
            }
        }

        return new DocumentBatchDto(uploaded, failed);
    }

    public Task<IReadOnlyList<DocumentDto>> ListAsync(
        Guid taskId,
        CancellationToken cancellationToken = default,
        bool includeDeprecated = false)
        => ListOwnedByAsync(d => d.TaskId == taskId, cancellationToken, includeDeprecated);

    /// <summary>「列文档」一次最多列几篇 —— 列表接口必须有上限（AGENTS.md 规矩 31）。</summary>
    public const int MaxListCount = 500;

    public async Task<IReadOnlyList<DocumentDto>> ListDocumentsAsync(
        DocumentOwner? owner,
        string? keyword,
        int limit,
        IReadOnlyList<Guid>? allowedProjectIds,
        CancellationToken cancellationToken = default,
        bool includeDeprecated = false)
    {
        if (limit is < 1 or > MaxListCount)
        {
            throw new GuanfuException($"limit 必须在 1~{MaxListCount} 之间，收到 {limit}。");
        }

        // 列文档不要求挂在谁身上：什么都不给就是不限；给了两个说不清才拒
        var target = owner is { IsValid: true } ? owner : null;

        if (owner is { IsValid: false, Id: not null })
        {
            throw new GuanfuException(
                "文档得挂在任务、迭代版本或项目三者之一上：taskId / milestoneId / projectId 恰好给一个。");
        }

        var query = VisibleDocuments().AsNoTracking();

        if (!includeDeprecated)
        {
            query = query.NotDeprecated();
        }

        if (target is { } owned)
        {
            query = owned.TaskId is { } taskId ? query.Where(d => d.TaskId == taskId)
                : owned.MilestoneId is { } milestoneId ? query.Where(d => d.MilestoneId == milestoneId)
                : query.Where(d => d.ProjectId == owned.ProjectId);
        }
        else if (allowedProjectIds is { Count: > 0 })
        {
            // 凭证只授权了几个项目：三层的归属都要按**实际所属的项目**滤 ——
            // 挂在任务 / 迭代上的文档，项目要从它们的主人那里问出来
            query = query.Where(d =>
                (d.ProjectId != null && allowedProjectIds.Contains(d.ProjectId.Value))
                || (d.MilestoneId != null && db.Milestones.Any(m =>
                    m.Id == d.MilestoneId && allowedProjectIds.Contains(m.ProjectId)))
                || (d.TaskId != null && db.Tasks.Any(t =>
                    t.Id == d.TaskId && allowedProjectIds.Contains(t.ProjectId))));
        }

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            // 两边都转小写再比（与任务搜索同一个写法）：数据库里的「包含」是区分大小写的，
            // agent 搜 prd 得找得到 PRD-架构.md
            var name = keyword.Trim().ToLowerInvariant();
            query = query.Where(d => d.FileName.ToLower().Contains(name));
        }

        // 直接挂在项目上的排最前，其次迭代版本上的，最后任务自己的 —— 越共用越靠前；
        // 同一层里新传的在前（找「刚放上去的需求文档」不用翻到底）
        var documents = await query
            .OrderBy(d => d.ProjectId != null ? 0 : d.MilestoneId != null ? 1 : 2)
            .ThenByDescending(d => d.UploadedAt)
            .Take(limit)
            .ToListAsync(cancellationToken);

        return documents.Select(TaskService.ToDocumentDto).ToList();
    }

    public Task<IReadOnlyList<DocumentDto>> ListForMilestoneAsync(
        Guid milestoneId,
        CancellationToken cancellationToken = default,
        bool includeDeprecated = false)
        => ListOwnedByAsync(d => d.MilestoneId == milestoneId, cancellationToken, includeDeprecated);

    public Task<IReadOnlyList<DocumentDto>> ListForProjectAsync(
        Guid projectId,
        CancellationToken cancellationToken = default,
        bool includeDeprecated = false)
        => ListOwnedByAsync(d => d.ProjectId == projectId, cancellationToken, includeDeprecated);

    private async Task<IReadOnlyList<DocumentDto>> ListOwnedByAsync(
        Expression<Func<Document, bool>> ownedBy,
        CancellationToken cancellationToken,
        bool includeDeprecated = false)
    {
        var rows = VisibleDocuments()
            .AsNoTracking()
            .Where(ownedBy);

        if (!includeDeprecated)
        {
            rows = rows.NotDeprecated();
        }

        var documents = await rows
            .OrderBy(d => d.UploadedAt)
            .ToListAsync(cancellationToken);
        return documents.Select(TaskService.ToDocumentDto).ToList();
    }

    public async Task<DocumentDto?> GetAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        var document = await VisibleDocuments()
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == documentId, cancellationToken);

        return document is null ? null : TaskService.ToDocumentDto(document);
    }

    public async Task<DocumentDto> SetDeprecatedAsync(
        Guid documentId,
        bool deprecated,
        string? actor,
        string? reason,
        CancellationToken cancellationToken = default,
        TaskEventSource source = TaskEventSource.Human)
    {
        reason = DeprecationRules.NormalizeReason(reason);

        await using var transaction = await db.BeginWriteTransactionAsync(cancellationToken);
        var current = await VisibleDocuments().AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == documentId, cancellationToken)
            ?? throw new NotFoundException("文档", documentId);

        if (current.IsDeprecated == deprecated)
        {
            // 状态没变就别留一笔 —— 账上全是「废弃了一个已经废弃的」没人看得下去
            return TaskService.ToDocumentDto(current);
        }

        // 改动写回跟踪的那份之前先从库里重读一遍（与改产物同一个道理，见 ArtifactService.UpdateAsync）：
        // 电路级 DbContext 里可能还留着一份读过的旧值
        var document = await db.Documents.SingleAsync(d => d.Id == documentId, cancellationToken);
        await db.Documents.Entry(document).ReloadAsync(cancellationToken);

        var now = clock.UtcNow;
        // 人做的记「human」；agent 做的按凭证 → 自报 → 请求头的口径（LedgerActor）
        var who = source == TaskEventSource.Human
            ? (string.IsNullOrWhiteSpace(actor) ? "human" : actor.Trim())
            : LedgerActor.Resolve(agentSessions, actor);

        document.IsDeprecated = deprecated;
        // 恢复之后这三样清空：标记不在了，「谁废弃的」也就不该再挂在它身上
        document.DeprecatedAt = deprecated ? now : null;
        document.DeprecatedBy = deprecated ? who : null;
        document.DeprecatedReason = deprecated ? reason : null;

        // 挂在任务上的留一条流水；挂在迭代版本 / 项目上的没有任务可记，
        // 谁、何时、为什么由文档自己带着（上面三列）
        if (document.TaskId is { } taskId)
        {
            var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == taskId, cancellationToken)
                       ?? throw new NotFoundException("任务", taskId);
            task.UpdatedAt = now;
            task.LastActivityAt = now;

            db.StatusEvents.Add(new StatusEvent
            {
                TaskId = taskId,
                FromStatus = null,
                ToStatus = null,
                Source = source,
                Actor = who,
                Note = deprecated
                    ? $"废弃了文档「{document.FileName}」" + (reason is null ? string.Empty : $"：{reason}")
                    : $"恢复了文档「{document.FileName}」",
                EventType = deprecated ? TaskEventTypes.DocumentDeprecated : TaskEventTypes.DocumentRestored,
                Payload = GuanfuJson.Serialize(new
                {
                    documentId = document.Id,
                    fileName = document.FileName,
                    deprecated,
                    reason,
                    actor = who
                }),
                CreatedAt = now
            });
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return TaskService.ToDocumentDto(document);
    }

    private IQueryable<Document> VisibleDocuments()
    {
        if (currentMember?.Current is not { IsAdmin: false } scope)
        {
            return db.Documents;
        }

        var taskIds = db.Tasks.VisibleTo(scope).Select(task => task.Id);

        // 挂在任务上的跟着任务走（普通成员只看得到自己的活）；
        // 挂在迭代版本 / 项目上的是这一层共用的（需求文档、架构说明），谁都看得见
        return db.Documents.Where(document => document.TaskId == null
                                               || taskIds.Contains(document.TaskId.Value));
    }

    public async Task<ParsedDocDto> ParseAsync(
        Guid documentId,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        var document = await VisibleDocuments().FirstOrDefaultAsync(d => d.Id == documentId, cancellationToken)
                       ?? throw new NotFoundException("文档", documentId);

        var parser = registry.Resolve(document.FileName);

        if (!force)
        {
            // 缓存按 (文档, 解析器版本) 命中：解析语义一改，版本号一涨，旧缓存自然失效
            var cached = await db.DocumentParses
                .AsNoTracking()
                .Where(p => p.DocumentId == documentId && p.ParserVersion == parser.ParserVersion)
                .OrderByDescending(p => p.ParsedAt)
                .FirstOrDefaultAsync(cancellationToken);

            if (cached is not null)
            {
                var deserialized = JsonSerializer.Deserialize<ParsedDocDto>(cached.Json, JsonOptions);
                if (deserialized is not null)
                {
                    if (document.SearchIndexVersion != CurrentSearchIndexVersion)
                    {
                        SetSearchIndex(document, deserialized, document.ParseError);
                        await db.SaveChangesAsync(cancellationToken);
                    }
                    return deserialized;
                }
            }
        }

        var absolutePath = store.ResolveAbsolutePath(document.StoredPath);
        ParsedDocDto parsed;
        string? error = null;
        try
        {
            await using var stream = File.OpenRead(absolutePath);
            parsed = await parser.ParseAsync(stream, document.FileName, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            error = ex.Message;
            parsed = new ParsedDocDto(
                document.FileName,
                document.Format.ToString(),
                [],
                [],
                [],
                string.Empty);
        }

        db.DocumentParses.Add(new DocumentParse
        {
            DocumentId = documentId,
            Format = document.Format,
            ParserVersion = parser.ParserVersion,
            Json = JsonSerializer.Serialize(parsed, JsonOptions),
            ParsedAt = clock.UtcNow
        });

        // 解析器自己兜住的失败（损坏的 docx / pdf）通过 parsed.Error 报上来
        document.Parsed = error is null && parsed.Error is null;
        document.ParseError = error ?? parsed.Error;
        SetSearchIndex(document, parsed, document.ParseError);
        await db.SaveChangesAsync(cancellationToken);

        return parsed;
    }

    public async Task<IReadOnlyList<ParsedOutlineDto>> GetOutlineAsync(
        Guid documentId,
        CancellationToken cancellationToken = default)
    {
        var parsed = await ParseAsync(documentId, false, cancellationToken);
        return parsed.Outline;
    }

    public async Task<IReadOnlyList<ParsedRevisionDto>> GetRevisionsAsync(
        Guid documentId,
        CancellationToken cancellationToken = default)
    {
        var parsed = await ParseAsync(documentId, false, cancellationToken);
        return parsed.Revisions;
    }

    public async Task<IReadOnlyList<StruckContentDto>> ListStruckAsync(
        Guid documentId,
        CancellationToken cancellationToken = default)
    {
        var parsed = await ParseAsync(documentId, false, cancellationToken);
        var results = new List<StruckContentDto>();

        void Walk(IReadOnlyList<ParsedBlockDto> blocks)
        {
            foreach (var block in blocks)
            {
                foreach (var inline in block.Inlines ?? [])
                {
                    if (inline.Strike && !string.IsNullOrWhiteSpace(inline.Text))
                    {
                        results.Add(new StruckContentDto(inline.Text, block.Kind));
                    }
                }

                if (block.Children is not null)
                {
                    Walk(block.Children);
                }
            }
        }

        Walk(parsed.Blocks);
        return results;
    }

    public async Task<IReadOnlyList<SearchHitDto>> SearchAsync(
        Guid documentId,
        string query,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var parsed = await ParseAsync(documentId, false, cancellationToken);
        return FindHits(parsed, query.Trim());
    }

    private static void SetSearchIndex(Document document, ParsedDocDto parsed, string? error)
    {
        document.SearchText = error is null && parsed.Error is null
            ? string.Join('\u001f', parsed.Blocks.Select(Flatten)).ToLowerInvariant()
            : null;
        document.SearchIndexVersion = CurrentSearchIndexVersion;
    }

    private static IQueryable<Document> PendingIndex(IQueryable<Document> documents) =>
        documents.Where(document => document.SearchIndexVersion == null ||
            document.SearchIndexVersion != CurrentSearchIndexVersion);

    public async Task<int> IndexPendingAsync(int limit, CancellationToken cancellationToken = default)
    {
        var ids = await PendingIndex(VisibleDocuments().AsNoTracking())
            .OrderBy(document => document.UploadedAt).ThenBy(document => document.Id)
            .Select(document => document.Id).Take(Math.Clamp(limit, 1, 100)).ToListAsync(cancellationToken);
        foreach (var id in ids)
        {
            try
            {
                await ParseAsync(id, cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (NotFoundException)
            {
                // 等待回填时归属已删除。
            }
            catch (Exception ex)
            {
                // 单篇读不了不拖住整批：标成「这一版索引里没有正文」，队列接着走下一篇。
                // 以前只认得四种异常，解析器抛出的别的异常（NotSupported、Argument…）会让
                // 整批中断 —— 后台作业下一轮又从同一篇排头开始，等于永远卡在这一篇上。
                var message = ex.Message;
                await PendingIndex(VisibleDocuments()).Where(document => document.Id == id)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(document => document.SearchIndexVersion, (int?)CurrentSearchIndexVersion)
                        .SetProperty(document => document.SearchText, (string?)null)
                        .SetProperty(document => document.ParseError, message), cancellationToken);
            }
        }
        return ids.Count;
    }

    public async Task<DocumentSearchResultDto> SearchGlobalAsync(
        string query, int limit, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return new DocumentSearchResultDto([], 0);
        }

        var keyword = query.Trim();
        var match = keyword.ToLowerInvariant();
        // 搜的是「还在的东西」：收起来（废弃）的不搜出来 —— 要看它去文档页签开「显示已废弃」
        var visible = VisibleDocuments().AsNoTracking().NotDeprecated();

        // 文件名在内存里比：SQLite 的 lower() 只折叠 ASCII，中文与带重音的字母
        // 大小写就退化了（`Ünïcode.md` 搜 `ünïcode` 搜不到）。文件名短，投影出来比不贵。
        // 正文仍走 SQL —— 索引文本入库时已经按 invariant 小写过，子串匹配是纯字节比较，
        // 不依赖 SQLite 的大小写折叠。
        var candidates = await visible
            .Select(document => new
            {
                document.Id, document.FileName, document.ProjectId, document.MilestoneId, document.UploadedAt
            })
            .ToListAsync(cancellationToken);
        var bodyIds = await visible
            .Where(document => document.SearchIndexVersion == CurrentSearchIndexVersion &&
                document.SearchText != null && document.SearchText.Contains(match))
            .Select(document => document.Id)
            .ToListAsync(cancellationToken);
        var bodySet = bodyIds.ToHashSet();

        var found = candidates
            .Select(document => new
            {
                document.Id,
                document.ProjectId,
                document.MilestoneId,
                document.UploadedAt,
                NameMatch = document.FileName.Contains(keyword, StringComparison.OrdinalIgnoreCase),
                BodyMatch = bodySet.Contains(document.Id)
            })
            .Where(row => row.NameMatch || row.BodyMatch)
            .OrderByDescending(row => row.NameMatch)
            .ThenBy(row => row.ProjectId != null ? 0 : row.MilestoneId != null ? 1 : 2)
            .ThenByDescending(row => row.UploadedAt)
            .ThenBy(row => row.Id)
            .Take(Math.Clamp(limit, 1, 100)).ToList();

        var ids = found.Select(row => row.Id).ToArray();
        var documents = await visible.Where(document => ids.Contains(document.Id))
            .Select(document => new Document
            {
                Id = document.Id, TaskId = document.TaskId, MilestoneId = document.MilestoneId, ProjectId = document.ProjectId,
                FileName = document.FileName, StoredPath = document.StoredPath, SizeBytes = document.SizeBytes, Kind = document.Kind, Format = document.Format,
                UploadedAt = document.UploadedAt, Parsed = document.Parsed, ParseError = document.ParseError
            }).ToDictionaryAsync(document => document.Id, cancellationToken);
        var parsed = await LoadCachedParsesAsync(found.Where(row => row.BodyMatch && documents.ContainsKey(row.Id))
            .Select(row => documents[row.Id]).ToList(), cancellationToken);
        var hits = found.Where(row => documents.ContainsKey(row.Id)).Select(row =>
        {
            var document = documents[row.Id];
            var excerpts = parsed.TryGetValue(row.Id, out var body) ? FindHits(body, keyword) : [];
            return new DocumentSearchHitDto(document.TaskId, TaskService.ToDocumentDto(document), row.NameMatch, excerpts);
        }).ToList();

        var pending = await PendingIndex(visible).CountAsync(cancellationToken);
        var skipped = await visible.CountAsync(document => document.SearchIndexVersion == CurrentSearchIndexVersion &&
            document.SearchText == null, cancellationToken);
        return new DocumentSearchResultDto(hits, skipped, pending);
    }

    public async Task<DocumentSearchResultDto> SearchAcrossTasksAsync(
        DocumentSearchScope scope,
        string query,
        CancellationToken cancellationToken = default)
    {
        if ((scope.TaskIds.Count == 0 && !scope.IncludeShared) || string.IsNullOrWhiteSpace(query))
        {
            return new DocumentSearchResultDto([], 0);
        }

        var keyword = query.Trim();

        // 一条查询把这些归属下看得见的文档全取回来，再按归属顺序、上传顺序排好
        // （ThenBy 是稳定排序：同一归属里保持着查询带回来的上传顺序）。
        // 直接挂在项目上的排最前，其次迭代版本的，最后任务自己的 —— 越共用越靠前。
        var documents = await VisibleDocuments()
            .AsNoTracking()
            .NotDeprecated()
            .Where(d => (d.TaskId == null && scope.IncludeShared)
                        || (d.TaskId != null && scope.TaskIds.Contains(d.TaskId.Value)))
            .OrderBy(d => d.UploadedAt)
            .ToListAsync(cancellationToken);

        var taskOrder = new Dictionary<Guid, int>();
        for (var i = 0; i < scope.TaskIds.Count; i++)
        {
            taskOrder[scope.TaskIds[i]] = i;
        }

        var ordered = documents
            .OrderBy(d => d.ProjectId != null ? 0 : d.MilestoneId != null ? 1 : 2)
            .ThenBy(d => d.TaskId is { } taskId ? taskOrder.GetValueOrDefault(taskId, int.MaxValue) : 0)
            .ToList();

        var position = new Dictionary<Guid, int>();
        for (var i = 0; i < ordered.Count; i++)
        {
            position[ordered[i].Id] = i;
        }

        var byId = new Dictionary<Guid, DocumentSearchHitDto>();

        // 第一遍：文件名。不碰文档内容，全量比。
        var nameHits = 0;
        foreach (var document in ordered)
        {
            if (nameHits >= scope.MaxNameHits)
            {
                break;
            }

            if (document.FileName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                byId[document.Id] = new DocumentSearchHitDto(document.TaskId, TaskService.ToDocumentDto(document), true, []);
                nameHits++;
            }
        }

        // 第二遍：内容。只对前面有限篇做，解析缓存成批读。
        var contentHits = 0;
        var skipped = 0;

        foreach (var chunk in ordered.Take(scope.MaxScanDocuments).Chunk(ParseCacheChunkSize))
        {
            if (contentHits >= scope.MaxContentHits || byId.Count >= scope.StopAfter)
            {
                break;
            }

            var cache = await LoadCachedParsesAsync(chunk, cancellationToken);

            foreach (var document in chunk)
            {
                if (contentHits >= scope.MaxContentHits || byId.Count >= scope.StopAfter)
                {
                    break;
                }

                IReadOnlyList<SearchHitDto> found;

                if (cache.TryGetValue(document.Id, out var parsed))
                {
                    found = FindHits(parsed, keyword);
                }
                else
                {
                    // 从没解析过、或解析器换了版本：退回单篇搜索 ——
                    // 它会解析并写下缓存，下次就走上面成批读的那条路。
                    try
                    {
                        found = await SearchAsync(document.Id, keyword, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        // 单个文档读不了（比如原件丢了）不拖垮整组搜索
                        skipped++;
                        continue;
                    }
                }

                if (found.Count == 0)
                {
                    continue;
                }

                contentHits++;

                byId[document.Id] = byId.TryGetValue(document.Id, out var named)
                    ? named with { Hits = found }
                    : new DocumentSearchHitDto(document.TaskId, TaskService.ToDocumentDto(document), false, found);
            }
        }

        var hits = byId.Values
            .OrderBy(h => position[h.Document.Id])
            .ToList();

        return new DocumentSearchResultDto(hits, skipped);
    }

    /// <summary>
    /// 成批取回这些文档的解析缓存：只认「当前解析器版本里最新的那一行」。
    /// 分两条查询 —— 先只取小列挑出每篇该用哪一行，再按行取正文。
    /// 直接按文档把正文全拉回来的话，解析器升级之前留下的旧版本也会跟着来。
    /// </summary>
    private async Task<Dictionary<Guid, ParsedDocDto>> LoadCachedParsesAsync(
        IReadOnlyList<Document> documents,
        CancellationToken cancellationToken)
    {
        var ids = documents.Select(d => d.Id).ToList();
        var versionOf = documents.ToDictionary(d => d.Id, d => registry.Resolve(d.FileName).ParserVersion);

        var rows = await db.DocumentParses
            .AsNoTracking()
            .Where(p => ids.Contains(p.DocumentId))
            .Select(p => new { p.Id, p.DocumentId, p.ParserVersion, p.ParsedAt })
            .ToListAsync(cancellationToken);

        var latest = new Dictionary<Guid, (Guid RowId, DateTimeOffset ParsedAt)>();
        foreach (var row in rows)
        {
            if (row.ParserVersion != versionOf[row.DocumentId])
            {
                continue;
            }

            if (!latest.TryGetValue(row.DocumentId, out var current) || row.ParsedAt > current.ParsedAt)
            {
                latest[row.DocumentId] = (row.Id, row.ParsedAt);
            }
        }

        if (latest.Count == 0)
        {
            return [];
        }

        var documentOfRow = latest.ToDictionary(pair => pair.Value.RowId, pair => pair.Key);
        var rowIds = latest.Values.Select(row => row.RowId).ToList();

        var bodies = await db.DocumentParses
            .AsNoTracking()
            .Where(p => rowIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Json })
            .ToListAsync(cancellationToken);

        var cache = new Dictionary<Guid, ParsedDocDto>();
        foreach (var body in bodies)
        {
            var parsed = JsonSerializer.Deserialize<ParsedDocDto>(body.Json, JsonOptions);
            if (parsed is not null)
            {
                cache[documentOfRow[body.Id]] = parsed;
            }
        }

        return cache;
    }

    private static IReadOnlyList<SearchHitDto> FindHits(ParsedDocDto parsed, string keyword)
    {
        var hits = new List<SearchHitDto>();

        for (var i = 0; i < parsed.Blocks.Count; i++)
        {
            var block = parsed.Blocks[i];
            var text = Flatten(block);
            if (text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                hits.Add(new SearchHitDto(i, block.Kind, Truncate(text, 400)));
            }
        }

        return hits;
    }

    public async Task<string> GetTextAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        var parsed = await ParseAsync(documentId, false, cancellationToken);
        return parsed.PlainText;
    }

    public Task<IReadOnlyList<ParserCapability>> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(registry.Capabilities());

    private static string Flatten(ParsedBlockDto block)
    {
        var parts = new List<string>();
        if (block.Text is not null)
        {
            parts.Add(block.Text);
        }

        if (block.Inlines is not null)
        {
            parts.AddRange(block.Inlines.Select(i => i.Text));
        }

        // 表头与单元格都要进索引：xlsx 的正文整篇都在表格里，不收的话这篇文档对搜索不可见；
        // Markdown / DOCX 的表格以前也只有标题那几个字搜得到。
        if (block.Headers is not null)
        {
            parts.AddRange(block.Headers);
        }

        if (block.Rows is not null)
        {
            parts.AddRange(block.Rows.SelectMany(row => row).SelectMany(cell => cell).Select(i => i.Text));
        }

        if (block.Children is not null)
        {
            foreach (var child in block.Children)
            {
                parts.Add(Flatten(child));
            }
        }

        return string.Join(" ", parts);
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    internal static DocFormat DetectFormat(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".md" or ".markdown" or ".mdown" or ".mkd" => DocFormat.Markdown,
        ".docx" => DocFormat.Docx,
        ".xlsx" or ".xls" => DocFormat.Spreadsheet,
        ".pdf" => DocFormat.Pdf,
        ".diff" or ".patch" => DocFormat.UnifiedDiff,
        ".json" => DocFormat.Json,
        ".html" or ".htm" => DocFormat.Html,
        ".txt" or ".text" or ".log" => DocFormat.PlainText,
        _ => DocFormat.Unknown
    };

    private static string GuessContentType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".md" or ".markdown" => "text/markdown",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".xls" => "application/vnd.ms-excel",
        ".pdf" => "application/pdf",
        ".json" => "application/json",
        ".html" or ".htm" => "text/html",
        ".txt" or ".text" => "text/plain",
        ".diff" or ".patch" => "text/x-diff",
        _ => "application/octet-stream"
    };
}
