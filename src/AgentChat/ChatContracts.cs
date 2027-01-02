using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentChat;

public static class ChatModels
{
    public const string Orchestrator = "orchestrator";

    // Only models that are actually routed are listed; do not advertise anything else.
    public static readonly IReadOnlyList<string> All = [Orchestrator];
}

public sealed record ChatCompletionRequest
{
    public string? Model { get; init; }
    public JsonElement? Messages { get; init; }
    public bool? Stream { get; init; }
}

public sealed record ModelInfo(string Id, string Object, string OwnedBy);

public sealed record ModelList(string Object, IReadOnlyList<ModelInfo> Data);

public sealed record AssistantMessage(string Role, string Content);

public sealed record CompletionChoice(int Index, AssistantMessage Message, string FinishReason);

public sealed record ChatCompletion(string Id, string Object, long Created, string Model, IReadOnlyList<CompletionChoice> Choices);

public sealed record ChunkDelta
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Role { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Content { get; init; }
}

// FinishReason is always written: null until the last chunk, as in the OpenAI wire format.
public sealed record ChunkChoice(int Index, ChunkDelta Delta, string? FinishReason);

public sealed record ChatCompletionChunk(string Id, string Object, long Created, string Model, IReadOnlyList<ChunkChoice> Choices);

public static class ChatJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower,
    };
}
