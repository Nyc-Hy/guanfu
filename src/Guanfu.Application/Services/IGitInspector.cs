namespace Guanfu.Application.Services;

/// <summary>git 仓库的只读快照：分支、HEAD、有没有未提交的改动。</summary>
public sealed record GitState(
    string? Branch,
    string? HeadSha,
    bool Dirty,
    int ChangedFiles,
    string? Error)
{
    /// <summary>有改动的文件（相对 HEAD）。</summary>
    public IReadOnlyList<string> ChangedFilePaths { get; init; } = [];
}

/// <summary>
/// 只读 Git 检视。观复不碰代码（AGENTS.md 规矩 61）：这里只回答
/// 「现在在哪个分支、HEAD 是哪一版」，给上下文包、交接包和评审轮次用。
/// 任何写操作都不能出现在这条通路上。
/// </summary>
public interface IGitInspector
{
    /// <summary>
    /// 分支 + HEAD + 工作区快照。读不到（目录没了 / 不是仓库 / git 不可用）时
    /// 返回带 <see cref="GitState.Error"/> 的快照，不抛。
    /// </summary>
    Task<GitState> InspectAsync(string repoPath, CancellationToken cancellationToken = default);

    /// <summary>实时读取当前分支。游离 HEAD 返回 null，读取失败抛出业务错误。</summary>
    Task<string?> GetCurrentBranchAsync(string repoPath, CancellationToken cancellationToken = default);

    /// <summary>当前 HEAD 的 commit sha。读不到返回 null。</summary>
    Task<string?> GetHeadShaAsync(string repoPath, CancellationToken cancellationToken = default);
}
