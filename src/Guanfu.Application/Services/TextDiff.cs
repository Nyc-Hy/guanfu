namespace Guanfu.Application.Services;

public enum TextDiffKind
{
    Same = 0,
    Removed = 1,
    Added = 2
}

/// <summary>一行比较结果。<see cref="Css"/> 对应样式表里的 <c>wb-diff-context / removed / added</c>。</summary>
public sealed record TextDiffLine(TextDiffKind Kind, string Text)
{
    public string Css => Kind switch
    {
        TextDiffKind.Removed => "removed",
        TextDiffKind.Added => "added",
        _ => "context"
    };
}

/// <summary>
/// 按行比较两段文字（最长公共子序列）。
///
/// 给「版本差异」用：人改了一条记忆的结论，要一眼看出哪几行动了。
/// 纯确定性的文本比较 —— 不调模型。太长的两段不硬算（平方级的表撑不住），退回「旧的整段删、新的整段加」。
/// </summary>
public static class TextDiff
{
    /// <summary>比较表的格数上限：过了就退回整删整加，别让一次比较占掉几百兆。</summary>
    public const int MaxCells = 4_000_000;

    public static IReadOnlyList<TextDiffLine> Compare(string? oldText, string? newText, int maxCells = MaxCells)
    {
        var oldLines = Split(oldText);
        var newLines = Split(newText);

        if ((long)oldLines.Length * newLines.Length > maxCells)
        {
            return
            [
                ..oldLines.Select(line => new TextDiffLine(TextDiffKind.Removed, line)),
                ..newLines.Select(line => new TextDiffLine(TextDiffKind.Added, line))
            ];
        }

        // lengths[i, j]：旧的前 i 行与新的前 j 行的最长公共子序列长度。按行滚动即可，但回溯要整张表。
        var rows = oldLines.Length + 1;
        var columns = newLines.Length + 1;
        var lengths = new int[rows * columns];
        for (var i = oldLines.Length - 1; i >= 0; i--)
        {
            for (var j = newLines.Length - 1; j >= 0; j--)
            {
                lengths[i * columns + j] = oldLines[i] == newLines[j]
                    ? lengths[(i + 1) * columns + j + 1] + 1
                    : Math.Max(lengths[(i + 1) * columns + j], lengths[i * columns + j + 1]);
            }
        }

        var result = new List<TextDiffLine>(oldLines.Length + newLines.Length);
        int a = 0, b = 0;
        while (a < oldLines.Length && b < newLines.Length)
        {
            if (oldLines[a] == newLines[b])
            {
                result.Add(new TextDiffLine(TextDiffKind.Same, oldLines[a]));
                a++;
                b++;
            }
            else if (lengths[(a + 1) * columns + b] >= lengths[a * columns + b + 1])
            {
                result.Add(new TextDiffLine(TextDiffKind.Removed, oldLines[a]));
                a++;
            }
            else
            {
                result.Add(new TextDiffLine(TextDiffKind.Added, newLines[b]));
                b++;
            }
        }

        for (; a < oldLines.Length; a++)
        {
            result.Add(new TextDiffLine(TextDiffKind.Removed, oldLines[a]));
        }

        for (; b < newLines.Length; b++)
        {
            result.Add(new TextDiffLine(TextDiffKind.Added, newLines[b]));
        }

        return result;
    }

    /// <summary>有没有实际差异。</summary>
    public static bool HasChanges(string? oldText, string? newText) =>
        !string.Equals(Normalize(oldText), Normalize(newText), StringComparison.Ordinal);

    private static string Normalize(string? text) => text?.Replace("\r\n", "\n") ?? string.Empty;

    private static string[] Split(string? text) =>
        string.IsNullOrEmpty(text) ? [] : Normalize(text).Split('\n');
}
