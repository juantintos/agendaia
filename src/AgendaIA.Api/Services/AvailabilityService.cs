using AgendaIA.Data;
using AgendaIA.Domain;
using Microsoft.EntityFrameworkCore;

namespace AgendaIA.Services;

public record Slot(long EspecialistaId, string EspecialistaNombre, DateTime InicioUtc, DateTime FinUtc, DateTime FinBloqueoUtc);

/// <summary>
/// Motor de disponibilidad. Todo se calcula en UTC; las horas laborales (hora local del tenant) se convierten por día.
/// Traslape: (InicioExistente &lt; FinPropuesto) AND (FinExistente &gt; InicioPropuesto), donde el fin incluye el buffer.
/// </summary>
public class AvailabilityService(AgendaDbContext db, TimeProvider clock)
{
    private DateTime NowUtc => clock.GetUtcNow().UtcDateTime;

    public async Task<List<Especialista>> EligibleAsync(long tenantId, long servicioId, long? especialistaId, CancellationToken ct) =>
        await (from es in db.EspecialistaServicios.AsNoTracking()
               join e in db.Especialistas.AsNoTracking() on es.EspecialistaId equals e.Id
               where es.TenantId == tenantId && es.ServicioId == servicioId
                     && e.TenantId == tenantId && e.Activo
                     && (especialistaId == null || e.Id == especialistaId)
               orderby e.Id
               select e).ToListAsync(ct);

    /// <summary>
    /// Anticipo mínimo para agendar. Al cliente se le pide MinAnticipoMinutos; el dueño puede agendar a quien
    /// llegó al local para ahora mismo, así que para él basta con que no sea en el pasado.
    /// </summary>
    private DateTime MinStartUtc(Tenant t, bool porDueno) => porDueno ? NowUtc : NowUtc.AddMinutes(t.MinAnticipoMinutos);

    /// <summary>Slots libres entre dos fechas locales (inclusive).</summary>
    public async Task<List<Slot>> GetSlotsAsync(
        Tenant tenant, Servicio servicio, DateOnly desde, DateOnly hasta, long? especialistaId, CancellationToken ct,
        bool porDueno = false)
    {
        var tz = TimeZones.Get(tenant.ZonaHoraria);
        var now = NowUtc;
        var minStartUtc = MinStartUtc(tenant, porDueno);
        var maxDate = DateOnly.FromDateTime(TimeZones.ToLocal(now, tz)).AddDays(tenant.MaxDiasAgenda);
        if (hasta > maxDate) hasta = maxDate;
        if (hasta < desde) return [];

        var esps = await EligibleAsync(tenant.Id, servicio.Id, especialistaId, ct);
        if (esps.Count == 0) return [];
        var ids = esps.Select(e => e.Id).ToList();

        var horarios = await db.HorariosLaborales.AsNoTracking()
            .Where(h => h.TenantId == tenant.Id && ids.Contains(h.EspecialistaId)).ToListAsync(ct);

        var rangeStart = TimeZones.ToUtc(desde.ToDateTime(TimeOnly.MinValue), tz);
        var rangeEnd = TimeZones.ToUtc(hasta.AddDays(1).ToDateTime(TimeOnly.MinValue), tz);
        var busy = await LoadBusyAsync(tenant.Id, ids, rangeStart, rangeEnd, null, ct);

        var step = TimeSpan.FromMinutes(Math.Max(5, tenant.PasoSlotMinutos));
        var dur = TimeSpan.FromMinutes(servicio.DuracionMinutos);
        var buf = TimeSpan.FromMinutes(servicio.BufferMinutos);
        var result = new List<Slot>();

        for (var d = desde; d <= hasta; d = d.AddDays(1))
        {
            var dow = (int)d.DayOfWeek;
            foreach (var e in esps)
            {
                var eBusy = busy.GetValueOrDefault(e.Id) ?? [];
                var turnos = horarios.Where(h => h.EspecialistaId == e.Id && h.DiaSemana == dow).OrderBy(h => h.HoraInicio);
                foreach (var h in turnos)
                {
                    var shiftEnd = TimeZones.ToUtc(d.ToDateTime(h.HoraFin), tz);
                    for (var t = TimeZones.ToUtc(d.ToDateTime(h.HoraInicio), tz); t + dur <= shiftEnd; t += step)
                    {
                        if (t < minStartUtc) continue;
                        var blockEnd = t + dur + buf;
                        if (Overlaps(eBusy, t, blockEnd)) continue;
                        result.Add(new Slot(e.Id, e.Nombre, t, t + dur, blockEnd));
                    }
                }
            }
        }
        return result.OrderBy(s => s.InicioUtc).ThenBy(s => s.EspecialistaId).ToList();
    }

    /// <summary>
    /// Valida un horario concreto para un especialista. Llamar DENTRO de la transacción, con la fila del
    /// especialista bloqueada (SELECT ... FOR UPDATE), para que sea seguro frente a concurrencia.
    /// </summary>
    public async Task<(bool Ok, string? Error)> ValidateSlotAsync(
        Tenant tenant, Servicio servicio, long especialistaId, DateTime inicioUtc, long? excludeCitaId, CancellationToken ct,
        bool porDueno = false)
    {
        var tz = TimeZones.Get(tenant.ZonaHoraria);
        var now = NowUtc;

        if (inicioUtc < MinStartUtc(tenant, porDueno)) return (false, "fecha_pasada_o_muy_proxima");

        var localStart = TimeZones.ToLocal(inicioUtc, tz);
        if (DateOnly.FromDateTime(localStart) > DateOnly.FromDateTime(TimeZones.ToLocal(now, tz)).AddDays(tenant.MaxDiasAgenda))
            return (false, "fuera_de_rango_de_agenda");

        var localEnd = localStart.AddMinutes(servicio.DuracionMinutos);
        if (localEnd.Date != localStart.Date) return (false, "fuera_de_horario_laboral");

        var dow = (int)localStart.DayOfWeek;
        var ini = TimeOnly.FromDateTime(localStart);
        var fin = TimeOnly.FromDateTime(localEnd);
        var dentroDeTurno = await db.HorariosLaborales.AsNoTracking().AnyAsync(h =>
            h.TenantId == tenant.Id && h.EspecialistaId == especialistaId && h.DiaSemana == dow
            && h.HoraInicio <= ini && h.HoraFin >= fin, ct);
        if (!dentroDeTurno) return (false, "fuera_de_horario_laboral");

        var finUtc = inicioUtc.AddMinutes(servicio.DuracionMinutos);
        var bloqueoFin = finUtc.AddMinutes(servicio.BufferMinutos);
        var busy = await LoadBusyAsync(tenant.Id, [especialistaId], inicioUtc, bloqueoFin, excludeCitaId, ct);
        return busy.Values.Any(l => l.Count > 0) ? (false, "horario_ocupado") : (true, null);
    }

    private async Task<Dictionary<long, List<(DateTime Inicio, DateTime Fin)>>> LoadBusyAsync(
        long tenantId, List<long> ids, DateTime from, DateTime to, long? excludeCitaId, CancellationToken ct)
    {
        var ex = excludeCitaId ?? 0;

        var citas = await db.Citas.AsNoTracking()
            .Where(c => c.TenantId == tenantId && ids.Contains(c.EspecialistaId)
                        && c.Estado != EstadoCita.Cancelada && c.Id != ex
                        && c.FechaHoraInicioUTC < to && c.FechaHoraFinBloqueoUTC > from)
            .Select(c => new { c.EspecialistaId, Ini = c.FechaHoraInicioUTC, Fin = c.FechaHoraFinBloqueoUTC })
            .ToListAsync(ct);

        var bloqueos = await db.Bloqueos.AsNoTracking()
            .Where(b => b.TenantId == tenantId && ids.Contains(b.EspecialistaId) && b.InicioUTC < to && b.FinUTC > from)
            .Select(b => new { b.EspecialistaId, Ini = b.InicioUTC, Fin = b.FinUTC })
            .ToListAsync(ct);

        var map = new Dictionary<long, List<(DateTime Inicio, DateTime Fin)>>();
        foreach (var x in citas.Select(c => (c.EspecialistaId, c.Ini, c.Fin)).Concat(bloqueos.Select(b => (b.EspecialistaId, b.Ini, b.Fin))))
        {
            if (!map.TryGetValue(x.EspecialistaId, out var list)) map[x.EspecialistaId] = list = [];
            list.Add((x.Ini, x.Fin));
        }
        return map;
    }

    private static bool Overlaps(List<(DateTime Inicio, DateTime Fin)> busy, DateTime a, DateTime b)
    {
        foreach (var x in busy)
            if (x.Inicio < b && x.Fin > a) return true;
        return false;
    }
}
