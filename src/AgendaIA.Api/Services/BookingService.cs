using System.Data;
using System.Security.Cryptography;
using AgendaIA.Data;
using AgendaIA.Domain;
using Microsoft.EntityFrameworkCore;

namespace AgendaIA.Services;

public record BookingResult(bool Ok, string? Error = null, Cita? Cita = null, string? EspecialistaNombre = null);
public record CitaInfo(long Id, string Folio, string Servicio, string Especialista, DateTime InicioUtc);

public class BookingService(AgendaDbContext db, AvailabilityService availability, TimeProvider clock)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<Cliente> GetOrCreateClienteAsync(long tenantId, string telefono, string? nombre, CancellationToken ct)
    {
        var c = await db.Clientes.FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Telefono == telefono, ct);
        if (c is null)
        {
            c = new Cliente { TenantId = tenantId, Telefono = telefono, NombreCompleto = nombre, CreadoUTC = Now };
            db.Clientes.Add(c);
            try { await db.SaveChangesAsync(ct); return c; }
            catch (DbUpdateException)
            {
                db.Entry(c).State = EntityState.Detached;
                c = await db.Clientes.FirstAsync(x => x.TenantId == tenantId && x.Telefono == telefono, ct);
            }
        }
        if (!string.IsNullOrWhiteSpace(nombre) && c.NombreCompleto != nombre)
        {
            c.NombreCompleto = nombre;
            await db.SaveChangesAsync(ct);
        }
        return c;
    }

    public async Task<BookingResult> CrearCitaAsync(
        Tenant tenant, string telefono, string nombre, long servicioId, DateTime inicioUtc,
        long? especialistaId, string? notas, CancellationToken ct)
    {
        var servicio = await db.Servicios.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == servicioId && s.TenantId == tenant.Id && s.Activo, ct);
        if (servicio is null) return new(false, "servicio_no_encontrado");

        var candidatos = await availability.EligibleAsync(tenant.Id, servicioId, especialistaId, ct);
        if (candidatos.Count == 0) return new(false, "especialista_no_valido_para_servicio");

        var cliente = await GetOrCreateClienteAsync(tenant.Id, telefono, nombre, ct);

        // Idempotencia: si un reintento ya creó exactamente esta cita, devolverla.
        var dup = await db.Citas.FirstOrDefaultAsync(c => c.TenantId == tenant.Id && c.ClienteId == cliente.Id
            && c.ServicioId == servicioId && c.FechaHoraInicioUTC == inicioUtc && c.Estado == EstadoCita.Confirmada, ct);
        if (dup is not null)
        {
            var nombreEsp = await db.Especialistas.Where(e => e.Id == dup.EspecialistaId).Select(e => e.Nombre).FirstAsync(ct);
            return new(true, null, dup, nombreEsp);
        }

        string? lastError = null;
        foreach (var esp in candidatos)
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await LockEspecialistaAsync(tenant.Id, esp.Id, ct);

            var (ok, err) = await availability.ValidateSlotAsync(tenant, servicio, esp.Id, inicioUtc, null, ct);
            if (!ok)
            {
                await tx.RollbackAsync(ct);
                lastError = err;
                continue;
            }

            var now = Now;
            var fin = inicioUtc.AddMinutes(servicio.DuracionMinutos);
            var cita = new Cita
            {
                TenantId = tenant.Id, ClienteId = cliente.Id, EspecialistaId = esp.Id, ServicioId = servicio.Id,
                Folio = NewFolio(),
                FechaHoraInicioUTC = inicioUtc, FechaHoraFinUTC = fin,
                FechaHoraFinBloqueoUTC = fin.AddMinutes(servicio.BufferMinutos),
                Estado = EstadoCita.Confirmada, Origen = OrigenCita.BotIA, Notas = notas,
                CreadaUTC = now, ActualizadaUTC = now
            };
            SetReminderFlags(cita, now);
            db.Citas.Add(cita);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return new(true, null, cita, esp.Nombre);
        }
        return new(false, lastError ?? "horario_ocupado");
    }

    public async Task<BookingResult> ReagendarAsync(Tenant tenant, string telefono, long citaId, DateTime nuevoInicioUtc, CancellationToken ct)
    {
        var now = Now;
        var cita = await db.Citas.Include(c => c.Servicio).Include(c => c.Especialista)
            .FirstOrDefaultAsync(c => c.Id == citaId && c.TenantId == tenant.Id && c.Cliente.Telefono == telefono
                                      && c.Estado == EstadoCita.Confirmada && c.FechaHoraInicioUTC > now, ct);
        if (cita is null) return new(false, "cita_no_encontrada");

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await LockEspecialistaAsync(tenant.Id, cita.EspecialistaId, ct);

        var (ok, err) = await availability.ValidateSlotAsync(tenant, cita.Servicio, cita.EspecialistaId, nuevoInicioUtc, cita.Id, ct);
        if (!ok) { await tx.RollbackAsync(ct); return new(false, err); }

        cita.FechaHoraInicioUTC = nuevoInicioUtc;
        cita.FechaHoraFinUTC = nuevoInicioUtc.AddMinutes(cita.Servicio.DuracionMinutos);
        cita.FechaHoraFinBloqueoUTC = cita.FechaHoraFinUTC.AddMinutes(cita.Servicio.BufferMinutos);
        cita.ActualizadaUTC = now;
        SetReminderFlags(cita, now);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(true, null, cita, cita.Especialista.Nombre);
    }

    public async Task<BookingResult> CancelarAsync(Tenant tenant, string telefono, long citaId, string? motivo, CancellationToken ct)
    {
        var now = Now;
        var cita = await db.Citas.FirstOrDefaultAsync(c => c.Id == citaId && c.TenantId == tenant.Id
            && c.Cliente.Telefono == telefono && c.Estado == EstadoCita.Confirmada && c.FechaHoraInicioUTC > now, ct);
        if (cita is null) return new(false, "cita_no_encontrada");

        cita.Estado = EstadoCita.Cancelada;
        cita.MotivoCancelacion = motivo;
        cita.ActualizadaUTC = now;
        await db.SaveChangesAsync(ct);
        return new(true, null, cita);
    }

    public async Task<List<CitaInfo>> ListarFuturasAsync(Tenant tenant, string telefono, CancellationToken ct)
    {
        var now = Now;
        return await db.Citas.AsNoTracking()
            .Where(c => c.TenantId == tenant.Id && c.Cliente.Telefono == telefono
                        && c.Estado == EstadoCita.Confirmada && c.FechaHoraInicioUTC > now)
            .OrderBy(c => c.FechaHoraInicioUTC)
            .Select(c => new CitaInfo(c.Id, c.Folio, c.Servicio.Nombre, c.Especialista.Nombre, c.FechaHoraInicioUTC))
            .Take(10).ToListAsync(ct);
    }

    /// <summary>Serializa las reservas del mismo especialista: el segundo cliente espera y luego ve el hueco ocupado.</summary>
    private Task LockEspecialistaAsync(long tenantId, long especialistaId, CancellationToken ct) =>
        db.Especialistas
            .FromSqlInterpolated($"SELECT * FROM Especialistas WHERE Id = {especialistaId} AND TenantId = {tenantId} FOR UPDATE")
            .AsNoTracking().ToListAsync(ct);

    /// <summary>Si la cita queda a menos de 24h/2h, ese recordatorio ya no aplica: se marca como enviado.</summary>
    private static void SetReminderFlags(Cita c, DateTime now)
    {
        var lead = c.FechaHoraInicioUTC - now;
        c.Recordatorio24hEnviado = lead <= TimeSpan.FromHours(24);
        c.Recordatorio2hEnviado = lead <= TimeSpan.FromHours(2);
    }

    private static string NewFolio() => Convert.ToHexString(RandomNumberGenerator.GetBytes(4));
}
