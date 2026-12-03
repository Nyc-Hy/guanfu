using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Guanfu.Application.Contracts;
using Guanfu.Domain;

namespace Guanfu.Application.Services;

internal static partial class PluginManifestReader
{
    private const int MaxManifestBytes = 64 * 1024;

    [GeneratedRegex(@"\A[a-z][a-z0-9_-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();

    public static async Task<PluginPreview> ReadAsync(Project project, string path, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > 1_000 ||
                !string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase))
            {
                throw new GuanfuException("请输入插件清单的 JSON 文件路径。");
            }

            var repoPath = project.RepoPath is { Length: > 0 } repo ? PathBoundary.ResolveRealPath(repo) : null;
            var fullPath = Path.IsPathFullyQualified(path) ? path :
                PathBoundary.Resolve(repoPath ?? throw new GuanfuException("使用相对路径前，请先保存项目仓库路径。"),
                    path, message => new GuanfuException(message));
            var resolvedPath = PathBoundary.ResolveRealPath(fullPath);
            var directory = Path.GetDirectoryName(resolvedPath)!;

            await using var stream = File.OpenRead(resolvedPath);
            if (stream.Length is <= 0 or > MaxManifestBytes)
            {
                throw new GuanfuException("插件清单须为 64 KB 以内的 JSON 文件。");
            }

            var bytes = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(bytes, ct);
            if (stream.ReadByte() != -1)
            {
                throw new GuanfuException("插件清单正在变化，请重新读取。");
            }

            var start = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
            var manifest = JsonSerializer.Deserialize<PluginManifest>(bytes.AsSpan(start), GuanfuJson.Options)
                           ?? throw new GuanfuException("插件清单为空。");
            Validate(manifest);

            var command = ResolveCommand(directory, manifest.Command);
            var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(GuanfuJson.Serialize(
                new { resolvedPath, repoPath, command, content = Convert.ToHexString(SHA256.HashData(bytes)) }))));
            return new PluginPreview(path, resolvedPath, directory, command, fingerprint, manifest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                                   NotSupportedException or JsonException)
        {
            throw new GuanfuException($"无法读取插件清单。{ex.Message}", ex);
        }
    }

    private static string ResolveCommand(string directory, string command)
    {
        if (Path.IsPathFullyQualified(command))
        {
            return PathBoundary.ResolveRealPath(command);
        }

        if (command.Contains('/') || command.Contains('\\') || Path.IsPathRooted(command))
        {
            return PathBoundary.ResolveRealPath(PathBoundary.Resolve(directory, command,
                message => new GuanfuException(message)));
        }

        return command;
    }

    private static bool Text(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength;

    private static bool Key(string? value) => value is not null && Identifier().IsMatch(value);

    private static void Validate(PluginManifest manifest)
    {
        if (manifest.SchemaVersion != 1 || !Key(manifest.Id) || !Text(manifest.Name, 100) ||
            !Text(manifest.Version, 60) || !Text(manifest.Command, 1_000) || manifest.Command.Contains('\0') ||
            manifest.Arguments?.Count > 32 ||
            manifest.Arguments?.Any(arg => arg is null || arg.Length > 1_000 || arg.Contains('\0')) == true ||
            manifest.Tools is not { Count: >= 1 and <= 20 })
        {
            throw new GuanfuException("插件清单需要有效的标识、名称、版本、启动命令和 1 至 20 个工具，schemaVersion 须为 1。");
        }

        var toolIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in manifest.Tools)
        {
            if (tool is null || !Key(tool.Id) || !toolIds.Add(tool.Id) ||
                !Text(tool.Name, 100) || !Text(tool.Description, 500) || tool.Parameters?.Count > 20)
            {
                throw new GuanfuException("工具需要唯一的标识、名称和说明，最多声明 20 个参数。");
            }

            var parameterNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var parameter in tool.Parameters ?? [])
            {
                if (parameter is null || !Key(parameter.Name) || !parameterNames.Add(parameter.Name) ||
                    !Text(parameter.Label, 100) || parameter.Description?.Length > 500 ||
                    parameter.Type is not ("string" or "integer" or "number" or "boolean"))
                {
                    throw new GuanfuException($"工具「{tool.Name}」有无效参数。请声明唯一参数名、标签及支持的类型。");
                }
            }
        }
    }
}
