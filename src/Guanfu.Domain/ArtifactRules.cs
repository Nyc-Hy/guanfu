namespace Guanfu.Domain;

/// <summary>
/// 产物登记的口径，应用层与工具层共用这一份。
/// </summary>
public static class ArtifactRules
{
    /// <summary>
    /// 哪些类型的产物是「同一个标题只有一份活着的东西」—— 同标题重传算改它
    /// （出一版新的，旧版留在历史里）。
    ///
    /// 不在里面的每一条都是独立的东西：SQL 脚本、脚本、发布记录、截图、提交、代码变更 ——
    /// 两个同名脚本、两次同名发布各是各的，合成新版本会把前一条从「当前版本」上挤下去，
    /// 发版包与交付清单里就少一份。要改旧的那条按 artifactId 改。
    /// </summary>
    public static bool RevisesByTitle(ArtifactType type) =>
        type is ArtifactType.Plan or ArtifactType.DesignDoc or ArtifactType.TestReport or ArtifactType.Document;
}
