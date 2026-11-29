using System.Net;
using System.Text;
using Guanfu.Application.Contracts;
using Guanfu.Domain;
using Guanfu.Mcp;
using Guanfu.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Guanfu.Tests;

/// <summary>
/// 按本地路径收文件的宿主实现：只认从本机直接发出来的调用，只读绝对路径、读得到的、不太大的文件。
/// </summary>
public sealed class LocalFileAccessTests : IDisposable
{
    private readonly string _root = TestDirectory.Create("wb-local-file-");

    public void Dispose() => TestDirectory.Delete(_root);

    private static LocalFileAccess Create(DefaultHttpContext context) =>
        new(new HttpContextAccessor { HttpContext = context }, new HumanTokenAccessor("owner-token"));

    [Fact]
    public async Task 读得到内容()
    {
        var path = Path.Combine(_root, "报告.md");
        await File.WriteAllTextAsync(path, "# 测试报告\n通过", new UTF8Encoding(true));

        var read = await Create(LocalRequest.Create()).OpenAsync(path);

        Assert.Null(read.Error);
        Assert.Equal(new FileInfo(path).Length, read.Length);

        using var stream = read.Stream!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        Assert.Equal("# 测试报告\n通过", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task 刚写完还开着的文件也读得到()
    {
        // agent 的测试进程可能还握着日志文件：读不该因为写入方没关而失败
        var path = Path.Combine(_root, "正在写.log");

        await using (var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
        {
            writer.Write(Encoding.UTF8.GetBytes("第一行"));
            await writer.FlushAsync();

            var read = await Create(LocalRequest.Create()).OpenAsync(path);

            Assert.Null(read.Error);
            await using var stream = read.Stream!;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            Assert.Equal("第一行", await reader.ReadToEndAsync());
        }
    }

    [Fact]
    public async Task 不是本机直连就拒()
    {
        var path = Path.Combine(_root, "报告.md");
        await File.WriteAllTextAsync(path, "内容");

        var access = Create(LocalRequest.Create(remote: IPAddress.Parse("192.168.1.9")));

        var read = await access.OpenAsync(path);

        // 远程 agent 给的路径读到的会是**服务器上的**文件 —— 那是一扇任意文件读取的门
        Assert.False(access.IsLocalCaller);
        Assert.Null(read.Stream);
        Assert.Contains("只在本机可用", read.Error);
        Assert.Contains("contentBase64", read.Error);
    }

    [Fact]
    public async Task 相对路径就拒()
    {
        var read = await Create(LocalRequest.Create()).OpenAsync("报告.md");

        Assert.Null(read.Stream);
        Assert.Contains("绝对路径", read.Error);
    }

    [Fact]
    public async Task 空路径就拒()
    {
        var read = await Create(LocalRequest.Create()).OpenAsync("  ");

        Assert.Null(read.Stream);
        Assert.Contains("空的", read.Error);
    }

    [Fact]
    public async Task 文件不存在()
    {
        var path = Path.Combine(_root, "没有这个文件.md");

        var read = await Create(LocalRequest.Create()).OpenAsync(path);

        Assert.Null(read.Stream);
        Assert.Contains("文件不存在", read.Error);
        Assert.Contains(path, read.Error);
    }

    [Fact]
    public async Task 太大的文件不读()
    {
        var path = Path.Combine(_root, "太大.bin");

        await using (var big = File.Create(path))
        {
            big.SetLength(LocalFileAccess.MaxFileBytes + 1);
        }

        var read = await Create(LocalRequest.Create()).OpenAsync(path);

        // 本地读没有请求体可挡，得自己拦 —— 否则一个几 GB 的文件能把数据目录撑满
        Assert.Null(read.Stream);
        Assert.Contains("太大", read.Error);
    }
}

/// <summary>
/// 产物按本地路径读正文：观复与 agent 在同一台机器上时，报告不必整篇塞进工具参数。
/// </summary>
public sealed class LocalArtifactTests : IDisposable
{
    private readonly string _root = TestDirectory.Create("wb-local-artifact-");

    public void Dispose() => TestDirectory.Delete(_root);

    private static async Task<(GuanfuTestHost Host, TaskSummaryDto Task)> NewTaskAsync()
    {
        var host = new GuanfuTestHost();
        var project = await host.Projects.CreateAsync("测试项目");
        var task = await host.Tasks.CreateAsync(project.Id, "本机干的活");
        return (host, task);
    }

    private static LocalFileAccess LocalFiles() =>
        new(new HttpContextAccessor { HttpContext = LocalRequest.Create() }, new HumanTokenAccessor("t"));

    [Fact]
    public async Task 按本地路径读正文()
    {
        var (host, task) = await NewTaskAsync();
        using var _ = host;

        var path = Path.Combine(_root, "测试报告.md");
        await File.WriteAllTextAsync(path, "# 测试报告\n\n全部通过。", new UTF8Encoding(true));

        var tools = new GuanfuMcpTools(
            host.Projects, host.Tasks, host.Approvals, host.Audit, host.Dependencies, host.Exports,
            localFiles: LocalFiles());

        var artifact = await tools.AddArtifactAsync(task.Id, "测试报告", "TestReport", localPath: path);

        Assert.Equal("# 测试报告\n\n全部通过。", artifact.Content);
        Assert.Equal("TestReport", artifact.Type);
    }

    [Fact]
    public async Task 读不到就说原因()
    {
        var (host, task) = await NewTaskAsync();
        using var _ = host;

        var tools = new GuanfuMcpTools(
            host.Projects, host.Tasks, host.Approvals, host.Audit, host.Dependencies, host.Exports,
            localFiles: LocalFiles());

        // 产物没有「部分成功」：读不到就是这一次没登记上，不能悄悄记一条空内容的产物
        var ex = await Assert.ThrowsAsync<GuanfuException>(
            () => tools.AddArtifactAsync(task.Id, "测试报告", "TestReport", localPath: "相对路径.md"));

        Assert.Contains("绝对路径", ex.Message);
        Assert.False(await host.Db.Artifacts.AnyAsync(a => a.TaskId == task.Id));
    }

    [Fact]
    public async Task 远程调用不能用本地路径()
    {
        var (host, task) = await NewTaskAsync();
        using var _ = host;

        var remote = new LocalFileAccess(
            new HttpContextAccessor { HttpContext = LocalRequest.Create(remote: IPAddress.Parse("192.168.1.9")) },
            new HumanTokenAccessor("t"));

        var tools = new GuanfuMcpTools(
            host.Projects, host.Tasks, host.Approvals, host.Audit, host.Dependencies, host.Exports,
            localFiles: remote);

        var ex = await Assert.ThrowsAsync<GuanfuException>(
            () => tools.AddArtifactAsync(task.Id, "测试报告", "TestReport", localPath: "/etc/passwd"));

        Assert.Contains("只在本机可用", ex.Message);
    }

    [Fact]
    public async Task 没开启本地文件时提示换路()
    {
        var (host, task) = await NewTaskAsync();
        using var _ = host;

        var tools = new GuanfuMcpTools(
            host.Projects, host.Tasks, host.Approvals, host.Audit, host.Dependencies, host.Exports);

        var ex = await Assert.ThrowsAsync<GuanfuException>(
            () => tools.AddArtifactAsync(task.Id, "测试报告", "TestReport", localPath: "/tmp/报告.md"));

        Assert.Contains("content", ex.Message);
    }
}
