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

public sealed record PluginReport(string Title, string Content);

public sealed record PluginFindings(int Round, IReadOnlyList<ReviewFindingInput> Items);

public sealed record PluginOutput(
    bool Ok, string? Error, string? Summary = null, JsonElement? Data = null,
    PluginReport? Report = null, PluginFindings? Findings = null);

public sealed record PluginRunResult(
    bool Ok, string? Error, string? Summary = null, JsonElement? Data = null,
    Guid? ArtifactId = null, int? ReviewRound = null);

public sealed record PluginToolList(bool Ok, string? Error, IReadOnlyList<ProjectPluginTool> Tools);
