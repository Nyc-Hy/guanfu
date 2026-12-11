using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Guanfu.Application.Contracts;
using Guanfu.Domain;

namespace Guanfu.Application.Services;

/// <summary>
/// 单项目记忆包的文件格式：一个 zip，里面只有 <c>manifest.json</c>（清单）与 <c>memory.json</c>（正文）。
///
/// 校验值有两层：清单里记着正文文件的 SHA-256（发现传输损坏），每个版本记着自己正文的摘要值（发现内容被改过）。
/// 对不上就拒收整包 —— 校验值只说明包没坏、没被改，内容可不可信仍由导入的人判断。
///
/// 解压只在内存里做、不落盘：路径边界靠「只认这两个固定的文件名」守住，不靠拼接路径。
/// </summary>
public static class MemoryPackageFormat
{
    public const string Format = "guanfu-memory-package";
    public const int CurrentVersion = 1;
    public const string ManifestName = "manifest.json";
    public const string ContentName = "memory.json";

    /// <summary>上传的那一个 zip 的上限。</summary>
    public const int MaxPackageBytes = 32 * 1024 * 1024;

    /// <summary>解压后上限：很小的 zip 也能撑得很大。</summary>
    public const long MaxExpandedBytes = 96L * 1024 * 1024;

    public const int MaxEntries = 5000;

    /// <summary>包里版本总条数的上限：条目有上限、版本没有的话，一个全是空正文的包能造出成百万个对象。</summary>
    public const int MaxVersions = 100_000;

    // 包是给别的观复读的：用观复统一的 JSON 设置（与别处同一个口径，别再 new 一份）
    private static readonly JsonSerializerOptions Json = GuanfuJson.Create();
    private static readonly JsonSerializerOptions Indented = IndentedJson();

    private static JsonSerializerOptions IndentedJson()
    {
        var options = GuanfuJson.Create();
        options.WriteIndented = true;
        return options;
    }

    public static byte[] Build(MemoryPackageDocumentDto document)
    {
        var content = JsonSerializer.SerializeToUtf8Bytes(document.Entries, Json);

        // 读端对解压之后的每个文件有上限：这儿按实际序列化出来的字节数先量一遍。
        // 压缩之后很小、解压之后却超限的包（大量相似的历史版本），人要到新电脑上才发现备份用不了。
        if (content.LongLength > MaxExpandedBytes)
        {
            throw new GuanfuException(
                $"记忆包解压之后有 {content.LongLength / 1024 / 1024} MB，超过 {MaxExpandedBytes / 1024 / 1024} MB，另一台观复读不回来：" +
                "请只导出其中一部分条目，分几次带。");
        }

        var manifest = document.Manifest with
        {
            Format = Format,
            Version = CurrentVersion,
            Content = ContentName,
            Sha256 = HashOf(content)
        };

        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Put(zip, ManifestName, JsonSerializer.SerializeToUtf8Bytes(manifest, Indented));
            Put(zip, ContentName, content);
        }

        return stream.ToArray();
    }

    /// <summary>读包并校验：格式版本、文件数、解压后体积、两层校验值、标识是否自相矛盾。任何一样不对都拒收整包。</summary>
    public static MemoryPackageDocumentDto Read(byte[] package)
    {
        if (package is null || package.Length == 0)
        {
            throw new GuanfuException("记忆包是空的。");
        }

        if (package.Length > MaxPackageBytes)
        {
            throw new GuanfuException($"记忆包超过 {MaxPackageBytes / 1024 / 1024} MB，不收。");
        }

        try
        {
            using var input = new MemoryStream(package, writable: false);
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            var names = zip.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal).ToList();
            if (!names.SequenceEqual([ManifestName, ContentName])) // 与上面的排序同一个次序：清单在前
            {
                throw new GuanfuException(
                    $"这不是观复的记忆包，或者版本认不出：包里应当只有 {ManifestName} 与 {ContentName}（收到：{string.Join("、", names)}）。");
            }

            var manifest = Parse<MemoryPackageManifestDto>(Take(zip.GetEntry(ManifestName)));
            if (!string.Equals(manifest.Format, Format, StringComparison.Ordinal))
            {
                throw new GuanfuException($"这不是观复的记忆包（格式标识是「{manifest.Format}」）。");
            }

            if (manifest.Version > CurrentVersion)
            {
                throw new GuanfuException(
                    $"记忆包是第 {manifest.Version} 版格式，这个观复只认到第 {CurrentVersion} 版 —— 请先升级观复再导入。");
            }

            if (manifest.Version < 1 || manifest.Lineage == Guid.Empty || string.IsNullOrWhiteSpace(manifest.ProjectName))
            {
                throw new GuanfuException("记忆包的清单不完整：没有来源项目的标识或名称。");
            }

            var content = Take(zip.GetEntry(ContentName));
            if (!string.Equals(HashOf(content), manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new GuanfuException("记忆包的校验值对不上：文件损坏了，或者被改过。整个包不收。");
            }

            var entries = JsonSerializer.Deserialize<List<MemoryPackageEntryDto>>(content, Json) ?? [];
            Validate(entries);
            return new MemoryPackageDocumentDto(manifest, entries);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or NotSupportedException or OverflowException or ArgumentException)
        {
            throw new GuanfuException($"记忆包读不了：{ex.Message}");
        }
    }

    public static string HashOf(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>给人下载用的文件名：项目名里的路径分隔符与控制字符都换掉。</summary>
    public static string FileName(string projectName, DateTimeOffset at) =>
        $"记忆包-{Sanitize(projectName)}-{at.ToLocalTime():yyyyMMdd-HHmm}.zip";

    private static string Sanitize(string name)
    {
        var builder = new System.Text.StringBuilder(name.Length);
        foreach (var c in name.Trim())
        {
            builder.Append(char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' ? '_' : c);
        }

        var text = builder.ToString().Trim().Trim('.');
        return text.Length == 0 ? "未命名项目" : text.Length > 60 ? text[..60] : text;
    }

    private static void Put(ZipArchive zip, string name, byte[] bytes)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var target = entry.Open();
        target.Write(bytes, 0, bytes.Length);
    }

    /// <summary>把一个条目读进内存，最多读到上限再多一个字节 —— 多出来那一个就是为了发现超限。</summary>
    private static byte[] Take(ZipArchiveEntry? entry)
    {
        if (entry is null)
        {
            throw new GuanfuException("记忆包不完整：少了清单或正文。");
        }

        if (entry.Length > MaxExpandedBytes)
        {
            throw new GuanfuException($"记忆包解压之后超过 {MaxExpandedBytes / 1024 / 1024} MB，不收。");
        }

        using var source = entry.Open();
        using var buffer = new MemoryStream((int)Math.Min(entry.Length, 1024 * 1024));
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = source.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + read > MaxExpandedBytes)
            {
                throw new GuanfuException($"记忆包解压之后超过 {MaxExpandedBytes / 1024 / 1024} MB，不收。");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static T Parse<T>(byte[] bytes) =>
        JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new GuanfuException("记忆包的清单是空的。");

    /// <summary>包里的内容自相矛盾（版本不属于条目、校验值对不上、标识重复）就拒收 —— 不猜它想表达什么。</summary>
    private static void Validate(List<MemoryPackageEntryDto> entries)
    {
        CheckLimits(entries, "记忆包里的", "，不收。");

        var seenEntries = new HashSet<Guid>();
        var seenVersions = new HashSet<Guid>();
        foreach (var entry in entries)
        {
            if (entry.Id == Guid.Empty || !seenEntries.Add(entry.Id))
            {
                throw new GuanfuException($"记忆包里的条目标识重复或为空：「{Short(entry.Title)}」。");
            }

            if (!Enum.TryParse<MemoryKind>(entry.Kind, true, out _) || !Enum.TryParse<MemoryStatus>(entry.Status, true, out var status)
                || status == MemoryStatus.Pending || string.IsNullOrWhiteSpace(entry.Title))
            {
                throw new GuanfuException($"记忆包里的条目认不出（类型、状态或标题不对）：「{Short(entry.Title)}」。");
            }

            if (entry.Versions is not { Count: > 0 } || entry.Versions.All(version => version.Id != entry.CurrentVersionId))
            {
                throw new GuanfuException($"记忆包里的「{Short(entry.Title)}」没有指明哪一版是当前版本。");
            }

            // 同一条目里版本号必须唯一：合并时按版本号认「哪一版是当前版」，重了就不是自洽的包
            var seenNumbers = new HashSet<int>();
            foreach (var version in entry.Versions)
            {
                if (version.Id == Guid.Empty || !seenVersions.Add(version.Id) || string.IsNullOrEmpty(version.Body)
                    || !Enum.TryParse<MemoryKind>(version.Kind, true, out _)
                    || !Enum.TryParse<MemoryStatus>(version.Status, true, out _))
                {
                    throw new GuanfuException($"记忆包里的「{Short(entry.Title)}」第 {version.Number} 版认不出，或者它的版本标识与别的重复。");
                }

                if (version.Number < 1 || !seenNumbers.Add(version.Number))
                {
                    throw new GuanfuException($"记忆包里的「{Short(entry.Title)}」第 {version.Number} 版的版本号重复或不对：整个包不收。");
                }

                // 相同的版本标识带着不同的内容，两个工作区就没法对账：发现一处就拒收整包
                if (!string.Equals(MemoryRules.Hash(version.Body), version.ContentHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new GuanfuException(
                        $"记忆包里「{Short(entry.Title)}」第 {version.Number} 版的校验值对不上：内容被改过，或者文件损坏了。整个包不收。");
                }
            }
        }
    }

    /// <summary>
    /// 条数、版本数与各字段长度：读端与导出端用同一套口径 —— 自己导出的包自己一定读得回来。
    /// 导入端不按这些上限收，库里就会存下服务层自己写不进去的条目（SQLite 不管列长度）。
    /// </summary>
    public static void CheckLimits(IReadOnlyList<MemoryPackageEntryDto> entries, string what, string tail)
    {
        if (entries.Count > MaxEntries)
        {
            throw new GuanfuException($"{what}条目超过 {MaxEntries} 条{tail}");
        }

        var versionCount = entries.Sum(entry => entry.Versions?.Count ?? 0);
        if (versionCount > MaxVersions)
        {
            throw new GuanfuException($"{what}版本超过 {MaxVersions} 个{tail}");
        }

        foreach (var entry in entries)
        {
            var label = $"「{Short(entry.Title)}」";
            CheckLength(entry.Title, MemoryRules.TitleMaxLength, $"{what}{label}的标题", tail);
            CheckLength(entry.Summary, MemoryRules.SummaryMaxLength, $"{what}{label}的摘要", tail);
            CheckLength(entry.Scope, MemoryRules.ScopeMaxLength, $"{what}{label}的适用范围", tail);
            foreach (var link in entry.Links ?? [])
            {
                var file = link.RelativePath;
                if (string.IsNullOrWhiteSpace(file) || file.StartsWith('/') || file.StartsWith('\\')
                    || file.Length >= 2 && char.IsAsciiLetter(file[0]) && file[1] == ':'
                    || file.Split('/', '\\').Contains("..") || link.Fragment is null)
                {
                    throw new GuanfuException($"{what}{label}的出处必须带来源目录内的相对文件名和片段定位{tail}");
                }
                if (link.ContentHash is { } hash && (hash.Length != 64 || !hash.All(Uri.IsHexDigit)))
                {
                    throw new GuanfuException($"{what}{label}的来源摘要值无效{tail}");
                }
            }
            foreach (var version in entry.Versions ?? [])
            {
                var versionLabel = $"{what}{label}第 {version.Number} 版的";
                CheckLength(version.Title, MemoryRules.TitleMaxLength, $"{versionLabel}标题", tail);
                CheckLength(version.Summary, MemoryRules.SummaryMaxLength, $"{versionLabel}摘要", tail);
                CheckLength(version.Body, MemoryRules.BodyMaxLength, $"{versionLabel}正文", tail);
                CheckLength(version.Scope, MemoryRules.ScopeMaxLength, $"{versionLabel}适用范围", tail);
                CheckLength(version.SourceExcerpt, MemoryRules.ExcerptMaxLength, $"{versionLabel}来源原文", tail);
                CheckLength(version.Note, MemoryRules.NoteMaxLength, $"{versionLabel}备注", tail);
            }
        }
    }

    private static void CheckLength(string? text, int max, string what, string tail)
    {
        if (text is not null && text.Length > max)
        {
            throw new GuanfuException($"{what}超过 {max} 个字符{tail}");
        }
    }

    /// <summary>报错里别把一整篇正文印出来。</summary>
    private static string Short(string? text)
    {
        var clean = (text ?? string.Empty).Trim();
        return clean.Length <= 40 ? clean : clean[..40] + "…";
    }
}
