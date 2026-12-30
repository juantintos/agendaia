using System.Net;

namespace AgendaIA.Agent;

/// <summary>
/// Reintenta llamadas al LLM ante límites de uso (429) o saturación (503/529), respetando Retry-After.
/// Sin esto, un 429 a mitad de turno hace fallar la conversación y el worker la reintenta minutos después.
/// Solo espera si el total cabe en MaxEspera: más vale fallar y que el worker reintente que dejar al cliente colgado.
/// </summary>
/// <param name="maxEspera">Cuánto puede esperar en total por 429/503. Con respaldo configurado, el principal no espera
/// (TimeSpan.Zero): es más rápido pasarle el turno al respaldo que esperar a que se libere el límite.</param>
public class LlmRetryHandler(ILogger<LlmRetryHandler> log, TimeSpan maxEspera) : DelegatingHandler
{
    private const int MaxIntentos = 3;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        // El body se lee antes para poder reenviarlo.
        var body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(ct);
        var mediaType = request.Content?.Headers.ContentType;
        var esperado = TimeSpan.Zero;

        for (var intento = 1; ; intento++)
        {
            if (body is not null)
            {
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = mediaType;
            }
            var res = await base.SendAsync(request, ct);
            if (intento == 1 && await ToolMalNombradaAsync(res, ct))
            {
                // Groq rechaza con 400 la generación si el modelo llamó una herramienta que no existe ("reactar_cita").
                // Es azar del muestreo: una segunda generación casi siempre sale bien.
                log.LogWarning("LLM 400 tool_use_failed: reintento inmediato");
                res.Dispose();
                continue;
            }
            if (!Reintentable(res.StatusCode) || intento >= MaxIntentos) return res;

            var espera = RetryAfter(res) ?? TimeSpan.FromSeconds(2 * intento);
            if (esperado + espera > maxEspera) return res;

            log.LogWarning("LLM {Status}: reintento {N}/{Max} en {Seg:0.#} s", (int)res.StatusCode, intento, MaxIntentos - 1, espera.TotalSeconds);
            res.Dispose();
            await Task.Delay(espera, ct);
            esperado += espera;
        }
    }

    private static async Task<bool> ToolMalNombradaAsync(HttpResponseMessage res, CancellationToken ct)
    {
        if (res.StatusCode != HttpStatusCode.BadRequest) return false;
        await res.Content.LoadIntoBufferAsync(ct);   // se puede volver a leer si se devuelve tal cual
        return (await res.Content.ReadAsStringAsync(ct)).Contains("tool_use_failed", StringComparison.Ordinal);
    }

    private static bool Reintentable(HttpStatusCode s) =>
        s is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable || (int)s == 529;

    private static TimeSpan? RetryAfter(HttpResponseMessage res)
    {
        var ra = res.Headers.RetryAfter;
        if (ra?.Delta is { } d) return d + TimeSpan.FromMilliseconds(250);
        if (ra?.Date is { } date) return date - DateTimeOffset.UtcNow;
        return null;
    }
}
