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
            PluginManifest? manifest;
            try
            {
                manifest = JsonSerializer.Deserialize<PluginManifest>(bytes.AsSpan(start), GuanfuJson.Options);
            }
            catch (JsonException ex)
            {
                // 字段名写错（大小写、拼写）是接入方最常踩的坑，报错要把「哪一行哪个位置」带出来。
                throw new GuanfuException(
                    $"插件清单不是合法的 JSON（{ex.Message}）。字段名拼错或缺失时，对应字段会被当成没填 —— 校验报错会点名到那个字段。", ex);
            }

            if (manifest is null)
            {
                throw new GuanfuException("插件清单为空。");
            }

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

    private static bool Key(string? value) => value is not null && Identifier().IsMatch(value);

    /// <summary>标识（插件 id / 工具 id / 参数名）的规则，写进报错里 —— 接入方不必翻源码。</summary>
    private const string KeyRule =
        "必须全小写：以小写字母开头，只能含小写字母、数字、下划线和连字符，长度 1–64（规则 [a-z][a-z0-9_-]{0,63}）";

    /// <summary>
    /// 校验清单。
    ///
    /// 以前所有问题挤成一句「需要有效的标识、名称、版本……」，
    /// 接入方只能回源码里找规则（驼峰 id 为什么被拒就是这么查出来的）。
    /// 现在逐条列出：**哪个字段、收到什么、规则是什么**，一次把全部问题说完。
    /// </summary>
    private static void Validate(PluginManifest manifest)
    {
        var problems = new List<string>();

        if (manifest.SchemaVersion != 1)
        {
            problems.Add($"schemaVersion 必须是 1（收到 {manifest.SchemaVersion}）。");
        }

        CheckKey(problems, "id", manifest.Id);
        CheckText(problems, "name", manifest.Name, 100);
        CheckText(problems, "version", manifest.Version, 60);
        CheckText(problems, "command", manifest.Command, 1_000);
        if (manifest.Command?.Contains('\0') == true)
        {
            problems.Add("command 不能包含 NUL 字符。");
        }

        if (manifest.Arguments is { Count: > 32 } arguments)
        {
            problems.Add($"arguments 最多 32 项（收到 {arguments.Count} 项）。");
        }

        for (var index = 0; index < (manifest.Arguments?.Count ?? 0); index++)
        {
            var argument = manifest.Arguments![index];
            if (argument is null)
            {
                problems.Add($"arguments[{index}] 不能为空。");
            }
            else if (argument.Length > 1_000)
            {
                problems.Add($"arguments[{index}] 最多 1000 个字符（收到 {argument.Length}）。");
            }
            else if (argument.Contains('\0'))
            {
                problems.Add($"arguments[{index}] 不能包含 NUL 字符。");
            }
        }

        if (manifest.Tools is not { Count: >= 1 and <= 20 } tools)
        {
            problems.Add($"tools 必须声明 1 至 20 个工具（收到 {manifest.Tools?.Count ?? 0} 个）。");
        }
        else
        {
            var toolIds = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < tools.Count; index++)
            {
                var tool = tools[index];
                var path = $"tools[{index}]";
                if (tool is null)
                {
                    problems.Add($"{path} 不能为空。");
                    continue;
                }

                CheckKey(problems, $"{path}.id", tool.Id);
                if (tool.Id is not null && !toolIds.Add(tool.Id))
                {
                    problems.Add($"{path}.id「{tool.Id}」与前面的工具重复 —— 工具标识必须唯一。");
                }

                CheckText(problems, $"{path}.name", tool.Name, 100);
                CheckText(problems, $"{path}.description", tool.Description, 500);

                if (tool.Parameters is { Count: > 20 } parameters)
                {
                    problems.Add($"{path}.parameters 最多 20 个（收到 {parameters.Count} 个）。");
                }

                var parameterNames = new HashSet<string>(StringComparer.Ordinal);
                for (var position = 0; position < (tool.Parameters?.Count ?? 0); position++)
                {
                    var parameter = tool.Parameters![position];
                    var parameterPath = $"{path}.parameters[{position}]";
                    if (parameter is null)
                    {
                        problems.Add($"{parameterPath} 不能为空。");
                        continue;
                    }

                    CheckKey(problems, $"{parameterPath}.name", parameter.Name);
                    if (parameter.Name is not null && !parameterNames.Add(parameter.Name))
                    {
                        problems.Add($"{parameterPath}.name「{parameter.Name}」与同一工具里的其它参数重复 —— 参数名必须唯一。");
                    }

                    CheckText(problems, $"{parameterPath}.label", parameter.Label, 100);
                    if (parameter.Description?.Length > 500)
                    {
                        problems.Add($"{parameterPath}.description 最多 500 个字符（收到 {parameter.Description.Length}）。");
                    }

                    if (parameter.Type is not ("string" or "integer" or "number" or "boolean"))
                    {
                        problems.Add(
                            $"{parameterPath}.type「{parameter.Type}」不合法：只能是 string、integer、number、boolean 之一。");
                    }
                }
            }
        }

        if (problems.Count > 0)
        {
            var detail = string.Join(Environment.NewLine, problems.Select((problem, index) => $"{index + 1}. {problem}"));
            throw new GuanfuException($"插件清单有 {problems.Count} 处不合规：{Environment.NewLine}{detail}");
        }
    }

    private static void CheckText(List<string> problems, string field, string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            problems.Add($"{field} 缺失：必须是非空文本，最多 {maxLength} 个字符。");
        }
        else if (value.Length > maxLength)
        {
            problems.Add($"{field} 太长：最多 {maxLength} 个字符（收到 {value.Length}）。");
        }
    }

    private static void CheckKey(List<string> problems, string field, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            problems.Add($"{field} 缺失：{KeyRule}。");
            return;
        }

        if (Key(value))
        {
            return;
        }

        var hint = value.Any(char.IsUpper)
            ? $"大写或驼峰要改成全小写，例如「{SuggestKey(value)}」。"
            : string.Empty;
        problems.Add($"{field}「{value}」不合法：{KeyRule}。{hint}");
    }

    /// <summary>把驼峰 / 大写标识改写成合规的小写连字符形式，只用来给报错举例。</summary>
    private static string SuggestKey(string value)
    {
        var builder = new StringBuilder(value.Length + 4);
        foreach (var character in value)
        {
            if (char.IsUpper(character))
            {
                if (builder.Length > 0 && builder[^1] != '-')
                {
                    builder.Append('-');
                }

                builder.Append(char.ToLowerInvariant(character));
            }
            else
            {
                builder.Append(character);
            }
        }

        var suggestion = builder.ToString();
        return Key(suggestion) ? suggestion : "release-check";
    }
}
