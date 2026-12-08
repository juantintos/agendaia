using System.Net;

namespace AgendaIA.Agent;

/// <summary>
/// Reintenta llamadas al LLM ante límites de uso (429) o saturación (503/529), respetando Retry-After.
/// Sin esto, un 429 a mitad de turno hace fallar la conversación y el worker la reintenta minutos después.
/// Solo espera si el total cabe en MaxEspera: más vale fallar y que el worker reintente que dejar al cliente colgado.
/// </summary>
public class LlmRetryHandler(ILogger<LlmRetryHandler> log) : DelegatingHandler
{
    private const int MaxIntentos = 3;
    private static readonly TimeSpan MaxEspera = TimeSpan.FromSeconds(30);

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
            if (!Reintentable(res.StatusCode) || intento >= MaxIntentos) return res;

            var espera = RetryAfter(res) ?? TimeSpan.FromSeconds(2 * intento);
            if (esperado + espera > MaxEspera) return res;

            log.LogWarning("LLM {Status}: reintento {N}/{Max} en {Seg:0.#} s", (int)res.StatusCode, intento, MaxIntentos - 1, espera.TotalSeconds);
            res.Dispose();
            await Task.Delay(espera, ct);
            esperado += espera;
        }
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
