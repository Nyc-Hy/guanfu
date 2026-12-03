namespace Guanfu.Application.Contracts;

public sealed record DeliveryItemChange(string Title, string Source, string Change,
    int? PreviousVersion, int? CurrentVersion);

/// <summary>比较所选交付材料，自动生成的报告与清单由打包时生成。</summary>
public static class DeliveryComparison
{
    public static IReadOnlyList<DeliveryItemChange> Compare(
        IReadOnlyList<DeliveryCandidateDto> selected, DeliveryPackageDto previous)
    {
        var remaining = previous.Items.Where(i => i.ItemId.HasValue ||
            i.Kind is not ("任务评审报告" or "版本总览" or "发布说明" or "执行顺序")).ToList();
        var changes = new List<DeliveryItemChange>();
        foreach (var current in selected)
        {
            var old = remaining.FirstOrDefault(i => i.ItemId == current.ItemId);
            // 老包没有来源 ID，以同来源、同标题唯一匹配，重名时保留为待确认。
            var legacy = remaining.Where(i => i.ItemId is null && i.Title == current.Title &&
                i.TaskKey == current.TaskKey && i.MilestoneName == current.MilestoneName).ToList();
            old ??= legacy.FirstOrDefault();
            var ambiguous = old?.ItemId is null && previous.Items.Count(i => i.ItemId is null &&
                i.Title == current.Title && i.TaskKey == current.TaskKey && i.MilestoneName == current.MilestoneName) > 1;
            var change = "added";
            if (old is not null)
            {
                remaining.Remove(old);
                change = ambiguous || old.Sha256 is null || current.Sha256 is null ? "unknown" :
                    old.Sha256 != current.Sha256 || old.ArtifactVersion != current.ArtifactVersion ||
                    old.Title != current.Title || old.TaskKey != current.TaskKey ||
                    old.MilestoneName != current.MilestoneName ? "modified" : "unchanged";
            }
            changes.Add(new(current.Title, UiText.DeliverySource(current.TaskKey, current.MilestoneName),
                change, old?.ArtifactVersion, current.ArtifactVersion));
        }
        changes.AddRange(remaining.Select(old => new DeliveryItemChange(old.Title,
            UiText.DeliverySource(old.TaskKey, old.MilestoneName), "removed", old.ArtifactVersion, null)));
        return changes;
    }
}
