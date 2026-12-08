using System.Text.Json.Nodes;

namespace AgendaIA.Agent;

/// <summary>Content: string, o arreglo de bloques (text / tool_use / tool_result).</summary>
public record LlmMessage(string Role, JsonNode Content);
public record LlmResponse(string StopReason, JsonArray Content);

public interface ILlmClient
{
    Task<LlmResponse> CompleteAsync(string system, IReadOnlyList<LlmMessage> messages, object[] tools, CancellationToken ct);
}
