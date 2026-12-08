using AgendaIA.Data;
using AgendaIA.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgendaIA.Workers;

/// <summary>
/// Cada 15 min revisa qué negocios ya llegaron a ResumenDiario:HoraLocal (en su zona horaria) y les manda el resumen
/// diario al dueño, una vez por día local. Primero marca el día con un UPDATE condicionado (dos instancias no lo mandan
/// dos veces; si el envío falla, ese día se pierde, igual que los recordatorios). Si el servidor estuvo caído, lo manda
/// hasta 4 h después de la hora; más tarde ya no sirve como resumen de la mañana. Si no hay nada que contar, no escribe.
/// </summary>
public class DailySummaryWorker(
    IServiceScopeFactory scopes, IOptions<ResumenDiarioOptions> opt, TimeProvider clock, ILogger<DailySummaryWorker> log)
    : BackgroundService
{
    private const int HorasDeGracia = 4;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!opt.Value.Activo) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
        do
        {
            try { await RunAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex) { log.LogError(ex, "Error en DailySummaryWorker"); }
        }
        while (await timer.WaitForNextTickAsync(stop));
    }

    internal async Task RunAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AgendaDbContext>();
        var resumen = scope.ServiceProvider.GetRequiredService<DailySummary>();
        var owner = scope.ServiceProvider.GetRequiredService<OwnerChannel>();
        var now = clock.GetUtcNow().UtcDateTime;

        var tenants = await db.Tenants.AsNoTracking()
            .Where(t => t.Activo && t.ResumenDiarioActivo && t.TelefonoDueno != null)
            .ToListAsync(ct);

        foreach (var t in tenants)
        {
            var local = TimeZones.ToLocal(now, TimeZones.Get(t.ZonaHoraria));
            var hoy = DateOnly.FromDateTime(local);
            if (local.Hour < opt.Value.HoraLocal || local.Hour >= opt.Value.HoraLocal + HorasDeGracia) continue;
            if (t.ResumenDiarioUltimoDia >= hoy) continue;

            var marcado = await db.Tenants
                .Where(x => x.Id == t.Id && (x.ResumenDiarioUltimoDia == null || x.ResumenDiarioUltimoDia < hoy))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ResumenDiarioUltimoDia, hoy), ct);
            if (marcado != 1) continue;

            var r = await resumen.BuildAsync(t, ct);
            if (!r.HayAlgo) { log.LogInformation("Resumen diario de {Tenant} omitido: nada que contar", t.Id); continue; }
            await owner.EnviarResumenDiarioAsync(t, r, ct);   // nunca lanza
            log.LogInformation("Resumen diario enviado al dueño del negocio {Tenant}", t.Id);
        }
    }
}
