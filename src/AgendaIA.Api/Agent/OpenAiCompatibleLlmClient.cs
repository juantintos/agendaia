using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace AgendaIA.Agent;

/// <summary>
/// Cliente para APIs compatibles con OpenAI Chat Completions (Groq u otras).
/// El orquestador trabaja en formato Anthropic (bloques text / tool_use / tool_result); aquí se traduce
/// de ida y de vuelta, así que el resto del código no cambia.
/// </summary>
public class OpenAiCompatibleLlmClient(HttpClient http, IOptions<LlmOptions> opt, ILogger<OpenAiCompatibleLlmClient> log) : ILlmClient
{
    public async Task<LlmResponse> CompleteAsync(string system, IReadOnlyList<LlmMessage> messages, object[] tools, CancellationToken ct)
    {
        var o = opt.Value;
        var body = new JsonObject
        {
            ["model"] = o.Model,
            ["max_tokens"] = o.MaxTokens,
            ["temperature"] = 0.2,
            ["messages"] = ToOpenAiMessages(system, messages),
            ["tools"] = ToOpenAiTools(tools)
        };
        if (!string.IsNullOrWhiteSpace(o.ReasoningEffort)) body["reasoning_effort"] = o.ReasoningEffort;

        using var req = new HttpRequestMessage(HttpMethod.Post, o.BaseUrl.TrimEnd('/') + "/chat/completions")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(o.ApiKey)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", o.ApiKey.Trim());

        if (log.IsEnabled(LogLevel.Debug)) log.LogDebug("LLM request: {Body}", body.ToJsonString());
        var t0 = DateTime.UtcNow;
        using var res = await http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"LLM {(int)res.StatusCode}: {text}");

        var json = JsonNode.Parse(text)!;
        var msg = json["choices"]![0]!["message"]!;
        var u = json["usage"];
        log.LogInformation("LLM {Model} respondió en {Ms} ms: prompt {In} (cacheados {Cached}), output {Out}", o.Model,
            (int)(DateTime.UtcNow - t0).TotalMilliseconds, (int?)u?["prompt_tokens"],
            (int?)u?["prompt_tokens_details"]?["cached_tokens"] ?? 0, (int?)u?["completion_tokens"]);
        return FromOpenAi(msg);
    }

    private static JsonArray ToOpenAiTools(object[] tools)
    {
        var arr = new JsonArray();
        foreach (var t in JsonSerializer.SerializeToNode(tools)!.AsArray())
            arr.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = t!["name"]!.DeepClone(),
                    ["description"] = t["description"]!.DeepClone(),
                    ["parameters"] = t["input_schema"]!.DeepClone()
                }
            });
        return arr;
    }

    private static JsonArray ToOpenAiMessages(string system, IReadOnlyList<LlmMessage> messages)
    {
        var arr = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = system } };
        foreach (var m in messages)
        {
            if (m.Content is not JsonArray blocks)
            {
                arr.Add(new JsonObject { ["role"] = m.Role, ["content"] = m.Content.DeepClone() });
                continue;
            }

            var bs = blocks.OfType<JsonObject>().ToList();
            if (m.Role == "assistant")
            {
                var calls = new JsonArray(bs.Where(b => (string?)b["type"] == "tool_use").Select(b => (JsonNode)new JsonObject
                {
                    ["id"] = (string?)b["id"],
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = (string?)b["name"], ["arguments"] = b["input"]?.ToJsonString() ?? "{}" }
                }).ToArray());
                var a = new JsonObject { ["role"] = "assistant", ["content"] = JoinText(bs) };
                if (calls.Count > 0) a["tool_calls"] = calls;
                arr.Add(a);
            }
            else
            {
                foreach (var r in bs.Where(b => (string?)b["type"] == "tool_result"))
                    arr.Add(new JsonObject
                    {
                        ["role"] = "tool", ["tool_call_id"] = (string?)r["tool_use_id"],
                        ["content"] = r["content"] is JsonValue v ? v.ToString() : r["content"]?.ToJsonString() ?? ""
                    });
                var userText = JoinText(bs);
                if (userText.Length > 0) arr.Add(new JsonObject { ["role"] = "user", ["content"] = userText });
            }
        }
        return arr;
    }

    private static string JoinText(IEnumerable<JsonObject> blocks) =>
        string.Join("\n", blocks.Where(b => (string?)b["type"] == "text").Select(b => (string?)b["text"]));

    private static LlmResponse FromOpenAi(JsonNode msg)
    {
        var content = new JsonArray();
        var text = ((string?)msg["content"] ?? "").Trim();
        if (text.Length > 0) content.Add(new JsonObject { ["type"] = "text", ["text"] = text });

        var calls = msg["tool_calls"] as JsonArray ?? [];
        foreach (var c in calls.OfType<JsonObject>())
        {
            var f = c["function"]!;
            var args = f["arguments"];
            JsonNode input;
            try
            {
                // OpenAI manda los argumentos como string JSON; algunos servidores, como objeto.
                input = args is JsonValue s && s.TryGetValue<string>(out var str)
                    ? JsonNode.Parse(string.IsNullOrWhiteSpace(str) ? "{}" : str)!
                    : args?.DeepClone() ?? new JsonObject();
            }
            catch (JsonException) { input = new JsonObject(); }   // argumentos mal formados: la tool responderá con error de validación

            content.Add(new JsonObject
            {
                ["type"] = "tool_use",
                ["id"] = (string?)c["id"] is { Length: > 0 } id ? id : "call_" + Guid.NewGuid().ToString("N")[..12],
                ["name"] = (string?)f["name"],
                ["input"] = input
            });
        }
        return new LlmResponse(calls.Count > 0 ? "tool_use" : "end_turn", content);
    }
}
