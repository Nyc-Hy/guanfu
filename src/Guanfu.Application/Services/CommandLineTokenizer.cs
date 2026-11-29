using System.Text;

namespace Guanfu.Application.Services;

/// <summary>
/// 把命令行拆成可执行文件 + 参数。不走 shell，引号里的空格算同一个参数，引号本身不进结果。
///
/// <see cref="IAgentLauncher.ExpandArguments"/> 靠它把项目配置的命令模板拆成 argv ——
/// 起进程只认 argv，不认拼出来的字符串。
/// </summary>
internal static class CommandLineTokenizer
{
    internal static IReadOnlyList<string> Tokenize(string command)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        var quoteChar = '\0';

        foreach (var c in command)
        {
            if (inQuotes)
            {
                if (c == quoteChar)
                {
                    inQuotes = false;
                }
                else
                {
                    current.Append(c);
                }

                continue;
            }

            if (c is '"' or '\'')
            {
                inQuotes = true;
                quoteChar = c;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(c);
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }
}
