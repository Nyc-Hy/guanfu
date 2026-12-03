namespace Guanfu.Domain;

/// <summary>人确认过的本机插件清单。每个项目单独启用。</summary>
public sealed class ProjectPlugin
{
    public Guid ProjectId { get; set; }
    public string PluginId { get; set; } = string.Empty;
    public string ManifestPath { get; set; } = string.Empty;
    public string Fingerprint { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
}
