using Guanfu.Application.Services;

namespace Guanfu.Tests;

/// <summary>
/// 命令模板分词：起外部 agent 之前要把模板拆成 argv。
/// 分号不是 shell 分隔符，引号里的空格也不是参数边界 —— 拆错一个，起的就是另一条命令。
/// </summary>
public class CommandLineTokenizerTests
{
    [Fact]
    public void 命令不会被拆成多段执行()
    {
        // 分号不是 shell 分隔符，只是普通参数 —— 走 exec 不会有第二个进程
        var tokens = CommandLineTokenizer.Tokenize("dotnet test; rm -rf /");

        Assert.Equal(new[] { "dotnet", "test;", "rm", "-rf", "/" }, tokens);
        Assert.DoesNotContain(";", tokens);
    }

    [Fact]
    public void 引号内的空格不会被拆开()
    {
        var tokens = CommandLineTokenizer.Tokenize("agent -p \"帮我做登录接口\"");

        Assert.Equal(new[] { "agent", "-p", "帮我做登录接口" }, tokens);
    }

    [Fact]
    public void 单引号与连续空格()
    {
        var tokens = CommandLineTokenizer.Tokenize("  agent   --title '修复  登录'  ");

        Assert.Equal(new[] { "agent", "--title", "修复  登录" }, tokens);
    }

    [Fact]
    public void 引号没闭合时后面的内容都算同一个参数()
    {
        var tokens = CommandLineTokenizer.Tokenize("agent -p \"没闭合 的 引号");

        Assert.Equal(new[] { "agent", "-p", "没闭合 的 引号" }, tokens);
    }
}
