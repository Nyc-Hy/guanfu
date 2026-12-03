using System.Text.Json;

namespace Guanfu.Application.Contracts;

public sealed record ApprovalSqlDetails(Guid? ConnectionId, string? Server, string? Database, string Sql)
{
    public static ApprovalSqlDetails? Read(string toolName, string? payload)
    {
        if (toolName != "db_execute" || string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(payload);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || ReadString(root, "sql") is not { } sql)
            {
                return null;
            }

            Guid? connectionId = Guid.TryParse(ReadString(root, "connectionId"), out var id) ? id : null;
            return new ApprovalSqlDetails(connectionId, ReadString(root, "server"), ReadString(root, "database"), sql);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
