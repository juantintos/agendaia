using AgendaIA.Data;
using AgendaIA.Domain;
using AgendaIA.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgendaIA.Workers;

/// <summary>
/// Cada 15 min reactiva las conversaciones en pausa (PausadoPorHumano) que llevan Agent:ReactivarPausaHoras sin
/// mensajes ni pausa nueva, y avisa al dueño. Así un cliente no se queda sin respuesta para siempre si el dueño
/// olvida escribir SIGUE. La pausa general del negocio (comando PAUSA sin número) no expira: es una decisión del dueño.
/// La reactivación es un UPDATE condicionado, así que dos instancias no avisan dos veces.
/// </summary>
public class PauseExpiryWorker(
    IServiceScopeFactory scopes, IOptions<AgentOptions> opt, TimeProvider clock, ILogger<PauseExpiryWorker> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (opt.Value.ReactivarPausaHoras <= 0) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
        do
        {
            try { await RunAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex) { log.LogError(ex, "Error en PauseExpiryWorker"); }
        }
        while (await timer.WaitForNextTickAsync(stop));
    }

    internal async Task RunAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AgendaDbContext>();
        var owner = scope.ServiceProvider.GetRequiredService<OwnerChannel>();
        var horas = opt.Value.ReactivarPausaHoras;
        var limite = clock.GetUtcNow().UtcDateTime.AddHours(-horas);

        // Pausadas cuyo último movimiento (pausa o mensaje en cualquier dirección) es anterior al límite.
        var vencidas = await db.Conversaciones.AsNoTracking()
            .Where(c => c.EstadoBot == EstadoBot.PausadoPorHumano
                        && (c.PausadoDesdeUTC == null || c.PausadoDesdeUTC < limite)
                        && !db.Mensajes.Any(m => m.ConversacionId == c.Id && m.CreadoUTC >= limite))
            .Select(c => new { c.Id, c.TenantId, c.ClienteTelefono })
            .Take(200).ToListAsync(ct);
        if (vencidas.Count == 0) return;

        var reactivadas = new List<(long TenantId, string Tel)>();
        foreach (var v in vencidas)
        {
            var rows = await db.Conversaciones
                .Where(c => c.Id == v.Id && c.EstadoBot == EstadoBot.PausadoPorHumano
                            && (c.PausadoDesdeUTC == null || c.PausadoDesdeUTC < limite)
                            && !db.Mensajes.Any(m => m.ConversacionId == c.Id && m.CreadoUTC >= limite))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.EstadoBot, EstadoBot.Activo)
                    .SetProperty(c => c.MotivoPausa, (string?)null)
                    .SetProperty(c => c.PausadoDesdeUTC, (DateTime?)null)
                    .SetProperty(c => c.IntentosProceso, 0), ct);
            if (rows == 1) reactivadas.Add((v.TenantId, v.ClienteTelefono));
        }
        log.LogInformation("Reactivadas {N} conversaciones tras {H} h en pausa", reactivadas.Count, horas);

        var porTenant = reactivadas.GroupBy(r => r.TenantId).ToList();
        var tenantIds = porTenant.Select(g => g.Key).ToList();
        var tenants = await db.Tenants.AsNoTracking().Where(t => tenantIds.Contains(t.Id) && t.Activo).ToDictionaryAsync(t => t.Id, ct);
        foreach (var g in porTenant)
            if (tenants.TryGetValue(g.Key, out var t))
                await owner.AvisarReactivadasAsync(t, g.Select(r => r.Tel).ToList(), horas, ct);   // nunca lanza
    }
}
