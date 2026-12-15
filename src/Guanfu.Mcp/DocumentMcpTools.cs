using System.ComponentModel;
using ModelContextProtocol.Server;
using Guanfu.Application.Contracts;
using Guanfu.Domain;
using Guanfu.Application.Services;
using Guanfu.Documents;

namespace Guanfu.Mcp;

/// <summary>批量上传里的一个文件。文本用 Content，二进制用 ContentBase64。</summary>
public sealed record DocUploadItem(
    string FileName,
    string? Content = null,
    string? ContentBase64 = null,
    string? Kind = null);

/// <summary>批量上传里失败的一个文件 —— 带文件名与原因，agent 才知道该补哪一个。</summary>
public sealed record DocUploadFailure(string FileName, string Error);

/// <summary>
/// 文档上传结果。ok=false 时 error 给出原因，不抛异常（MCP 会把异常吞成泛化信息）。
///
/// 形状是**固定的**：Documents 始终是成功清单（一个都没有就是空数组），
/// Document 始终是清单里的第一个（一个都没传上去才是 null）。
/// 以前单文件只给 document、多文件把 document 置空 —— 脚本得先判断形状才能取值，
/// 批量上传一次就踩一次。现在两个字段永远都在，读哪个都不会踩空。
/// Failures 是失败的文件（一个不行不牵连其它的）。
/// </summary>
public sealed record DocUploadToolResult(
    bool Ok,
    DocumentDto? Document,
    string? Error = null,
    IReadOnlyList<DocumentDto>? Documents = null,
    IReadOnlyList<DocUploadFailure>? Failures = null);

/// <summary>
/// 文档解析结果。
///
/// 返回裸字符串的话 agent 分不出「解析成功但文档是空的」和「解析失败了」——
/// 失败的空文档会被当成「需求里什么都没写」，然后基于空内容往下编。
/// </summary>
public sealed record DocParseToolResult(
    bool Ok,
    ParsedDocDto? Document,
    string? Error = null);

/// <summary>文档纯文本结果。</summary>
public sealed record DocTextToolResult(
    bool Ok,
    string? Text,
    string? Error = null);

/// <summary>
/// 「列文档」的结果。ok=false 时 error 给出原因（归属给得不对、上限越界），不抛异常。
/// </summary>
public sealed record DocListToolResult(
    bool Ok,
    IReadOnlyList<DocumentDto>? Documents,
    string? Error = null);

/// <summary>
/// 废弃 / 恢复文档的结果。ok=true 时 document 是最新的文档（带着 isDeprecated）；
/// 失败时 ok=false、error 给出原因，不抛异常（MCP 会把异常吞成一句泛化信息）。
/// </summary>
public sealed record DocDeprecateToolResult(
    bool Ok,
    DocumentDto? Document,
    string? Error = null);

/// <summary>
/// 文档解读 MCP 工具。核心价值是把「删除线」和「修订（补丁）」这类语义还原出来，
/// 让 agent 知道哪些内容已被废弃、谁在什么时候改了什么。
/// </summary>
[McpServerToolType]
public sealed class DocumentMcpTools(
    IDocumentService docs,
    ILocalFileAccess? localFiles = null,
    IAgentSessionAccessor? sessions = null)
{
    /// <summary>一次批量上传的文件数上限（按内容传的和按本地路径传的合起来算）。</summary>
    private const int MaxBatchDocuments = 50;

    [McpServerTool(Name = "doc_parse")]
    [Description(
        "解析文档并返回结构化内容（标题 / 段落 / 列表 / 表格 / 代码块 / 引用 / diff）。" +
        "结果会缓存，重复调用不重复解析。" +
        "**格式=语义**：删除线表示废弃、高亮表示强调；纯文本通道与各块的行内片段都保留这两个语义，" +
        "纯文本里删除线片段包成 ~~x~~、高亮片段包成 ==x==（Markdown 标记，下游读纯文本也不会把废弃内容当正常需求）。" +
        "能识别标记的格式：Markdown（~~ / ==）、DOCX（strike / highlight / 底纹，含样式链与修订删除）、" +
        "XLSX（富文本 run 级与单元格样式级删除线、单元格填充高亮）、HTML（del/s/strike、mark、line-through 与背景色样式）；" +
        "diff 用原生 -/+ 行表达废弃/新增（列在修订清单里）；PDF / TXT / CSV / JSON 无格式语义。" +
        "DOCX 与 diff 会给出修订清单。" +
        "返回 ok=true 与解析结果；解析失败时 ok=false 且 error 给出原因（内容会是空的，别当成「文档没写东西」）。")]
    public async Task<DocParseToolResult> ParseAsync(
        Guid documentId,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var parsed = await docs.ParseAsync(documentId, force, cancellationToken);

            // 解析器自己兜住的失败（损坏的 docx / pdf）算失败：
            // 那种情况下 blocks 是空的，agent 拿到空内容会以为「文档里什么都没写」。
            return parsed.Error is null
                ? new DocParseToolResult(true, parsed)
                : new DocParseToolResult(false, parsed, parsed.Error);
        }
        catch (Exception ex)
        {
            return new DocParseToolResult(false, null, ex.Message);
        }
    }

    [McpServerTool(Name = "doc_upload")]
    [Description(
        "上传文档（存进工作区，之后可用 doc_parse / doc_get_text 等解读）。" +
        "挂在谁身上，三选一：taskId（任务）、milestoneId（迭代版本）、projectId（项目），恰好给一个。" +
        "任务自己的资料挂任务上；这个迭代里的活都该看的（需求文档、接口说明）挂迭代版本上；" +
        "不分迭代的那一类（整份 PRD、架构说明）挂项目上。后两类会跟着 guanfu_get_context、" +
        "guanfu_get_review_pack 一起给到相关的任务。" +
        "三种给法：" +
        "① 调用方与观复在同一台机器上时（单人形态）给 localPaths（本地文件的绝对路径）最省事：" +
        "服务端直接读文件，内容不经过参数，大小也不受工具参数限制；" +
        "② 单个文件：给 fileName 与 content（文本）或 contentBase64（二进制 Base64）；" +
        "③ 多个文件：给 documents 数组，每个元素是 {fileName, content?, contentBase64?, kind?}。" +
        "一次最多 50 个 —— 需求文档常是「PRD + 接口文档 + 用例」一起来的。" +
        "fileName 决定格式，扩展名要在白名单内；content 与 contentBase64 至少给一个，都给时以 contentBase64 为准。" +
        "返回形状是固定的：documents 始终是成功清单（一个都没有就是空数组），" +
        "document 始终是清单里的第一个（一个都没传上去才是 null）—— 不管这次传了几个，读哪个字段都不用先判断形状；" +
        "failures 是失败的文件及原因（一个不行不牵连其它的）。" +
        "只要有文件失败 ok 就是 false、error 里列出失败的那些 —— 传上去的仍在 documents 里，" +
        "重试时只补 failures 里的文件，别整批重发（会重复）；全部失败时 documents 是空数组。" +
        "失败的原因如扩展名不在白名单、内容为空、Base64 非法、路径不是绝对路径、" +
        "远程调用不能用 localPaths、归属给得不对，据此修正参数后再试。" +
        "能解析的：md / docx / pdf / xlsx（每个工作表一张表）/ txt / csv / json / html / diff；" +
        "旧版 .xls、图片、压缩包只留档不解析。" +
        "**入库时即解析并缓存带标记文本**：删除线=废弃、高亮=强调（纯文本里是 ~~x~~ / ==x==），" +
        "doc_get_text / doc_search / 上下文包这些下游入口立刻拿到带语义的内容 —— " +
        "md / docx / xlsx / html 的删除线与高亮、diff 的 -/+ 行都会保留，PDF / TXT / CSV / JSON 没有格式语义。")]
    public async Task<DocUploadToolResult> UploadAsync(
        Guid? taskId = null,
        string? fileName = null,
        string? content = null,
        string? contentBase64 = null,
        string? kind = null,
        IReadOnlyList<DocUploadItem>? documents = null,
        [Description("本地文件的绝对路径。只在调用方与观复同一台机器时可用；文件名取路径末尾。")]
        IReadOnlyList<string>? localPaths = null,
        [Description("挂到这个迭代版本上（与 taskId、projectId 三选一）。")]
        Guid? milestoneId = null,
        [Description("直接挂到这个项目上（与 taskId、milestoneId 三选一）。")]
        Guid? projectId = null,
        CancellationToken cancellationToken = default)
    {
        // 归属先验：给得不对就一个文件都别收，免得传到一半才发现挂错了地方
        var owner = new DocumentOwner(taskId, milestoneId, projectId);
        if (!owner.IsValid)
        {
            return new DocUploadToolResult(
                false, null, "文档得挂在任务、迭代版本或项目三者之一上：taskId / milestoneId / projectId 恰好给一个。",
                [], []);
        }

        var items = documents is { Count: > 0 }
            ? documents
                .Select(d => (d.FileName, d.Content, d.ContentBase64, d.Kind))
                .ToList()
            : [];

        if (items.Count == 0 && !string.IsNullOrWhiteSpace(fileName))
        {
            items.Add((fileName, content, contentBase64, kind));
        }

        var localCount = localPaths?.Count ?? 0;
        var total = items.Count + localCount;

        if (total == 0)
        {
            return new DocUploadToolResult(false, null, "fileName、documents 与 localPaths 至少要给一个。", [], []);
        }

        if (total > MaxBatchDocuments)
        {
            return new DocUploadToolResult(
                false, null, $"一次最多上传 {MaxBatchDocuments} 个文件，收到 {total} 个。", [], []);
        }

        var uploaded = new List<DocumentDto>();
        var failures = new List<DocUploadFailure>();

        // 按本地路径收：内容不经过参数。一个读不到不牵连其它的 —— 与按内容传的同一个口径。
        foreach (var path in localPaths ?? [])
        {
            var name = Path.GetFileName(path);

            if (localFiles is null)
            {
                failures.Add(new DocUploadFailure(name, "这个观复没有开启「按本地路径收文件」，把文件内容放进 content / contentBase64。"));
                continue;
            }

            var read = await localFiles.OpenAsync(path, cancellationToken);

            if (read.Stream is null)
            {
                failures.Add(new DocUploadFailure(name, read.Error ?? "读不到文件。"));
                continue;
            }

            try
            {
                await using (read.Stream)
                {
                    uploaded.Add(await docs.UploadToAsync(owner, name, read.Stream, kind, cancellationToken));
                }
            }
            catch (Exception ex)
            {
                failures.Add(new DocUploadFailure(name, ex.Message));
            }
        }

        foreach (var (name, text, base64, itemKind) in items)
        {
            byte[] bytes;
            if (!string.IsNullOrEmpty(base64))
            {
                try
                {
                    bytes = Convert.FromBase64String(base64);
                }
                catch (FormatException ex)
                {
                    failures.Add(new DocUploadFailure(name, $"contentBase64 不是合法的 Base64: {ex.Message}"));
                    continue;
                }
            }
            else if (text is not null)
            {
                bytes = System.Text.Encoding.UTF8.GetBytes(text);
            }
            else
            {
                failures.Add(new DocUploadFailure(name, "content 与 contentBase64 至少要给一个。"));
                continue;
            }

            try
            {
                using var stream = new MemoryStream(bytes);
                uploaded.Add(await docs.UploadToAsync(owner, name, stream, itemKind, cancellationToken));
            }
            catch (Exception ex)
            {
                // 一个文件不行不牵连其它的 —— 批量导入的价值就在这
                failures.Add(new DocUploadFailure(name, ex.Message));
            }
        }

        if (uploaded.Count == 0)
        {
            var reason = failures.Count == 0
                ? "没有可上传的文件。"
                : string.Join("；", failures.Select(f => $"{f.FileName}: {f.Error}"));
            return new DocUploadToolResult(false, null, reason, [], failures);
        }

        // 形状固定：documents 永远是成功清单，document 永远是其中第一个 ——
        // 多文件时不再把它置空，脚本读哪个字段都不用先判断这次传了几个。
        var first = uploaded[0];
        var error = failures.Count == 0
            ? null
            : string.Join("；", failures.Select(f => $"{f.FileName}: {f.Error}"));

        return new DocUploadToolResult(failures.Count == 0, first, error, uploaded, failures);
    }

    [McpServerTool(Name = "doc_get_outline")]
    [Description("获取文档大纲（标题层级树）")]
    public async Task<IReadOnlyList<ParsedOutlineDto>> GetOutlineAsync(
        Guid documentId,
        CancellationToken cancellationToken = default)
        => await docs.GetOutlineAsync(documentId, cancellationToken);

    [McpServerTool(Name = "doc_get_text")]
    [Description(
        "获取文档纯文本全文。返回 ok=true 与 text；失败时 ok=false 且 error 给出原因。" +
        "带语义标记：删除线（废弃）片段包成 ~~x~~，高亮（强调）片段包成 ==x==；" +
        "上传入库时已解析并缓存这份带标记的文本，不用另调 doc_parse。")]
    public async Task<DocTextToolResult> GetTextAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        try
        {
            var text = await docs.GetTextAsync(documentId, cancellationToken);
            return new DocTextToolResult(true, text);
        }
        catch (Exception ex)
        {
            return new DocTextToolResult(false, null, ex.Message);
        }
    }

    [McpServerTool(Name = "doc_get_revisions")]
    [Description(
        "获取文档的修订（补丁）清单：谁、什么时候、删除还是插入、改了什么内容。" +
        "DOCX 的修订标记与 diff 文件的 +/- 行都会列在这里。")]
    public async Task<IReadOnlyList<ParsedRevisionDto>> GetRevisionsAsync(
        Guid documentId,
        CancellationToken cancellationToken = default)
        => await docs.GetRevisionsAsync(documentId, cancellationToken);

    [McpServerTool(Name = "doc_list_struck")]
    [Description("列出文档里所有被划掉（删除线）的内容——「这份文档里已经废弃的部分」")]
    public async Task<IReadOnlyList<StruckContentDto>> ListStruckAsync(
        Guid documentId,
        CancellationToken cancellationToken = default)
        => await docs.ListStruckAsync(documentId, cancellationToken);

    [McpServerTool(Name = "doc_search")]
    [Description("在文档里做块级检索")]
    public async Task<IReadOnlyList<SearchHitDto>> SearchAsync(
        Guid documentId,
        string query,
        CancellationToken cancellationToken = default)
        => await docs.SearchAsync(documentId, query, cancellationToken);

    /// <summary>「列文档」默认最多列几篇。</summary>
    private const int DefaultListCount = 100;

    [McpServerTool(Name = "doc_list")]
    [Description(
        "列出文档（文件名、大小、类别、挂在谁身上、什么时候传的）。挂在谁身上三选一：" +
        "taskId（任务）/ milestoneId（迭代版本）/ projectId（项目）；都不给就列当前看得见的全部。" +
        "**拆任务之前先用它**：需求文档多半挂在迭代版本上（先有迭代再有任务），那时候任务还不存在，" +
        "取任务上下文那条路走不通 —— 先 doc_list 拿到清单，再用 doc_parse / doc_get_text 读。" +
        "keyword 按文件名筛（不分大小写）；limit 是上限（默认 100，最多 500）。" +
        "直接挂在项目上的排最前，其次挂在迭代版本上的，最后任务自己的；同一层里新传的在前。" +
        "**默认不带已废弃的**（doc_deprecate 收起来的那些）—— 要看它们给 includeDeprecated=true。" +
        "返回 ok=true 与清单；归属给得不对（比如给了两个）或上限越界时 ok=false，error 说明怎么改。" +
        "一篇都没有时清单是空的，不是失败。")]
    public async Task<DocListToolResult> ListAsync(
        Guid? taskId = null,
        Guid? milestoneId = null,
        Guid? projectId = null,
        string? keyword = null,
        int limit = DefaultListCount,
        [Description("true 时连已废弃（doc_deprecate 收起来的）文档一起列。")]
        bool includeDeprecated = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // 凭证只授权了几个项目时，不限归属的「列全部」要收窄到这些项目 ——
            // 与 guanfu_list_projects 同一个口径；授权了全部（或单人形态没有凭证）就是 null
            var credential = sessions?.CurrentCredential;
            var allowed = credential is { ProjectScope.Count: > 0 } ? credential.ProjectScope : null;

            var documents = await docs.ListDocumentsAsync(
                new DocumentOwner(taskId, milestoneId, projectId),
                keyword,
                limit,
                allowed,
                cancellationToken,
                includeDeprecated);

            return new DocListToolResult(true, documents);
        }
        catch (Exception ex)
        {
            // 不抛异常：MCP 会把异常吞成一句泛化信息，agent 就看不到「归属该怎么给」了
            return new DocListToolResult(false, null, ex.Message);
        }
    }

    [McpServerTool(Name = "doc_deprecate")]
    [Description(
        "把一篇传错了 / 过期的文档收起来（废弃）。**不是删除**：原件与解析结果都还在，随时用 doc_restore 放回来。" +
        "废弃后它不再出现在 doc_list、检索、guanfu_get_context、guanfu_get_review_pack、交付候选里；" +
        "按 documentId 读（doc_parse / doc_get_text）照读得到。挂在任务 / 迭代版本 / 项目上的都能废弃。" +
        "传错了地方、传重了、需求换了版本都用它 —— 放着不管的话，后面的 agent 会把旧需求当成现在要做的。" +
        "reason 说明为什么废弃（建议写，人复盘时要看）。已经废弃的再废弃一次不会有变化。" +
        "返回 ok=true 与最新的文档；失败时 ok=false、error 说明原因。")]
    public Task<DocDeprecateToolResult> DeprecateAsync(
        Guid documentId,
        string? reason = null,
        CancellationToken cancellationToken = default)
        => SetDeprecatedAsync(documentId, deprecated: true, reason, cancellationToken);

    [McpServerTool(Name = "doc_restore")]
    [Description(
        "把收起来（废弃）的文档放回来。放回来之后它重新出现在 doc_list、guanfu_get_context、" +
        "guanfu_get_review_pack、交付候选里。废弃不是删除，所以恢复不丢东西：原件还是废弃时的那一份。" +
        "reason 可以写为什么又算数了（建议写）。没废弃过的再恢复一次不会有变化。" +
        "返回 ok=true 与最新的文档；失败时 ok=false、error 说明原因。")]
    public Task<DocDeprecateToolResult> RestoreAsync(
        Guid documentId,
        string? reason = null,
        CancellationToken cancellationToken = default)
        => SetDeprecatedAsync(documentId, deprecated: false, reason, cancellationToken);

    private async Task<DocDeprecateToolResult> SetDeprecatedAsync(
        Guid documentId,
        bool deprecated,
        string? reason,
        CancellationToken cancellationToken)
    {
        try
        {
            var who = await McpActor.ResolveAsync(sessions, null, cancellationToken);
            var document = await docs.SetDeprecatedAsync(
                documentId, deprecated, who, reason, cancellationToken, TaskEventSource.Agent);

            return new DocDeprecateToolResult(true, document);
        }
        catch (Exception ex)
        {
            // 不抛异常：MCP 会把异常吞成一句泛化信息，agent 就看不到原因了
            return new DocDeprecateToolResult(false, null, ex.Message);
        }
    }

    [McpServerTool(Name = "doc_list_formats")]
    [Description("列出支持的文档格式，以及各格式是否支持删除线 / 修订还原")]
    public async Task<IReadOnlyList<ParserCapability>> ListFormatsAsync(
        CancellationToken cancellationToken = default)
        => await docs.GetCapabilitiesAsync(cancellationToken);

    // ── 别名工具：guanfu_doc_* ─────────────────────────────────────────
    //
    // 为什么要有这一层：工具名前缀原来不统一（guanfu_* 与 doc_* 并存），
    // agent 按前缀猜名字时猜错就直接撞一句 "Unknown tool"。
    // 这里给每个 doc_* 工具补一个同前缀的别名 —— 参数、返回类型、行为完全一致，
    // 实现直接委托给原方法：老客户端调 doc_* 不受影响，新 agent 猜 guanfu_doc_* 也不会落空。
    //
    // 参数列表必须与原方法**逐字一致**（含可选参数的默认值、参数级 [Description]
    // 与末尾的 CancellationToken），否则 SDK 生成的 JSON Schema 跟原工具对不上。

    [McpServerTool(Name = "guanfu_doc_parse")]
    [Description(
        "doc_parse 的别名（新名字），旧名 doc_parse 仍可用，两者完全等价。" +
        "解析文档并返回结构化内容（标题 / 段落 / 列表 / 表格 / 代码块 / 引用 / diff）。" +
        "结果会缓存，重复调用不重复解析。Markdown 与 DOCX 会保留删除线，DOCX 与 diff 会给出修订清单。" +
        "返回 ok=true 与解析结果；解析失败时 ok=false 且 error 给出原因（内容会是空的，别当成「文档没写东西」）。")]
    public async Task<DocParseToolResult> ParseAliasAsync(
        Guid documentId,
        bool force = false,
        CancellationToken cancellationToken = default)
        => await ParseAsync(documentId, force, cancellationToken);

    [McpServerTool(Name = "guanfu_doc_upload")]
    [Description(
        "doc_upload 的别名（新名字），旧名 doc_upload 仍可用，两者完全等价。" +
        "上传文档（存进工作区，之后可用 doc_parse / doc_get_text 等解读）。" +
        "挂在谁身上，三选一：taskId（任务）、milestoneId（迭代版本）、projectId（项目），恰好给一个。" +
        "任务自己的资料挂任务上；这个迭代里的活都该看的（需求文档、接口说明）挂迭代版本上；" +
        "不分迭代的那一类（整份 PRD、架构说明）挂项目上。后两类会跟着 guanfu_get_context、" +
        "guanfu_get_review_pack 一起给到相关的任务。" +
        "三种给法：" +
        "① 调用方与观复在同一台机器上时（单人形态）给 localPaths（本地文件的绝对路径）最省事：" +
        "服务端直接读文件，内容不经过参数，大小也不受工具参数限制；" +
        "② 单个文件：给 fileName 与 content（文本）或 contentBase64（二进制 Base64）；" +
        "③ 多个文件：给 documents 数组，每个元素是 {fileName, content?, contentBase64?, kind?}。" +
        "一次最多 50 个 —— 需求文档常是「PRD + 接口文档 + 用例」一起来的。" +
        "fileName 决定格式，扩展名要在白名单内；content 与 contentBase64 至少给一个，都给时以 contentBase64 为准。" +
        "返回形状是固定的：documents 始终是成功清单（一个都没有就是空数组），" +
        "document 始终是清单里的第一个（一个都没传上去才是 null）—— 不管这次传了几个，读哪个字段都不用先判断形状；" +
        "failures 是失败的文件及原因（一个不行不牵连其它的）。" +
        "只要有文件失败 ok 就是 false、error 里列出失败的那些 —— 传上去的仍在 documents 里，" +
        "重试时只补 failures 里的文件，别整批重发（会重复）；全部失败时 documents 是空数组。" +
        "失败的原因如扩展名不在白名单、内容为空、Base64 非法、路径不是绝对路径、" +
        "远程调用不能用 localPaths、归属给得不对，据此修正参数后再试。" +
        "能解析的：md / docx / pdf / xlsx（每个工作表一张表）/ txt / csv / json / html / diff；" +
        "旧版 .xls、图片、压缩包只留档不解析。" +
        "**入库时即解析并缓存带标记文本**：删除线=废弃、高亮=强调（纯文本里是 ~~x~~ / ==x==），" +
        "doc_get_text / doc_search / 上下文包这些下游入口立刻拿到带语义的内容 —— " +
        "md / docx / xlsx / html 的删除线与高亮、diff 的 -/+ 行都会保留，PDF / TXT / CSV / JSON 没有格式语义。")]
    public async Task<DocUploadToolResult> UploadAliasAsync(
        Guid? taskId = null,
        string? fileName = null,
        string? content = null,
        string? contentBase64 = null,
        string? kind = null,
        IReadOnlyList<DocUploadItem>? documents = null,
        [Description("本地文件的绝对路径。只在调用方与观复同一台机器时可用；文件名取路径末尾。")]
        IReadOnlyList<string>? localPaths = null,
        [Description("挂到这个迭代版本上（与 taskId、projectId 三选一）。")]
        Guid? milestoneId = null,
        [Description("直接挂到这个项目上（与 taskId、milestoneId 三选一）。")]
        Guid? projectId = null,
        CancellationToken cancellationToken = default)
        => await UploadAsync(
            taskId,
            fileName,
            content,
            contentBase64,
            kind,
            documents,
            localPaths,
            milestoneId,
            projectId,
            cancellationToken);

    [McpServerTool(Name = "guanfu_doc_get_outline")]
    [Description(
        "doc_get_outline 的别名（新名字），旧名 doc_get_outline 仍可用，两者完全等价。" +
        "获取文档大纲（标题层级树）")]
    public async Task<IReadOnlyList<ParsedOutlineDto>> GetOutlineAliasAsync(
        Guid documentId,
        CancellationToken cancellationToken = default)
        => await GetOutlineAsync(documentId, cancellationToken);

    [McpServerTool(Name = "guanfu_doc_get_text")]
    [Description(
        "doc_get_text 的别名（新名字），旧名 doc_get_text 仍可用，两者完全等价。" +
        "获取文档纯文本全文。返回 ok=true 与 text；失败时 ok=false 且 error 给出原因。")]
    public async Task<DocTextToolResult> GetTextAliasAsync(
        Guid documentId,
        CancellationToken cancellationToken = default)
        => await GetTextAsync(documentId, cancellationToken);

    [McpServerTool(Name = "guanfu_doc_get_revisions")]
    [Description(
        "doc_get_revisions 的别名（新名字），旧名 doc_get_revisions 仍可用，两者完全等价。" +
        "获取文档的修订（补丁）清单：谁、什么时候、删除还是插入、改了什么内容。" +
        "DOCX 的修订标记与 diff 文件的 +/- 行都会列在这里。")]
    public async Task<IReadOnlyList<ParsedRevisionDto>> GetRevisionsAliasAsync(
        Guid documentId,
        CancellationToken cancellationToken = default)
        => await GetRevisionsAsync(documentId, cancellationToken);

    [McpServerTool(Name = "guanfu_doc_list_struck")]
    [Description(
        "doc_list_struck 的别名（新名字），旧名 doc_list_struck 仍可用，两者完全等价。" +
        "列出文档里所有被划掉（删除线）的内容——「这份文档里已经废弃的部分」")]
    public async Task<IReadOnlyList<StruckContentDto>> ListStruckAliasAsync(
        Guid documentId,
        CancellationToken cancellationToken = default)
        => await ListStruckAsync(documentId, cancellationToken);

    [McpServerTool(Name = "guanfu_doc_search")]
    [Description(
        "doc_search 的别名（新名字），旧名 doc_search 仍可用，两者完全等价。" +
        "在文档里做块级检索")]
    public async Task<IReadOnlyList<SearchHitDto>> SearchAliasAsync(
        Guid documentId,
        string query,
        CancellationToken cancellationToken = default)
        => await SearchAsync(documentId, query, cancellationToken);

    [McpServerTool(Name = "guanfu_doc_list")]
    [Description(
        "doc_list 的别名（新名字），旧名 doc_list 仍可用，两者完全等价。" +
        "列出文档（文件名、大小、类别、挂在谁身上、什么时候传的）。挂在谁身上三选一：" +
        "taskId（任务）/ milestoneId（迭代版本）/ projectId（项目）；都不给就列当前看得见的全部。" +
        "**拆任务之前先用它**：需求文档多半挂在迭代版本上（先有迭代再有任务），那时候任务还不存在，" +
        "取任务上下文那条路走不通 —— 先 doc_list 拿到清单，再用 doc_parse / doc_get_text 读。" +
        "keyword 按文件名筛（不分大小写）；limit 是上限（默认 100，最多 500）。" +
        "直接挂在项目上的排最前，其次挂在迭代版本上的，最后任务自己的；同一层里新传的在前。" +
        "**默认不带已废弃的**（doc_deprecate 收起来的那些）—— 要看它们给 includeDeprecated=true。" +
        "返回 ok=true 与清单；归属给得不对（比如给了两个）或上限越界时 ok=false，error 说明怎么改。" +
        "一篇都没有时清单是空的，不是失败。")]
    public async Task<DocListToolResult> ListAliasAsync(
        Guid? taskId = null,
        Guid? milestoneId = null,
        Guid? projectId = null,
        string? keyword = null,
        int limit = DefaultListCount,
        [Description("true 时连已废弃（doc_deprecate 收起来的）文档一起列。")]
        bool includeDeprecated = false,
        CancellationToken cancellationToken = default)
        => await ListAsync(taskId, milestoneId, projectId, keyword, limit, includeDeprecated, cancellationToken);

    [McpServerTool(Name = "guanfu_doc_deprecate")]
    [Description(
        "doc_deprecate 的别名（新名字），旧名 doc_deprecate 仍可用，两者完全等价。" +
        "把一篇传错了 / 过期的文档收起来（废弃）。**不是删除**：原件与解析结果都还在，随时用 doc_restore 放回来。" +
        "废弃后它不再出现在 doc_list、检索、guanfu_get_context、guanfu_get_review_pack、交付候选里；" +
        "按 documentId 读（doc_parse / doc_get_text）照读得到。挂在任务 / 迭代版本 / 项目上的都能废弃。" +
        "传错了地方、传重了、需求换了版本都用它 —— 放着不管的话，后面的 agent 会把旧需求当成现在要做的。" +
        "reason 说明为什么废弃（建议写，人复盘时要看）。已经废弃的再废弃一次不会有变化。" +
        "返回 ok=true 与最新的文档；失败时 ok=false、error 说明原因。")]
    public Task<DocDeprecateToolResult> DeprecateAliasAsync(
        Guid documentId,
        string? reason = null,
        CancellationToken cancellationToken = default)
        => SetDeprecatedAsync(documentId, deprecated: true, reason, cancellationToken);

    [McpServerTool(Name = "guanfu_doc_restore")]
    [Description(
        "doc_restore 的别名（新名字），旧名 doc_restore 仍可用，两者完全等价。" +
        "把收起来（废弃）的文档放回来。放回来之后它重新出现在 doc_list、guanfu_get_context、" +
        "guanfu_get_review_pack、交付候选里。废弃不是删除，所以恢复不丢东西：原件还是废弃时的那一份。" +
        "reason 可以写为什么又算数了（建议写）。没废弃过的再恢复一次不会有变化。" +
        "返回 ok=true 与最新的文档；失败时 ok=false、error 说明原因。")]
    public Task<DocDeprecateToolResult> RestoreAliasAsync(
        Guid documentId,
        string? reason = null,
        CancellationToken cancellationToken = default)
        => SetDeprecatedAsync(documentId, deprecated: false, reason, cancellationToken);

    [McpServerTool(Name = "guanfu_doc_list_formats")]
    [Description(
        "doc_list_formats 的别名（新名字），旧名 doc_list_formats 仍可用，两者完全等价。" +
        "列出支持的文档格式，以及各格式是否支持删除线 / 修订还原")]
    public async Task<IReadOnlyList<ParserCapability>> ListFormatsAliasAsync(
        CancellationToken cancellationToken = default)
        => await ListFormatsAsync(cancellationToken);
}
