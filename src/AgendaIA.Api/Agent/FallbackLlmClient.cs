using System.Net;

namespace AgendaIA.Agent;

/// <summary>
/// Usa el LLM principal y, si falla (límite de uso, caída, timeout, respuesta inválida), repite la misma llamada con
/// el respaldo. Cada llamada es independiente y el historial va completo en cada una, así que un turno puede empezar
/// en un proveedor y terminar en el otro sin que el orquestador se entere.
/// Tras un 429 del principal, las siguientes llamadas van directo al respaldo durante PausaPrincipalSegundos.
/// </summary>
public class FallbackLlmClient(ILlmClient principal, ILlmClient respaldo, TimeSpan pausaPrincipal, TimeProvider clock,
    ILogger<FallbackLlmClient> log) : ILlmClient
{
    // Compartido entre scopes: el límite de uso es de la cuenta, no de la conversación.
    private static long _principalPausadoHastaTicks;

    public async Task<LlmResponse> CompleteAsync(string system, IReadOnlyList<LlmMessage> messages, object[] tools, CancellationToken ct)
    {
        var ahora = clock.GetUtcNow().UtcTicks;
        if (ahora >= Interlocked.Read(ref _principalPausadoHastaTicks))
        {
            try { return await principal.CompleteAsync(system, messages, tools, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            {
                if (ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests })
                    Interlocked.Exchange(ref _principalPausadoHastaTicks, clock.GetUtcNow().Add(pausaPrincipal).UtcTicks);
                log.LogWarning("LLM principal falló ({Error}); uso el respaldo", Resumen(ex));
            }
        }
        return await respaldo.CompleteAsync(system, messages, tools, ct);
    }

    private static string Resumen(Exception ex) => ex switch
    {
        TaskCanceledException => "timeout",
        HttpRequestException { StatusCode: { } s } => $"HTTP {(int)s}",
        _ => ex.GetType().Name,
    };
}
