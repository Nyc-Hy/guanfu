using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Guanfu.Infrastructure;

namespace Guanfu.Web.Api;

/// <summary>
/// 脚本类产物的落盘口径：哪些产物算「脚本」、导出目录校验、写文件。
///
/// 迭代级的导出目录（<see cref="ScriptExportDirectory"/>）是「往哪儿写」的唯一来源；
/// 这里补一道宿主侧的安全边界 —— 不能把文件写进观复的数据目录里。
/// </summary>
internal static class ArtifactExports
{
    private static readonly HashSet<string> ScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sql", ".tsql", ".psql",
        ".sh", ".bash", ".zsh", ".bat", ".cmd", ".ps1",
        ".py", ".rb", ".pl", ".js", ".mjs", ".ts"
    };

    /// <summary>
    /// 是不是「脚本」：类型是 SQL 脚本 / 脚本，或文件名/外部路径带脚本扩展名。
    /// 导出目录只收这类产物，别把测试报告也倒进「&lt;版本&gt;脚本」文件夹。
    /// </summary>
    public static bool IsScript(ArtifactType type, ArtifactDto artifact)
    {
        if (type is ArtifactType.SqlScript or ArtifactType.Script)
        {
            return true;
        }

        var candidate = !string.IsNullOrWhiteSpace(artifact.ExternalPath)
            ? artifact.ExternalPath
            : artifact.Title;
        return ScriptExtensions.Contains(Path.GetExtension(candidate ?? string.Empty));
    }

    /// <summary>校验导出目录：绝对路径、非根目录、不能落在观复数据目录里。返回 null 表示通过。</summary>
    public static string? ValidateDirectory(string? directory, GuanfuOptions options) =>
        ScriptExportDirectory.ValidateConfigured(directory, options.HomeDirectory);

    /// <summary>把产物写到目录下（目录不存在就建；同名覆盖成最新一版）。返回落盘的绝对路径。</summary>
    public static async Task<string> WriteAsync(
        string directory, string fileName, byte[] bytes, CancellationToken cancellationToken)
    {
        var normalized = ScriptExportDirectory.NormalizeConfigured(directory);
        Directory.CreateDirectory(normalized);
        var safeName = ArtifactFileNames.Sanitize(fileName);
        var path = Path.Combine(normalized, safeName);

        // 先写临时文件再替换：写到一半被杀掉不会留下半个脚本给 DBA 执行
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try
                {
                    File.Delete(temp);
                }
                catch (IOException)
                {
                    // 临时文件删不掉不影响已经写完的文件
                }
            }
        }

        return path;
    }
}
