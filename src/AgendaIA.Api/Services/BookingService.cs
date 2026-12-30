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

    /// <summary>
    /// Sin teléfono (cliente que el dueño agendó en el local sin celular): se reusa el cliente sin teléfono con el mismo
    /// nombre, para que un reintento del turno encuentre la cita ya creada en vez de duplicarla.
    /// </summary>
    public async Task<Cliente> GetOrCreateClienteAsync(long tenantId, string? telefono, string? nombre, CancellationToken ct)
    {
        if (telefono is null)
        {
            var sinTel = await db.Clientes.FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Telefono == null && x.NombreCompleto == nombre, ct);
            if (sinTel is not null) return sinTel;
            sinTel = new Cliente { TenantId = tenantId, Telefono = null, NombreCompleto = nombre, CreadoUTC = Now };
            db.Clientes.Add(sinTel);
            await db.SaveChangesAsync(ct);
            return sinTel;
        }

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

    /// <summary>
    /// Celular que dicta el dueño ("33 1234 5678", "+52 1 33…") al formato en que WhatsApp identifica al cliente.
    /// Si ya hay un cliente con esos últimos 10 dígitos, se usa su teléfono tal cual (así ve la cita cuando escriba).
    /// Si no, 10 dígitos se toman como celular de México: 521 + número, como llegan los wa_id mexicanos.
    /// Devuelve null si no parece un teléfono.
    /// </summary>
    public async Task<string?> ResolverTelefonoAsync(long tenantId, string? texto, CancellationToken ct)
    {
        var d = new string((texto ?? "").Where(char.IsAsciiDigit).ToArray());
        if (d.Length < 10 || d.Length > 15) return null;
        var ult10 = d[^10..];
        var existente = await db.Clientes.AsNoTracking()
            .Where(c => c.TenantId == tenantId && c.Telefono != null && c.Telefono.EndsWith(ult10))
            .OrderByDescending(c => c.Id).Select(c => c.Telefono).FirstOrDefaultAsync(ct);
        if (existente is not null) return existente;
        return d.Length == 10 ? "521" + d : d;
    }

    /// <param name="telefono">Null solo cuando agenda el dueño a alguien sin celular.</param>
    /// <param name="porDueno">La agenda el dueño desde su WhatsApp: origen Manual y sin anticipo mínimo.</param>
    public async Task<BookingResult> CrearCitaAsync(
        Tenant tenant, string? telefono, string nombre, long servicioId, DateTime inicioUtc,
        long? especialistaId, string? notas, CancellationToken ct, bool porDueno = false)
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

            var (ok, err) = await availability.ValidateSlotAsync(tenant, servicio, esp.Id, inicioUtc, null, ct, porDueno);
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
                Estado = EstadoCita.Confirmada, Origen = porDueno ? OrigenCita.Manual : OrigenCita.BotIA, Notas = notas,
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

    /// <param name="telefono">Teléfono del cliente dueño de la cita; null = el dueño del negocio, que puede mover cualquiera.</param>
    /// <param name="nuevoEspecialistaId">Opcional (solo dueño): pasar la cita a otro especialista que dé el servicio.</param>
    public async Task<BookingResult> ReagendarAsync(Tenant tenant, string? telefono, long citaId, DateTime nuevoInicioUtc,
        CancellationToken ct, long? nuevoEspecialistaId = null)
    {
        var now = Now;
        var porDueno = telefono is null;
        var cita = await db.Citas.Include(c => c.Servicio).Include(c => c.Especialista)
            .FirstOrDefaultAsync(c => c.Id == citaId && c.TenantId == tenant.Id && (porDueno || c.Cliente.Telefono == telefono)
                                      && c.Estado == EstadoCita.Confirmada && c.FechaHoraInicioUTC > now, ct);
        if (cita is null) return new(false, "cita_no_encontrada");

        var espId = nuevoEspecialistaId ?? cita.EspecialistaId;
        string espNombre = cita.Especialista.Nombre;
        if (espId != cita.EspecialistaId)
        {
            var esp = (await availability.EligibleAsync(tenant.Id, cita.ServicioId, espId, ct)).FirstOrDefault();
            if (esp is null) return new(false, "especialista_no_valido_para_servicio");
            espNombre = esp.Nombre;
        }

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await LockEspecialistaAsync(tenant.Id, espId, ct);

        var (ok, err) = await availability.ValidateSlotAsync(tenant, cita.Servicio, espId, nuevoInicioUtc, cita.Id, ct, porDueno);
        if (!ok) { await tx.RollbackAsync(ct); return new(false, err); }

        cita.EspecialistaId = espId;
        cita.FechaHoraInicioUTC = nuevoInicioUtc;
        cita.FechaHoraFinUTC = nuevoInicioUtc.AddMinutes(cita.Servicio.DuracionMinutos);
        cita.FechaHoraFinBloqueoUTC = cita.FechaHoraFinUTC.AddMinutes(cita.Servicio.BufferMinutos);
        cita.ActualizadaUTC = now;
        SetReminderFlags(cita, now);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(true, null, cita, espNombre);
    }

    /// <param name="telefono">Teléfono del cliente dueño de la cita; null = el dueño del negocio, que puede cancelar cualquiera.</param>
    public async Task<BookingResult> CancelarAsync(Tenant tenant, string? telefono, long citaId, string? motivo, CancellationToken ct)
    {
        var now = Now;
        var porDueno = telefono is null;
        var cita = await db.Citas.FirstOrDefaultAsync(c => c.Id == citaId && c.TenantId == tenant.Id
            && (porDueno || c.Cliente.Telefono == telefono) && c.Estado == EstadoCita.Confirmada && c.FechaHoraInicioUTC > now, ct);
        if (cita is null) return new(false, "cita_no_encontrada");

        cita.Estado = EstadoCita.Cancelada;
        cita.MotivoCancelacion = motivo;
        cita.ActualizadaUTC = now;
        await db.SaveChangesAsync(ct);
        return new(true, null, cita);
    }

    public record BloqueoResult(bool Ok, string? Error = null, BloqueoEspecialista? Bloqueo = null,
        string? EspecialistaNombre = null, List<Cita>? CitasEnElRango = null);

    /// <summary>
    /// El dueño aparta un rato de un especialista (comida, salida, día libre). Se toma el mismo lock que al agendar,
    /// así que un cliente que reserva al mismo tiempo ve el hueco ocupado. Las citas que ya caen en ese rato NO se tocan:
    /// se devuelven para que el dueño decida qué hacer con ellas.
    /// </summary>
    public async Task<BloqueoResult> BloquearAsync(Tenant tenant, long especialistaId, DateTime inicioUtc, DateTime finUtc,
        string? motivo, CancellationToken ct)
    {
        if (finUtc <= inicioUtc) return new(false, "fin_antes_de_inicio");
        if (finUtc <= Now) return new(false, "rango_en_el_pasado");
        if (finUtc - inicioUtc > TimeSpan.FromDays(31)) return new(false, "rango_mayor_a_31_dias");

        var esp = await db.Especialistas.AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == especialistaId && e.TenantId == tenant.Id && e.Activo, ct);
        if (esp is null) return new(false, "especialista_no_encontrado");

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await LockEspecialistaAsync(tenant.Id, esp.Id, ct);

        // Idempotencia: un reintento del turno no duplica el bloqueo.
        var existente = await db.Bloqueos.FirstOrDefaultAsync(b => b.TenantId == tenant.Id && b.EspecialistaId == esp.Id
            && b.InicioUTC == inicioUtc && b.FinUTC == finUtc, ct);
        var bloqueo = existente ?? new BloqueoEspecialista
        {
            TenantId = tenant.Id, EspecialistaId = esp.Id, InicioUTC = inicioUtc, FinUTC = finUtc,
            Motivo = motivo is { Length: > 200 } ? motivo[..200] : motivo,
        };
        if (existente is null) db.Bloqueos.Add(bloqueo);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var citas = await db.Citas.AsNoTracking().Include(c => c.Cliente).Include(c => c.Servicio)
            .Where(c => c.TenantId == tenant.Id && c.EspecialistaId == esp.Id && c.Estado == EstadoCita.Confirmada
                        && c.FechaHoraInicioUTC < finUtc && c.FechaHoraFinBloqueoUTC > inicioUtc)
            .OrderBy(c => c.FechaHoraInicioUTC).ToListAsync(ct);
        return new(true, null, bloqueo, esp.Nombre, citas);
    }

    public async Task<bool> QuitarBloqueoAsync(Tenant tenant, long bloqueoId, CancellationToken ct) =>
        await db.Bloqueos.Where(b => b.Id == bloqueoId && b.TenantId == tenant.Id).ExecuteDeleteAsync(ct) == 1;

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
