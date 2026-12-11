using System.IO.Compression;
using System.Text.Json;
using Guanfu.Application;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;
using Xunit;

namespace Guanfu.Tests;

/// <summary>
/// 记忆包的文件格式。包是别的机器给的：只认固定的两个文件名、两层校验值、标识不自相矛盾，
/// 任何一样不对就整包拒收 —— 不猜它想表达什么，也不往磁盘上解压。
/// </summary>
public sealed class MemoryPackageFormatTests
{
    private const string Body = "发布前跑一遍验收脚本。";

    private static readonly JsonSerializerOptions Json = GuanfuJson.Create();
    private static readonly DateTimeOffset At = new(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void 来回一趟内容一样()
    {
        var first = Version();
        var second = Version(2, "发布前跑验收脚本和端到端。");
        var document = Document(Entry(versions: [first, second]));

        var read = MemoryPackageFormat.Read(MemoryPackageFormat.Build(document));

        var entry = Assert.Single(read.Entries);
        Assert.Equal(MemoryPackageFormat.CurrentVersion, read.Manifest.Version);
        Assert.Equal(second.Id, entry.CurrentVersionId);
        Assert.Equal([first.Body, second.Body], entry.Versions.Select(version => version.Body).ToList());
        Assert.Equal(MemoryRules.Hash(Body), entry.Versions[0].ContentHash);
    }

    [Fact]
    public void 不是包_文件多一个少一个_格式标识不对_版本太新_都拒()
    {
        var entry = Entry();
        var content = Content(entry);

        Assert.Throws<GuanfuException>(() => MemoryPackageFormat.Read([1, 2, 3]));
        Assert.Throws<GuanfuException>(() => MemoryPackageFormat.Read([]));
        Rejects("记忆包", Zip((MemoryPackageFormat.ManifestName, Manifest(entry)), (MemoryPackageFormat.ContentName, content),
            ("readme.txt", "x"u8.ToArray())));
        Rejects("包里应当只有", Zip((MemoryPackageFormat.ContentName, content)));

        var otherFormat = ManifestOf(entry) with { Format = "someone-elses-memory" };
        var otherFormatBytes = JsonSerializer.SerializeToUtf8Bytes(otherFormat, Json);
        Rejects("不是观复的记忆包", Zip((MemoryPackageFormat.ManifestName, otherFormatBytes), (MemoryPackageFormat.ContentName, content)));

        var newer = entry with { Id = Guid.NewGuid() };
        Rejects("请先升级观复",
            Zip((MemoryPackageFormat.ManifestName, Manifest(newer, MemoryPackageFormat.CurrentVersion + 1)),
                (MemoryPackageFormat.ContentName, Content(newer))));

        var anonymous = ManifestOf(entry) with { Lineage = Guid.Empty };
        var anonymousBytes = JsonSerializer.SerializeToUtf8Bytes(anonymous, Json);
        Rejects("清单不完整", Zip((MemoryPackageFormat.ManifestName, anonymousBytes), (MemoryPackageFormat.ContentName, content)));
    }

    [Fact]
    public void 两层校验值各管各的_对不上都整包拒()
    {
        var entry = Entry();

        // 第一层：正文文件与清单里记的校验值对不上（传坏了，或者有人改过正文）
        var stale = ManifestOf(entry) with { Sha256 = MemoryRules.Hash("[]") };
        var staleBytes = JsonSerializer.SerializeToUtf8Bytes(stale, Json);
        Rejects("校验值", Zip((MemoryPackageFormat.ManifestName, staleBytes), (MemoryPackageFormat.ContentName, Content(entry))));

        // 第二层：文件没坏，但某一版的正文与它自己的校验值对不上（清单跟着一起改过的也算）
        var forged = entry with
        {
            Versions = [entry.Versions[0] with { Body = "改过的结论。", ContentHash = MemoryRules.Hash(Body) }]
        };
        Rejects("第 1 版的校验值", Zip(
            (MemoryPackageFormat.ManifestName, Manifest(forged)),
            (MemoryPackageFormat.ContentName, Content(forged))));
    }

    [Fact]
    public void 标识自相矛盾的拒()
    {
        var shared = Version();

        // 同一个版本标识挂在两条上
        Rejects("版本标识与别的重复", Document(Entry(shared), Entry(shared)));

        // 同一个条目标识出现两次
        var entry = Entry();
        Rejects("条目标识重复", Document(entry, entry with { Versions = [Version()] }));

        // 待确认的、认不出的类型与状态
        Rejects("认不出", Document(entry with { Status = "Pending" }));
        Rejects("认不出", Document(entry with { Kind = "Guess" }));
        Rejects("认不出", Document(entry with { Versions = [entry.Versions[0] with { Status = "Someday" }] }));

        // 当前版本不在版本清单里；一个版本都没有
        Rejects("没有指明哪一版是当前版本", Document(entry with { CurrentVersionId = Guid.NewGuid() }));
        Rejects("没有指明哪一版是当前版本", Document(entry with { Versions = [] }));

        Rejects("标题", Document(entry with { Title = " " }));
    }

    [Fact]
    public void 超限的拒()
    {
        var entries = Enumerable.Range(0, MemoryPackageFormat.MaxEntries + 1).Select(_ => Entry()).ToList();
        Rejects($"超过 {MemoryPackageFormat.MaxEntries} 条", MemoryPackageFormat.Build(Document([.. entries])));

        Rejects("MB，不收", new byte[MemoryPackageFormat.MaxPackageBytes + 1]);

        // 很小的包也能撑得很大：按解压之后的体积拦
        Rejects("解压之后超过", Zip(
            (MemoryPackageFormat.ManifestName, Manifest(Entry())),
            (MemoryPackageFormat.ContentName, new byte[MemoryPackageFormat.MaxExpandedBytes + 1])));
    }

    [Fact]
    public void 版本号重复的拒()
    {
        // 同一条里两版同号：合并时按版本号认「哪一版是当前版」，重了就不是自洽的包
        var first = Version();
        var second = Version(1, "发布前跑验收脚本和端到端。");
        Rejects("版本号重复", Document(Entry(first, second)));
    }

    [Fact]
    public void 超过长度上限的拒()
    {
        // 导入端不按上限收，库里就会存下服务层自己写不进去的条目（SQLite 不管列长度）
        var longBody = new string('字', MemoryRules.BodyMaxLength + 1);
        Rejects($"正文超过 {MemoryRules.BodyMaxLength}", Document(Entry(Version(body: longBody))));

        var longTitle = new string('题', MemoryRules.TitleMaxLength + 1);
        Rejects($"标题超过 {MemoryRules.TitleMaxLength}", Document(Entry(Version() with { Title = longTitle })));
    }

    [Fact]
    public void 导出端先量解压之后的体积_超了就不生成()
    {
        // 每一版都在正文上限内，只有打包后的字节总量超限。
        var sample = Version(body: new string('a', MemoryRules.BodyMaxLength));
        var count = (int)(MemoryPackageFormat.MaxExpandedBytes / MemoryRules.BodyMaxLength) + 1;
        var versions = Enumerable.Range(1, count)
            .Select(number => sample with { Id = Guid.NewGuid(), Number = number }).ToList();
        var document = Document(Entry(versions.ToArray()));

        var error = Assert.Throws<GuanfuException>(() => MemoryPackageFormat.Build(document));

        Assert.Contains("解压之后", error.Message);
        Assert.Contains("分几次带", error.Message);
    }

    [Fact]
    public void 下载用的文件名不带路径分隔符()
    {
        // 文件名按本机时区写时刻：期望值用同一种换算，测试在哪台机器上都成立
        var local = At.ToOffset(TimeSpan.FromHours(8)).ToLocalTime();
        Assert.Equal($"记忆包-观复-{local:yyyyMMdd-HHmm}.zip", MemoryPackageFormat.FileName("观复", At.ToOffset(TimeSpan.FromHours(8))));
        Assert.Equal($"记忆包-甲_乙_丙_丁-{local:yyyyMMdd-HHmm}.zip", MemoryPackageFormat.FileName("甲/乙\\丙:丁", At));
        Assert.StartsWith("记忆包-未命名项目-", MemoryPackageFormat.FileName("  ", At));
    }

    private static void Rejects(string expected, MemoryPackageDocumentDto document) => Rejects(expected, MemoryPackageFormat.Build(document));

    private static void Rejects(string expected, byte[] package)
    {
        var error = Assert.Throws<GuanfuException>(() => MemoryPackageFormat.Read(package));
        Assert.Contains(expected, error.Message);
    }

    internal static MemoryPackageVersionDto Version(int number = 1, string body = Body) => new(
        Guid.NewGuid(), number, null, "发布前要验收", null, body, "Practice", null, "Active", null, false, null,
        "lanxin", "lanxin", At, At, MemoryRules.Hash(body), null);

    /// <summary>一条记忆，最后一版是当前版本。</summary>
    internal static MemoryPackageEntryDto Entry(params MemoryPackageVersionDto[] versions)
    {
        versions = versions.Length == 0 ? [Version()] : versions;
        return new MemoryPackageEntryDto(
            Guid.NewGuid(), "发布前要验收", null, "Practice", null, "Active", null, false, "human", "lanxin", "lanxin",
            "lanxin", At, At, versions[^1].Id, null, null, null, [], [], versions);
    }

    /// <summary>照着一条记忆算出清单文件：正文文件的校验值与之对得上。</summary>
    private static byte[] Manifest(MemoryPackageEntryDto entry, int version = MemoryPackageFormat.CurrentVersion) =>
        JsonSerializer.SerializeToUtf8Bytes(ManifestOf(entry, version), Json);

    private static MemoryPackageManifestDto ManifestOf(MemoryPackageEntryDto entry, int version = MemoryPackageFormat.CurrentVersion) =>
        new(MemoryPackageFormat.Format, version, At, Guid.NewGuid(), "观复", MemoryPackageFormat.ContentName,
            MemoryPackageFormat.HashOf(Content(entry)));

    private static MemoryPackageDocumentDto Document(params MemoryPackageEntryDto[] entries) =>
        new(new MemoryPackageManifestDto(
            MemoryPackageFormat.Format, MemoryPackageFormat.CurrentVersion, At, Guid.NewGuid(), "观复",
            MemoryPackageFormat.ContentName, string.Empty), entries);

    private static byte[] Content(MemoryPackageEntryDto entry) => JsonSerializer.SerializeToUtf8Bytes(new[] { entry }, Json);

    private static byte[] Zip(params (string Name, byte[] Bytes)[] files)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in files)
            {
                using var target = zip.CreateEntry(name).Open();
                target.Write(bytes, 0, bytes.Length);
            }
        }

        return stream.ToArray();
    }
}
