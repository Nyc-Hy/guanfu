using System.Text;
using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Web;

/// <summary>
/// 读本机记忆来源目录的宿主实现。只读：绝对路径、普通文件、不跟随符号链接；
/// 读每个文件之前按 <see cref="PathBoundary"/> 再核一次 ——
/// 根目录里一个指向外部的软链不能把别处的文件读进来。
///
/// 谁能触发这条路（人确认来源、本机 agent 请求同步）由调用它的服务与端点把关，这里不管。
/// </summary>
public sealed class LocalMemorySourceFiles : IMemorySourceFiles
{
    /// <summary>解码之后的字符数上限：按字节数放行的文件解码后不该大出这么多，大出了就是不认得的二进制。</summary>
    private const int MaxTextChars = 8_000_000;

    public string? ResolveDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            return null;
        }

        try
        {
            var full = Path.GetFullPath(path);
            return Directory.Exists(full) ? PathBoundary.Normalize(PathBoundary.ResolveRealPath(full)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public MemorySourceListing List(string root, int maxDepth, int maxFiles)
    {
        var files = new List<MemorySourceFileInfo>();
        var errors = new List<string>();
        var rootFull = Path.GetFullPath(root);
        Walk(rootFull, string.Empty);
        return new MemorySourceListing(files, errors);

        void Walk(string directory, string relative)
        {
            if (files.Count >= maxFiles)
            {
                return;
            }

            IReadOnlyList<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(directory).EnumerateFileSystemInfos().ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{(relative.Length == 0 ? "（根目录）" : relative)}：{ex.Message}");
                return;
            }

            foreach (var entry in entries.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase))
            {
                // 符号链接一律不跟：目录与文件都一样
                if (entry.LinkTarget is not null || entry.Name.StartsWith('.'))
                {
                    continue;
                }

                if (entry is DirectoryInfo)
                {
                    if (relative.Split('/').Length < maxDepth)
                    {
                        Walk(entry.FullName, relative.Length == 0 ? entry.Name : $"{relative}/{entry.Name}");
                    }

                    continue;
                }

                if (files.Count >= maxFiles)
                {
                    return;
                }

                if (entry is FileInfo file)
                {
                    files.Add(new MemorySourceFileInfo(
                        relative.Length == 0 ? file.Name : $"{relative}/{file.Name}",
                        file.Length,
                        file.LastWriteTimeUtc));
                }
            }
        }
    }

    public string ReadText(string root, string relativePath)
    {
        var full = PathBoundary.Resolve(root, relativePath, message => new IOException(message));
        var info = new FileInfo(full);
        if (!info.Exists)
        {
            throw new FileNotFoundException($"文件不在了：{relativePath}", full);
        }

        if (info.LinkTarget is not null)
        {
            throw new IOException($"不读符号链接：{relativePath}");
        }

        if (info.Length > MemoryRules.SourceMaxFileBytes)
        {
            throw new IOException($"{relativePath} 太大（{info.Length / 1024} KB），没读。");
        }

        var text = File.ReadAllText(full, Encoding.UTF8);
        if (text.Length > MaxTextChars)
        {
            throw new IOException($"{relativePath} 的内容太长，没读。");
        }

        return text;
    }

}
