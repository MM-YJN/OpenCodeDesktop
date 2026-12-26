using System.Text.Json;

using OpenCodeDesktop.Core.Workspaces;

namespace OpenCodeDesktop.Infrastructure.Workspaces;

public sealed partial class OpenCodeWorkspaceConnection
{
    public Task UpdateDeliveryAsync(string id, string inputId, InputDelivery delivery, CancellationToken cancellationToken)
    {
        string mode = delivery switch
        {
            InputDelivery.Queue => "queue",
            InputDelivery.Steer => "steer",
            _ => throw new ArgumentOutOfRangeException(nameof(delivery)),
        };
        return Mutation(HttpMethod.Patch, InputPath(id, inputId), new { delivery = mode }, cancellationToken);
    }

    public Task CancelInputAsync(string id, string inputId, CancellationToken cancellationToken) => Mutation(
        HttpMethod.Delete, InputPath(id, inputId), null, cancellationToken);

    private static string InputPath(string id, string inputId)
    {
        if (string.IsNullOrWhiteSpace(inputId) || inputId is "." or "..")
        {
            throw Protocol();
        }
        return Path(id) + "/inbox/" + Escape(inputId);
    }

    private static QueuedInput[] ReadInbox(JsonElement data, string sessionId)
    {
        HashSet<string> ids = new(StringComparer.Ordinal);
        List<QueuedInput> inputs = [];
        foreach (JsonElement entry in data.EnumerateArray())
        {
            string id = Required(entry, "id");
            if (!ids.Add(id) || Required(entry, "sessionID") != sessionId)
            {
                throw Protocol();
            }

            InputDelivery delivery = StringField(entry, "delivery") switch
            {
                "queue" => InputDelivery.Queue,
                "steer" => InputDelivery.Steer,
                _ => InputDelivery.Unknown,
            };
            double? created = entry.TryGetProperty("time", out JsonElement time) && time.ValueKind == JsonValueKind.Object
                ? Number(time, "created") : null;
            JsonElement payload = StringField(entry, "type") == "user" && entry.TryGetProperty("payload", out JsonElement p) ? p : default;
            string? text = StringField(payload, "text");
            List<string> names = [];
            bool supported = text is not null && created.HasValue && double.IsFinite(created.Value) &&
                time.EnumerateObject().All(f => f.Name == "created") && delivery != InputDelivery.Unknown &&
                id.StartsWith("msg_", StringComparison.Ordinal) &&
                entry.EnumerateObject().All(f => f.Name is "id" or "sessionID" or "type" or "payload" or "time" or "delivery") &&
                payload.EnumerateObject().All(f => f.Name is "text" or "files");
            if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("files", out JsonElement files))
            {
                if (files.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement file in files.EnumerateArray())
                    {
                        supported &= ReadFileLabel(file, names);
                    }
                }
                else
                {
                    supported = false;
                }
            }
            inputs.Add(new(id, sessionId, created ?? 0, delivery, text, names.AsReadOnly(), supported));
        }
        return [.. inputs];
    }

    // Only a display name crosses the boundary. Never decode file contents or expose a source URI.
    private static bool ReadFileLabel(JsonElement file, List<string> names)
    {
        string? name = StringField(file, "name");
        bool named = !string.IsNullOrWhiteSpace(name) && name.Length <= 255 && !name.Any(char.IsControl) &&
            name.AsSpan().IndexOfAny('/', '\\', ':') < 0;
        names.Add(named ? name! : "Attachment");
        return StringField(file, "mime")?.StartsWith("text/", StringComparison.Ordinal) == true &&
            (named || !file.TryGetProperty("name", out _)) &&
            file.TryGetProperty("data", out JsonElement data) && data.ValueKind == JsonValueKind.String &&
            file.TryGetProperty("source", out JsonElement source) && IsKnownSource(source) &&
            file.EnumerateObject().All(f => f.Name is "data" or "mime" or "source" or "name");
    }

    private static bool IsKnownSource(JsonElement source) => StringField(source, "type") switch
    {
        "inline" => source.EnumerateObject().All(f => f.Name == "type"),
        "uri" => source.TryGetProperty("uri", out JsonElement uri) && uri.ValueKind == JsonValueKind.String &&
            source.EnumerateObject().All(f => f.Name is "type" or "uri"),
        _ => false,
    };
}
