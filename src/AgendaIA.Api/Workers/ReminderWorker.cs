using AgendaIA.Data;
using AgendaIA.Domain;
using AgendaIA.Services;
using AgendaIA.Whatsapp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgendaIA.Workers;

/// <summary>
/// Cada 15 min envía recordatorios por plantilla (HSM) a citas Confirmadas que ocurren en las próximas 2h
/// (y 24h solo si WhatsApp:EnviarRecordatorio24h está activo; por defecto no).
/// Las banderas se reclaman con UPDATE atómico para que dos instancias no manden el mismo recordatorio.
/// </summary>
public class ReminderWorker(
    IServiceScopeFactory scopes, IOptions<WhatsAppOptions> wopt, TimeProvider clock, ILogger<ReminderWorker> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
        do
        {
            try
            {
                if (wopt.Value.EnviarRecordatorio24h) await RunAsync(TimeSpan.FromHours(24), true, stop);
                await RunAsync(TimeSpan.FromHours(2), false, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex) { log.LogError(ex, "Error en ReminderWorker"); }
        }
        while (await timer.WaitForNextTickAsync(stop));
    }

    private async Task RunAsync(TimeSpan window, bool is24h, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AgendaDbContext>();
        var wa = scope.ServiceProvider.GetRequiredService<IWhatsAppSender>();
        var now = clock.GetUtcNow().UtcDateTime;
        var limit = now + window;

        // Sin teléfono (el dueño lo agendó sin celular) no hay a quién recordarle.
        var baseQ = db.Citas.Where(c => c.Estado == EstadoCita.Confirmada && c.FechaHoraInicioUTC > now && c.FechaHoraInicioUTC <= limit
                                        && c.Cliente.Telefono != null);
        var q = is24h ? baseQ.Where(c => !c.Recordatorio24hEnviado) : baseQ.Where(c => !c.Recordatorio2hEnviado);

        var due = await q.OrderBy(c => c.FechaHoraInicioUTC).Take(200)
            .Select(c => new { c.Id, c.TenantId, c.FechaHoraInicioUTC, c.Cliente.Telefono, c.Cliente.NombreCompleto, Servicio = c.Servicio.Nombre })
            .ToListAsync(ct);
        if (due.Count == 0) return;

        var tenantIds = due.Select(d => d.TenantId).Distinct().ToList();
        var tenants = await db.Tenants.Where(t => tenantIds.Contains(t.Id) && t.Activo).ToDictionaryAsync(t => t.Id, ct);

        foreach (var d in due)
        {
            if (!tenants.TryGetValue(d.TenantId, out var tenant)) continue;

            var claimed = is24h
                ? await db.Citas.Where(c => c.Id == d.Id && c.Estado == EstadoCita.Confirmada && !c.Recordatorio24hEnviado)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.Recordatorio24hEnviado, true), ct)
                : await db.Citas.Where(c => c.Id == d.Id && c.Estado == EstadoCita.Confirmada && !c.Recordatorio2hEnviado)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.Recordatorio2hEnviado, true), ct);
            if (claimed == 0) continue;

            try
            {
                var label = Fechas.Label(TimeZones.ToLocal(d.FechaHoraInicioUTC, TimeZones.Get(tenant.ZonaHoraria)));
                var template = is24h ? wopt.Value.TemplateRecordatorio24h : wopt.Value.TemplateRecordatorio2h;
                await wa.SendTemplateAsync(tenant, d.Telefono!, template, [d.NombreCompleto ?? "cliente", d.Servicio, label, tenant.Nombre], ct);

                // Se guarda en el historial para que el LLM entienda "1" / "Confirmar" / "Reagendar" cuando el cliente responda.
                var conv = await ConversationStore.GetOrCreateAsync(db, tenant.Id, d.Telefono!, now, ct);
                db.Mensajes.Add(new Mensaje
                {
                    TenantId = tenant.Id, ConversacionId = conv.Id, Direccion = DireccionMensaje.Saliente, Procesado = true, CreadoUTC = now,
                    Contenido = $"[Recordatorio enviado] Tu cita de {d.Servicio} es {label}. Opciones: 1. Confirmar, 2. Reagendar."
                });
                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "No se pudo enviar el recordatorio de la cita {Id}; se revierte la bandera", d.Id);
                if (is24h) await db.Citas.Where(c => c.Id == d.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.Recordatorio24hEnviado, false), ct);
                else await db.Citas.Where(c => c.Id == d.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.Recordatorio2hEnviado, false), ct);
            }
        }
    }
}
