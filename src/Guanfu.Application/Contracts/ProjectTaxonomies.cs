using Guanfu.Domain;

namespace Guanfu.Application.Contracts;

public sealed record TaxonomyOption(string Key, string Label);
public sealed record FindingStatusOption(string Key, string Label, bool Terminal = false);

public sealed record ReviewFindingTaxonomy(
    IReadOnlyList<TaxonomyOption> Severities,
    IReadOnlyList<FindingStatusOption> Statuses,
    string InitialStatus)
{
    public static ReviewFindingTaxonomy Default { get; } = new(
        Array.AsReadOnly(new TaxonomyOption[]
        {
            new("critical", "严重"), new("high", "高"), new("medium", "中"), new("low", "低"), new("info", "提示")
        }),
        Array.AsReadOnly(new FindingStatusOption[]
        {
            new("open", "待裁决"), new("confirmed", "已确认"), new("fixed", "已修复，待复核"),
            new("verified", "已复核", true), new("rejected", "已驳回", true)
        }), "open");

    public static ReviewFindingTaxonomy Read(string? json) =>
        json is null ? Default : GuanfuJson.Deserialize<ReviewFindingTaxonomy>(json) ?? Default;

    public void Validate()
    {
        ProjectTaxonomyRules.Validate(Severities, o => o?.Key, o => o?.Label, "发现项等级");
        ProjectTaxonomyRules.Validate(Statuses, o => o?.Key, o => o?.Label, "发现项状态");
        if (!Statuses.Any(s => s.Key == InitialStatus && !s.Terminal) || !Statuses.Any(s => s.Terminal))
        {
            throw new GuanfuException("请选择一个非终态作为初始状态，并至少定义一个终态。");
        }
    }
}

public sealed record ReleaseScriptTaxonomy(IReadOnlyList<TaxonomyOption> Categories, bool ReverseRollback = true)
{
    public static ReleaseScriptTaxonomy Default { get; } = new(Array.AsReadOnly(new TaxonomyOption[]
    {
        new("ddl", "结构变更"), new("dml", "数据变更"), new("config", "配置"),
        new("perm", "权限"), new("rollback", "回滚")
    }));

    public static ReleaseScriptTaxonomy Read(string? json) =>
        json is null ? Default : GuanfuJson.Deserialize<ReleaseScriptTaxonomy>(json) ?? Default;

    public void Validate() =>
        ProjectTaxonomyRules.Validate(Categories, o => o?.Key, o => o?.Label, "脚本分类");
}

internal static class ProjectTaxonomyRules
{
    public static void Validate<T>(
        IReadOnlyList<T>? items, Func<T, string?> key, Func<T, string?> label, string name)
    {
        if (items is not { Count: >= 1 and <= 40 } ||
            items.Any(o => !ValidKey(key(o)) || string.IsNullOrWhiteSpace(label(o)) || label(o)!.Length > 60) ||
            items.Select(key).Distinct(StringComparer.Ordinal).Count() != items.Count)
        {
            throw new GuanfuException($"请为{name}设置 1 至 40 个不同的键。键须以小写字母开头，只含小写字母、数字、短横线或下划线，最多 32 字符。每项须有名称。");
        }
    }

    private static bool ValidKey(string? key) =>
        key is { Length: >= 1 and <= 32 } && key[0] is >= 'a' and <= 'z' &&
        key.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_');
}
