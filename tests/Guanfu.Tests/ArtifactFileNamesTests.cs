using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Tests;

/// <summary>
/// 产物落成文件时的名字：交付包与「下载」是同一份口径。
/// 下载多一步 —— 标题里没有扩展名的按类型补（「建表脚本」落成「建表脚本.sql」，交给 DBA 直接能跑）。
/// </summary>
public class ArtifactFileNamesTests
{
    [Theory]
    [InlineData("建表脚本", null, ArtifactType.SqlScript, "建表脚本.sql")]
    [InlineData("设计说明", null, ArtifactType.DesignDoc, "设计说明.md")]
    [InlineData("上线步骤", null, ArtifactType.DeployRecord, "上线步骤.md")]
    [InlineData("接口约定", null, ArtifactType.Document, "接口约定.md")]
    [InlineData("工具", null, ArtifactType.Script, "工具")]
    [InlineData("首页", null, ArtifactType.Screenshot, "首页")]
    public void 下载时标题没有扩展名就按类型补(string title, string? externalPath, ArtifactType type, string expected)
        => Assert.Equal(expected, ArtifactFileNames.ForDownload(title, externalPath, type));

    [Theory]
    [InlineData("迁移.sql", null, ArtifactType.SqlScript, "迁移.sql")]
    [InlineData("v1.2 说明", null, ArtifactType.Document, "v1.2 说明.md")]
    [InlineData("截图", "/tmp/a/shot.png", ArtifactType.Screenshot, "截图.png")]
    [InlineData("报表.xlsx", "/home/me/report.xlsx", ArtifactType.Other, "报表.xlsx")]
    [InlineData("", null, ArtifactType.SqlScript, "产物.sql")]
    public void 标题自带扩展名或外部路径上有就不重复补(string title, string? externalPath, ArtifactType type, string expected)
        => Assert.Equal(expected, ArtifactFileNames.ForDownload(title, externalPath, type));

    [Theory]
    [InlineData("a/b:c*d?.sql", ArtifactType.SqlScript, "a_b_c_d_.sql")]
    [InlineData("  计划  ", ArtifactType.Plan, "计划.md")]
    [InlineData("...", ArtifactType.Other, "未命名")]
    [InlineData("阶段一.", ArtifactType.Plan, "阶段一.md")]
    public void 文件名里不能用的字符换成下划线(string title, ArtifactType type, string expected)
        => Assert.Equal(expected, ArtifactFileNames.ForDownload(title, null, type));

    [Fact]
    public void 交付包里的名字不补扩展名()
    {
        // 包里的名字与清单已经对得上，不动它 —— 补了名字就和老包里的清单不一样了
        Assert.Equal("建表脚本", ArtifactFileNames.Of("建表脚本", null));
        Assert.Equal("建表脚本.sql", ArtifactFileNames.Of("建表脚本", "/tmp/x/init.sql"));
        Assert.Equal("迁移.sql", ArtifactFileNames.Of("迁移.sql", "/tmp/x/init.sql"));
        Assert.Equal("产物", ArtifactFileNames.Of("  ", null));
        Assert.Equal("未命名", ArtifactFileNames.Sanitize(" ... "));
    }
}
