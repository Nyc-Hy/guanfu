namespace Guanfu.Domain;

/// <summary>人确认过的本机插件清单。每个项目单独启用。</summary>
public sealed class ProjectPlugin
{
    public Guid ProjectId { get; set; }
    public string PluginId { get; set; } = string.Empty;
    public string ManifestPath { get; set; } = string.Empty;
    // 清单指纹经本机凭证签名后保存，随工作区备份迁移时需要重新确认。
    public string Fingerprint { get; set; } = string.Empty;
    public Guid ActivationId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
}
