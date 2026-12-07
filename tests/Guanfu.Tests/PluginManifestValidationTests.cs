using Guanfu.Application;
using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Tests;

/// <summary>
/// 插件清单的校验报错。
///
/// 以前所有问题挤成一句「插件清单需要有效的标识、名称、版本……」，
/// 接入方只能回源码里找规则（驼峰 id 为什么被拒就是这么查出来的）。
/// 现在必须**点名到字段、带上规则、一次说完所有问题**。
/// </summary>
public sealed class PluginManifestValidationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("guanfu-manifest-test-");

    private string ManifestPath => Path.Combine(_root.FullName, "manifest.json");

    private static Project NewProject() => new() { Id = Guid.NewGuid(), Name = "插件项目" };

    private Task WriteAsync(string json) => File.WriteAllTextAsync(ManifestPath, json);

    private Task WriteAsync(PluginManifest manifest) => WriteAsync(GuanfuJson.Serialize(manifest));

    private static PluginManifest Valid(
        string id = "release-check",
        string toolId = "check",
        string parameterName = "target",
        string parameterType = "string") =>
        new(1, id, "发布检查", "1.0.0", "python3", ["check.py"],
            [new PluginTool(toolId, "检查发布配置", "检查目标环境的发布配置",
                [new PluginParameter(parameterName, "环境", parameterType, true)])]);

    [Fact]
    public async Task 合规清单能读出预览()
    {
        await WriteAsync(Valid());

        var preview = await PluginManifestReader.ReadAsync(NewProject(), ManifestPath, default);

        Assert.Equal("release-check", preview.Manifest.Id);
        Assert.Equal("python3", preview.Command);
        Assert.False(string.IsNullOrWhiteSpace(preview.Fingerprint));
    }

    [Fact]
    public async Task 驼峰标识被拒时点名到字段并给出规则与建议()
    {
        await WriteAsync(Valid(id: "cepMeta"));

        var error = await Assert.ThrowsAsync<GuanfuException>(
            () => PluginManifestReader.ReadAsync(NewProject(), ManifestPath, default));

        Assert.Contains("id「cepMeta」", error.Message);
        Assert.Contains("全小写", error.Message);
        Assert.Contains("[a-z][a-z0-9_-]{0,63}", error.Message);
        Assert.Contains("cep-meta", error.Message);
    }

    [Fact]
    public async Task 参数类型不合法时点名到具体参数并列出合法值()
    {
        await WriteAsync(Valid(parameterType: "str"));

        var error = await Assert.ThrowsAsync<GuanfuException>(
            () => PluginManifestReader.ReadAsync(NewProject(), ManifestPath, default));

        Assert.Contains("tools[0].parameters[0].type「str」", error.Message);
        Assert.Contains("string、integer、number、boolean", error.Message);
    }

    [Fact]
    public async Task 工具标识重复会被点名()
    {
        var manifest = Valid() with
        {
            Tools =
            [
                new PluginTool("check", "检查一", "说明一"),
                new PluginTool("check", "检查二", "说明二")
            ]
        };
        await WriteAsync(manifest);

        var error = await Assert.ThrowsAsync<GuanfuException>(
            () => PluginManifestReader.ReadAsync(NewProject(), ManifestPath, default));

        Assert.Contains("tools[1].id「check」", error.Message);
        Assert.Contains("重复", error.Message);
    }

    [Fact]
    public async Task 一次把清单里的所有问题都说完()
    {
        var manifest = new PluginManifest(
            2, "CepMeta", "", "1.0.0", "python3", null,
            [new PluginTool("Check", "检查", "说明",
                [new PluginParameter("Target", "环境", "str", true)])]);
        await WriteAsync(manifest);

        var error = await Assert.ThrowsAsync<GuanfuException>(
            () => PluginManifestReader.ReadAsync(NewProject(), ManifestPath, default));

        // schemaVersion、id、name、工具 id、参数 name、参数 type —— 六处都得在
        Assert.Contains("schemaVersion 必须是 1", error.Message);
        Assert.Contains("id「CepMeta」", error.Message);
        Assert.Contains("name 缺失", error.Message);
        Assert.Contains("tools[0].id「Check」", error.Message);
        Assert.Contains("tools[0].parameters[0].name「Target」", error.Message);
        Assert.Contains("tools[0].parameters[0].type「str」", error.Message);
        Assert.Contains("6 处不合规", error.Message);
    }

    [Fact]
    public async Task 没声明工具时说出收到了几个()
    {
        await WriteAsync(Valid() with { Tools = [] });

        var error = await Assert.ThrowsAsync<GuanfuException>(
            () => PluginManifestReader.ReadAsync(NewProject(), ManifestPath, default));

        Assert.Contains("tools 必须声明 1 至 20 个工具（收到 0 个）", error.Message);
    }

    [Fact]
    public async Task 字段名拼错时点名到缺失的那个字段()
    {
        // 字段名大小写不敏感（SchemaVersion 也读得进来），但**拼错**就等于没填
        await WriteAsync("""
            {"schemaVersion": 1, "id": "release-check", "nmae": "发布检查", "version": "1.0.0",
             "command": "python3", "arguments": ["check.py"],
             "tools": [{"id": "check", "name": "检查", "description": "说明"}]}
            """);

        var error = await Assert.ThrowsAsync<GuanfuException>(
            () => PluginManifestReader.ReadAsync(NewProject(), ManifestPath, default));

        Assert.Contains("name 缺失", error.Message);
    }

    [Fact]
    public async Task 字段名大小写不同也能读进来()
    {
        await WriteAsync("""
            {"SchemaVersion": 1, "id": "release-check", "name": "发布检查", "version": "1.0.0",
             "command": "python3", "arguments": ["check.py"],
             "tools": [{"id": "check", "name": "检查", "description": "说明"}]}
            """);

        var preview = await PluginManifestReader.ReadAsync(NewProject(), ManifestPath, default);

        Assert.Equal(1, preview.Manifest.SchemaVersion);
        Assert.Equal("发布检查", preview.Manifest.Name);
    }

    [Fact]
    public async Task 语法坏掉的JSON报出不是合法JSON()
    {
        await WriteAsync("{ \"id\": \"release-check\", }");

        var error = await Assert.ThrowsAsync<GuanfuException>(
            () => PluginManifestReader.ReadAsync(NewProject(), ManifestPath, default));

        Assert.Contains("不是合法的 JSON", error.Message);
        Assert.Contains("点名到那个字段", error.Message);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
