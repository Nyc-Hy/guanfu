using Guanfu.Domain;

namespace Guanfu.Application.Services;

/// <summary>
/// 迭代级「脚本导出目录」的默认值与校验。
///
/// 默认落在桌面上的一个版本专属文件夹（<c>桌面/&lt;迭代版本号&gt;脚本</c>）——
/// 发版时把 SQL 脚本导出来交给 DBA，人打开桌面就能找到，不用在下载目录里翻。
/// 迭代上可以另配一个目录（<see cref="Milestone.ScriptExportDir"/>），留空就用默认。
///
/// 界面、REST、下载端点都走这一份口径：目录名与生效目录只有一处算法。
/// </summary>
public static class ScriptExportDirectory
{
    /// <summary>
    /// 宿主提供的受保护目录（观复数据目录）。应用层不依赖宿主配置，
    /// 只要这一个路径来判断导出目录有没有写进观复自己的数据目录里。
    /// </summary>
    public interface IProtectedPathBoundary
    {
        string? HomeDirectory { get; }
    }

    /// <summary>默认导出目录：桌面\&lt;迭代版本号&gt;脚本。</summary>
    public static string DefaultFor(string? milestoneName)
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrWhiteSpace(desktop))
        {
            desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop");
        }

        var safeName = ArtifactFileNames.Sanitize(
            string.IsNullOrWhiteSpace(milestoneName) ? "未命名迭代" : milestoneName.Trim());
        return Path.Combine(desktop, safeName + "脚本");
    }

    /// <summary>生效目录：配了自定义目录用配的，没配用默认。</summary>
    public static string Effective(string? configured, string? milestoneName) =>
        string.IsNullOrWhiteSpace(configured)
            ? DefaultFor(milestoneName)
            : PathBoundary.Normalize(Path.GetFullPath(configured.Trim()));

    /// <summary>
    /// 校验并归一化一个自定义导出目录：必须是绝对路径，不能是文件系统根目录。
    /// 返回归一化后的路径；不合法就抛 <see cref="GuanfuException"/>。
    /// </summary>
    public static string NormalizeConfigured(string? directory)
    {
        var trimmed = directory?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw new GuanfuException("导出目录不能为空。");
        }

        if (!Path.IsPathFullyQualified(trimmed))
        {
            throw new GuanfuException($"导出目录要给绝对路径，收到的是「{trimmed}」。");
        }

        string full;
        try
        {
            full = PathBoundary.Normalize(Path.GetFullPath(trimmed));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new GuanfuException($"导出目录不是合法路径：{trimmed}（{ex.Message}）");
        }

        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && PathBoundary.Normalize(root) == full)
        {
            throw new GuanfuException($"导出目录不能是文件系统根目录：{full}");
        }

        return full;
    }

    /// <summary>
    /// 目录（已归一化）有没有落在观复数据目录里。返回错误文案；没问题返回 null。
    /// 保存迭代偏好与真正落盘两边都跑这一份口径。
    /// </summary>
    public static string? InsideHomeError(string normalizedDirectory, string? homeDirectory)
    {
        if (string.IsNullOrWhiteSpace(homeDirectory))
        {
            return null;
        }

        var home = PathBoundary.Normalize(Path.GetFullPath(homeDirectory));
        return PathBoundary.IsSameOrInside(home, normalizedDirectory)
            ? $"导出目录不能放在观复的数据目录里：{normalizedDirectory}"
            : null;
    }

    /// <summary>校验并归一化自定义导出目录（含数据目录边界）。返回 null 表示通过。</summary>
    public static string? ValidateConfigured(string? directory, string? homeDirectory)
    {
        string normalized;
        try
        {
            normalized = NormalizeConfigured(directory);
        }
        catch (GuanfuException ex)
        {
            return ex.Message;
        }

        return InsideHomeError(normalized, homeDirectory);
    }
}
