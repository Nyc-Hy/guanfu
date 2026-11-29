namespace Guanfu.Tests;

/// <summary>
/// 在 Razor 源码里找「显式表达式后面直接跟了方法调用」的地方。
///
/// Razor 的显式表达式 <c>@(…)</c> **只包含括号平衡以内的东西**：
/// <c>title="@(a ?? b).ToString(fmt)"</c> 的括号只包住了 <c>a ?? b</c>，
/// 后面的 <c>.ToString(</c> 掉到表达式外面，被原样拼进属性值 ——
/// 界面上就露出一截代码，而编译器不报错也不警告（BUG-003 踩过）。
///
/// 这种写法没有正当用途，所以命中一处就是一处错。
/// 只给 <see cref="RazorMarkupConventionTests"/> 用，不是产品代码。
/// </summary>
internal static class RazorSourceScanner
{
    /// <param name="Line">从 1 数起的行号。</param>
    /// <param name="Snippet">所在那一行（去掉首尾空白），给人定位用。</param>
    internal readonly record struct Hit(int Line, string Snippet);

    public static IReadOnlyList<Hit> FindMethodCallsAfterExplicitExpression(string source)
    {
        var hits = new List<Hit>();
        var i = 0;

        while (i < source.Length)
        {
            // Razor 注释里的示例代码不算
            if (source.AsSpan(i).StartsWith("@*", StringComparison.Ordinal))
            {
                var end = source.IndexOf("*@", i + 2, StringComparison.Ordinal);
                i = end < 0 ? source.Length : end + 2;
                continue;
            }

            if (source[i] == '@' && i + 1 < source.Length && source[i + 1] == '(')
            {
                var close = FindClosingParen(source, open: i + 1);
                if (close < 0)
                {
                    i += 2;
                    continue;
                }

                if (IsMethodCallStartingAt(source, close + 1))
                {
                    hits.Add(new Hit(
                        Line: source.AsSpan(0, i).Count('\n') + 1,
                        Snippet: LineOf(source, i)));
                }

                i = close + 1;
                continue;
            }

            i++;
        }

        return hits;
    }

    /// <summary>
    /// 从 <paramref name="position"/> 起是不是「.方法(」。
    /// <c>@(x).pdf</c> 这种「表达式 + 字面后缀」是合法用法，不带括号就不算。
    /// </summary>
    private static bool IsMethodCallStartingAt(string source, int position)
    {
        if (position >= source.Length || source[position] != '.')
        {
            return false;
        }

        var name = position + 1;
        while (name < source.Length && (char.IsLetterOrDigit(source[name]) || source[name] == '_'))
        {
            name++;
        }

        return name > position + 1 && name < source.Length && source[name] == '(';
    }

    /// <summary>
    /// 找 <paramref name="open"/> 那个左括号配对的右括号。
    /// 括号里的引号一定是 C# 字符串（外面的 HTML 属性引号不在这段里），
    /// 字符串里的括号不参与平衡。找不到配对返回 -1。
    /// </summary>
    private static int FindClosingParen(string source, int open)
    {
        var depth = 1;
        var i = open + 1;

        while (i < source.Length)
        {
            switch (source[i])
            {
                case '"':
                    var endQuote = source.IndexOf('"', i + 1);
                    if (endQuote < 0)
                    {
                        return -1;
                    }
                    i = endQuote + 1;
                    continue;

                case '(':
                    depth++;
                    break;

                case ')':
                    depth--;
                    if (depth == 0)
                    {
                        return i;
                    }
                    break;
            }

            i++;
        }

        return -1;
    }

    private static string LineOf(string source, int position)
    {
        var start = source.LastIndexOf('\n', position) + 1;
        var end = source.IndexOf('\n', position);
        if (end < 0)
        {
            end = source.Length;
        }

        return source[start..end].Trim();
    }
}
