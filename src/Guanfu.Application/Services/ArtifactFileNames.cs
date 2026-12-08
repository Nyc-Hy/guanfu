using System.Text;
using System.Text.RegularExpressions;
using Guanfu.Domain;

namespace Guanfu.Application.Services;

/// <summary>
/// 产物落成文件时叫什么、文件名里哪些字符要换掉 —— 交付包与产物的「下载」用的是同一份口径。
/// 两边各写一遍的话，同一条产物在包里和下载下来会叫两个名字。
/// </summary>
public static partial class ArtifactFileNames
{
    /// <summary>标题末尾像扩展名的那一截（`.sql` / `.md` / `.xlsx` …）。「v1.2 说明」这种不算。</summary>
    [GeneratedRegex(@"\.[A-Za-z0-9]{1,8}$")]
    private static partial Regex TrailingExtension();

    /// <summary>产物在交付包里的文件名：标题 + 原来的扩展名（脚本类要保留 .sql 才好认）。</summary>
    public static string Of(string? title, string? externalPath)
    {
        var name = string.IsNullOrWhiteSpace(title) ? "产物" : title.Trim();

        if (!string.IsNullOrWhiteSpace(externalPath))
        {
            var external = Path.GetFileName(externalPath);
            if (!string.IsNullOrWhiteSpace(external))
            {
                var extension = Path.GetExtension(external);
                if (!string.IsNullOrEmpty(extension) && !name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                {
                    return name + extension;
                }
            }
        }

        return name;
    }

    /// <summary>
    /// 下载时的文件名：在 <see cref="Of"/> 之上，标题里没有扩展名就按类型补一个 ——
    /// 「建表脚本」落盘成「建表脚本.sql」，交给 DBA 直接能跑；文档类补 .md。
    /// 认不出该补什么的（其它脚本、截图）就不补，别猜错。
    /// 交付包里不补：包里的名字与清单已经对得上，不动它。
    /// </summary>
    public static string ForDownload(string? title, string? externalPath, ArtifactType type)
    {
        var name = Sanitize(Of(title, externalPath));
        return TrailingExtension().IsMatch(name) ? name : name + DefaultExtension(type);
    }

    private static string DefaultExtension(ArtifactType type) => type switch
    {
        ArtifactType.SqlScript => ".sql",
        ArtifactType.Plan or ArtifactType.DesignDoc or ArtifactType.TestReport
            or ArtifactType.DeployRecord or ArtifactType.Document => ".md",
        _ => string.Empty
    };

    /// <summary>
    /// 把文件名里不能用的字符换成下划线，去掉首尾空白与结尾的点。
    /// 各系统的保留字符一起换（`&lt;&gt;:"/\|?*`）：包是在这台机器上打的，
    /// 解开它的可能是 Windows。
    /// </summary>
    public static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);

        foreach (var ch in name)
        {
            builder.Append(invalid.Contains(ch) || char.IsControl(ch) || "<>:\"/\\|?*".Contains(ch) ? '_' : ch);
        }

        var cleaned = builder.ToString().Trim().TrimEnd('.');
        return cleaned.Length == 0 ? "未命名" : cleaned;
    }
}
