using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace AgendaIA.Agent;

public class AnthropicLlmClient(HttpClient http, IOptions<LlmOptions> opt, ILogger<AnthropicLlmClient> log) : ILlmClient
{
    public async Task<LlmResponse> CompleteAsync(string system, IReadOnlyList<LlmMessage> messages, object[] tools, CancellationToken ct)
    {
        var o = opt.Value;
        // Prompt caching: Anthropic cachea el prefijo tools -> system hasta el último bloque con cache_control.
        // La hora actual va al final del system (PromptBuilder), por eso se parte ahí: lo fijo se cachea, lo variable no.
        var corte = system.LastIndexOf("# MOMENTO ACTUAL", StringComparison.Ordinal);
        var fijo = corte > 0 ? system[..corte] : system;
        var systemBlocks = new JsonArray(new JsonObject
        {
            ["type"] = "text", ["text"] = fijo, ["cache_control"] = new JsonObject { ["type"] = "ephemeral" }
        });
        if (corte > 0) systemBlocks.Add(new JsonObject { ["type"] = "text", ["text"] = system[corte..] });

        var toolsNode = JsonSerializer.SerializeToNode(tools)!.AsArray();
        if (toolsNode.Count > 0) toolsNode[^1]!["cache_control"] = new JsonObject { ["type"] = "ephemeral" };

        var body = new JsonObject
        {
            ["model"] = o.Model,
            ["max_tokens"] = o.MaxTokens,
            ["system"] = systemBlocks,
            ["messages"] = new JsonArray(messages
                .Select(m => (JsonNode)new JsonObject { ["role"] = m.Role, ["content"] = m.Content.DeepClone() })
                .ToArray()),
            ["tools"] = toolsNode
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        req.Headers.Add("x-api-key", o.ApiKey);
        req.Headers.Add("anthropic-version", "2023-06-01");

        using var res = await http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"LLM Anthropic {(int)res.StatusCode}: {text}", null, res.StatusCode);

        var json = JsonNode.Parse(text)!;
        var u = json["usage"];
        log.LogInformation("LLM {Model}: input {In} (cache leído {Read}, escrito {Write}), output {Out}",
            o.Model, (int?)u?["input_tokens"], (int?)u?["cache_read_input_tokens"], (int?)u?["cache_creation_input_tokens"], (int?)u?["output_tokens"]);
        return new LlmResponse((string?)json["stop_reason"] ?? "", (JsonArray)json["content"]!);
    }
}
