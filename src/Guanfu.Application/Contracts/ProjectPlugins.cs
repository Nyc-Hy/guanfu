using System.Text.Json;

namespace Guanfu.Application.Contracts;

public sealed record PluginParameter(
    string Name, string Label, string Type, bool Required = false, string? Description = null);

public sealed record PluginTool(
    string Id, string Name, string Description, IReadOnlyList<PluginParameter>? Parameters = null);

public sealed record PluginManifest(
    int SchemaVersion, string Id, string Name, string Version, string Command,
    IReadOnlyList<string>? Arguments, IReadOnlyList<PluginTool> Tools);

public sealed record PluginPreview(
    string ManifestPath, string ResolvedPath, string WorkingDirectory, string Command,
    string Fingerprint, PluginManifest Manifest);

public sealed record ProjectPluginStatus(
    string Id, string Name, string Version, string ManifestPath, string? Error);

public sealed record ProjectPluginTool(string PluginId, string PluginName, string Version, PluginTool Tool);

/// <summary>已启用但当前不可用的插件及原因 —— 让 agent 看得见「为什么工具清单是空的」。</summary>
public sealed record PluginIssue(string PluginId, string? Name, string ManifestPath, string Reason);

public sealed record PluginReport(string Title, string Content);

public sealed record PluginFindings(int Round, IReadOnlyList<ReviewFindingInput> Items);

public sealed record PluginOutput(
    bool Ok, string? Error, string? Summary = null, JsonElement? Data = null,
    PluginReport? Report = null, PluginFindings? Findings = null);

public sealed record PluginRunResult(
    bool Ok, string? Error, string? Summary = null, JsonElement? Data = null,
    Guid? ArtifactId = null, int? ReviewRound = null);

public sealed record PluginToolList(
    bool Ok, string? Error, IReadOnlyList<ProjectPluginTool> Tools, IReadOnlyList<PluginIssue>? Issues = null);

/// <summary>服务层返回：可用工具 + 失效插件及原因。</summary>
public sealed record ProjectPluginToolList(
    IReadOnlyList<ProjectPluginTool> Tools, IReadOnlyList<PluginIssue> Issues);
