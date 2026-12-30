using AgendaIA.Agent;
using AgendaIA.Data;
using AgendaIA.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgendaIA.Workers;

/// <summary>
/// Debounce multi-instancia basado en BD: cada segundo busca conversaciones con mensajes entrantes sin procesar
/// cuyo último mensaje tenga más de N segundos, reclama la conversación con un UPDATE atómico y la procesa.
/// Así "Hola" / "Quiero cita" / "Para mañana" llegan juntos a una sola llamada al LLM.
/// </summary>
public class ConversationProcessorWorker(
    IServiceScopeFactory scopes, IOptions<AgentOptions> opt, TimeProvider clock, ILogger<ConversationProcessorWorker> log)
    : BackgroundService
{
    /// <summary>Un lock más viejo que esto se considera abandonado (instancia caída) y se puede reclamar.</summary>
    public static readonly TimeSpan StaleLock = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stop))
        {
            try { await TickAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogError(ex, "Error en el ciclo del procesador de conversaciones"); }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var claimed = new List<long>();
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AgendaDbContext>();
            var now = clock.GetUtcNow().UtcDateTime;
            var threshold = now.AddSeconds(-opt.Value.DebounceSeconds);
            var staleLock = now - StaleLock;

            var candidates = await (
                from m in db.Mensajes
                where !m.Procesado && m.Direccion == DireccionMensaje.Entrante
                join c in db.Conversaciones on m.ConversacionId equals c.Id
                where c.EstadoBot == EstadoBot.Activo && (c.ProcesandoDesdeUTC == null || c.ProcesandoDesdeUTC < staleLock)
                join t in db.Tenants on c.TenantId equals t.Id
                // Pausa general del dueño (comando PAUSA): calla a los clientes, no al propio dueño.
                where t.BotPausadoDesdeUTC == null || c.ClienteTelefono == t.TelefonoDueno
                group m by m.ConversacionId into g
                where g.Max(x => x.CreadoUTC) <= threshold
                select g.Key).Take(50).ToListAsync(ct);

            foreach (var id in candidates)
            {
                var rows = await db.Conversaciones
                    .Where(c => c.Id == id && c.EstadoBot == EstadoBot.Activo && (c.ProcesandoDesdeUTC == null || c.ProcesandoDesdeUTC < staleLock))
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.ProcesandoDesdeUTC, now), ct);
                if (rows == 1) claimed.Add(id);   // otra instancia pudo reclamarla antes
            }
        }

        await Parallel.ForEachAsync(claimed, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (id, token) =>
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<AgentOrchestrator>().ProcessAsync(id, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                log.LogError(ex, "Fallo procesando conversación {Id}", id);
                try
                {
                    await using var scope = scopes.CreateAsyncScope();   // scope limpio: el anterior pudo quedar con estado inválido
                    await scope.ServiceProvider.GetRequiredService<AgentOrchestrator>().OnFailureAsync(id, ex, token);
                }
                catch (Exception ex2) { log.LogError(ex2, "Fallo registrando el error de la conversación {Id}", id); }
            }
        });
    }
}
