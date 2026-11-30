using System.Globalization;

namespace Guanfu.Domain;

/// <summary>
/// 编号（Key）的归一化口径。
///
/// 人嘴里的「req001」和库里的「REQ-001」得认成同一个编号 ——
/// 少个连字符、大小写不同，都不该让人再猜写法。
///
/// 归一化规则：**只留字母数字并转小写**。
/// 放在 Domain 层是因为两处都要用：
/// - 应用层做「这个编号有没有被占用」的判断；
/// - 基础设施层给编号算一个归一化列，用唯一索引把并发抢号挡在数据库上。
/// 两处口径必须一致，所以只有这一份实现。
/// </summary>
public static class TaskKeys
{
    /// <summary>归一化后的编号（用于比较与唯一索引）。</summary>
    public static string Normalize(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        Span<char> buffer = stackalloc char[value.Length];
        var len = 0;

        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch))
            {
                buffer[len++] = char.ToLowerInvariant(ch);
            }
        }

        return new string(buffer[..len]);
    }

    /// <summary>
    /// 编号的排序：先按前缀，再按**数字的大小** —— 不是字符串的字典序。
    ///
    /// 编号是按「项目 + 类型」一直往下排的，过了 999 就变成四位（REQ-1000）。
    /// 按字符串排，它会排到 REQ-101 前面；交付清单、用量排行里任务就乱了序。
    /// 认不出「前缀-数字」这个形状的（手填的编号）排在同前缀的后面，彼此之间按普通字符串比。
    /// </summary>
    public static int Compare(string? left, string? right)
    {
        left ??= string.Empty;
        right ??= string.Empty;

        var byPrefix = string.Compare(PrefixOf(left), PrefixOf(right), StringComparison.OrdinalIgnoreCase);
        if (byPrefix != 0)
        {
            return byPrefix;
        }

        var leftNumber = NumberOf(left);
        var rightNumber = NumberOf(right);

        if (leftNumber is { } l && rightNumber is { } r)
        {
            return l.CompareTo(r);
        }

        if (leftNumber is not null)
        {
            return -1;
        }

        return rightNumber is not null ? 1 : string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary><see cref="Compare"/> 包成比较器，给 LINQ 的 OrderBy / ThenBy 用。</summary>
    public static readonly Comparer<string?> NaturalOrder = Comparer<string?>.Create(Compare);

    private static string PrefixOf(string key)
    {
        var dash = key.LastIndexOf('-');
        return dash > 0 ? key[..dash] : key;
    }

    private static int? NumberOf(string key)
    {
        var dash = key.LastIndexOf('-');

        // 只认纯数字：带正负号、带空格的不算编号的序号部分
        return dash > 0 && int.TryParse(key[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;
    }
}
