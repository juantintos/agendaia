using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using AgendaIA.Data;
using AgendaIA.Domain;
using AgendaIA.Services;
using Microsoft.EntityFrameworkCore;

namespace AgendaIA.Agent;

public record ToolContext(Tenant Tenant, Conversacion Conversacion);

/// <summary>
/// Ejecuta las tools del LLM. SEGURIDAD: TenantId y teléfono del cliente salen SIEMPRE del contexto
/// (webhook), nunca de los argumentos que genera el modelo.
/// </summary>
public class ToolExecutor(
    AgendaDbContext db, AvailabilityService availability, BookingService booking,
    IAdminNotifier notifier, TimeProvider clock, ILogger<ToolExecutor> log)
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public async Task<string> ExecuteAsync(ToolContext ctx, string name, JsonElement input, CancellationToken ct)
    {
        object result;
        try
        {
            result = name switch
            {
                "consultar_disponibilidad" => await ConsultarAsync(ctx, input, ct),
                "crear_cita" => await CrearAsync(ctx, input, ct),
                "obtener_citas_cliente" => await ListarAsync(ctx, ct),
                "reagendar_cita" => await ReagendarAsync(ctx, input, ct),
                "cancelar_cita" => await CancelarAsync(ctx, input, ct),
                "transferir_a_humano" => await TransferirAsync(ctx, S(input, "motivo") ?? "sin_motivo", S(input, "resumen") ?? "", ct),
                _ => new { error = "herramienta_desconocida" }
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Fallo en herramienta {Tool}", name);
            result = new { error = "error_interno", mensaje = "Falla técnica temporal. Reintenta una vez; si persiste usa transferir_a_humano." };
        }
        return JsonSerializer.Serialize(result, Json);
    }

    // ---------- consultar_disponibilidad ----------
    private async Task<object> ConsultarAsync(ToolContext ctx, JsonElement i, CancellationToken ct)
    {
        var tz = TimeZones.Get(ctx.Tenant.ZonaHoraria);
        var servicio = await FindServicioAsync(ctx, L(i, "servicio_id"), ct);
        if (servicio is null) return new { error = "servicio_no_encontrado" };
        if (!TryUtc(S(i, "fecha_inicio"), tz, out var a)) return new { error = "fecha_inicio_invalida", formato = "YYYY-MM-DD" };

        var desde = DateOnly.FromDateTime(TimeZones.ToLocal(a, tz));
        var hasta = TryUtc(S(i, "fecha_fin"), tz, out var b) ? DateOnly.FromDateTime(TimeZones.ToLocal(b, tz)) : desde;
        if (hasta < desde) (desde, hasta) = (hasta, desde);
        if (hasta > desde.AddDays(13)) hasta = desde.AddDays(13);
        var espId = L(i, "especialista_id");
        var horaTxt = S(i, "hora_preferida");
        TimeOnly? hora = null;
        if (!string.IsNullOrWhiteSpace(horaTxt))
        {
            if (!TryHora(horaTxt, out var h)) return new { error = "hora_preferida_invalida", formato = "HH:mm" };
            hora = h;
        }

        var todos = Unicos(await availability.GetSlotsAsync(ctx.Tenant, servicio, desde, hasta, espId, ct));
        // Días en que la hora pedida está libre tal cual: el modelo no tiene que deducirlo de una lista recortada.
        var libreEn = hora is { } hp
            ? todos.Where(s => TimeOnly.FromDateTime(TimeZones.ToLocal(s.InicioUtc, tz)) == hp)
                   .Select(s => DateOnly.FromDateTime(TimeZones.ToLocal(s.InicioUtc, tz)).ToString("yyyy-MM-dd")).ToArray()
            : null;
        // Todos los días con algo libre, aunque la lista de slots se recorte: así el modelo no concluye
        // "ese día no hay" solo porque el día no entró en los 12 horarios mostrados.
        var diasLibres = todos.Select(x => DateOnly.FromDateTime(TimeZones.ToLocal(x.InicioUtc, tz))).Distinct().ToList();
        var porDia = Math.Clamp(12 / Math.Max(1, diasLibres.Count), 2, 6);   // 1 día: 6 horarios; 6+ días: 2 por día
        var slots = hora is { } h2 ? Cercanos(todos, tz, h2, Math.Min(4, porDia), 12) : Pick(todos, tz, porDia, 12);
        var diasMostrados = slots.Select(x => DateOnly.FromDateTime(TimeZones.ToLocal(x.InicioUtc, tz))).Distinct().Count();
        // Días del rango en que el negocio no abre (ningún especialista trabaja): el modelo debe decir "no abrimos", no "no hay lugar".
        var abiertos = (await HorarioNegocio.PorDiaAsync(db, ctx.Tenant.Id, ct)).Keys.ToHashSet();
        var cerrados = Enumerable.Range(0, hasta.DayNumber - desde.DayNumber + 1).Select(desde.AddDays)
            .Where(d => !abiertos.Contains((int)d.DayOfWeek)).ToList();
        object[] proximos = [];
        if (slots.Count == 0)
        {
            var next = await availability.GetSlotsAsync(ctx.Tenant, servicio, hasta.AddDays(1), hasta.AddDays(14), espId, ct);
            proximos = Pick(Unicos(next), tz, 2, 4).Select(s => Dto(s, tz)).ToArray();
        }
        return new
        {
            servicio = servicio.Nombre,
            duracion_min = servicio.DuracionMinutos,
            rango_consultado = desde == hasta
                ? $"{Fechas.DiaSemana(desde)} {desde:yyyy-MM-dd}"
                : $"{Fechas.DiaSemana(desde)} {desde:yyyy-MM-dd} a {Fechas.DiaSemana(hasta)} {hasta:yyyy-MM-dd}",
            sin_disponibilidad = slots.Count == 0,
            dias_cerrados = cerrados.Select(d => $"{d:yyyy-MM-dd} ({Fechas.DiaSemana(d)})").ToArray(),
            nota_cerrado = cerrados.Count > 0
                ? "El negocio no abre en dias_cerrados (no es que esté lleno): dilo así y ofrece el siguiente día abierto."
                : null,
            dias_con_disponibilidad = diasLibres.Select(d => $"{d:yyyy-MM-dd} ({Fechas.DiaSemana(d)})").ToArray(),
            nota = diasMostrados < diasLibres.Count
                ? "La lista de slots está recortada: no incluye todos los días de dias_con_disponibilidad. Para ver los horarios de un día concreto, consulta ese día solo (fecha_inicio = fecha_fin)."
                : null,
            hora_preferida = hora?.ToString("HH:mm"),
            hora_preferida_libre_en = libreEn,
            slots = slots.Select(s => Dto(s, tz)).ToArray(),
            proximos_disponibles = proximos
        };
    }

    // ---------- crear_cita ----------
    private async Task<object> CrearAsync(ToolContext ctx, JsonElement i, CancellationToken ct)
    {
        var tz = TimeZones.Get(ctx.Tenant.ZonaHoraria);
        var nombre = S(i, "cliente_nombre")?.Trim();
        if (string.IsNullOrWhiteSpace(nombre)) return new { ok = false, error = "falta_nombre_completo" };
        var servicio = await FindServicioAsync(ctx, L(i, "servicio_id"), ct);
        if (servicio is null) return new { ok = false, error = "servicio_no_encontrado" };
        if (!TryUtc(S(i, "fecha_hora_inicio"), tz, out var inicio)) return new { ok = false, error = "fecha_hora_invalida" };

        var r = await booking.CrearCitaAsync(ctx.Tenant, ctx.Conversacion.ClienteTelefono, nombre, servicio.Id, inicio, L(i, "especialista_id"), S(i, "notas"), ct);
        if (!r.Ok) return new { ok = false, error = r.Error, mensaje = "No se pudo agendar ese horario. Consulta disponibilidad de nuevo y ofrece alternativas." };

        var local = TimeZones.ToLocal(r.Cita!.FechaHoraInicioUTC, tz);
        return new
        {
            ok = true, folio = r.Cita.Folio, cita_id = r.Cita.Id, servicio = servicio.Nombre,
            fecha_hora = Fechas.Label(local), especialista = r.EspecialistaNombre,
            requiere_anticipo = servicio.RequiereAnticipo
        };
    }

    // ---------- obtener_citas_cliente ----------
    private async Task<object> ListarAsync(ToolContext ctx, CancellationToken ct)
    {
        var tz = TimeZones.Get(ctx.Tenant.ZonaHoraria);
        var citas = await booking.ListarFuturasAsync(ctx.Tenant, ctx.Conversacion.ClienteTelefono, ct);
        return new
        {
            citas = citas.Select(c => new
            {
                cita_id = c.Id, folio = c.Folio, servicio = c.Servicio, especialista = c.Especialista,
                fecha_hora = Fechas.Label(TimeZones.ToLocal(c.InicioUtc, tz))
            }).ToArray()
        };
    }

    // ---------- reagendar_cita ----------
    private async Task<object> ReagendarAsync(ToolContext ctx, JsonElement i, CancellationToken ct)
    {
        var tz = TimeZones.Get(ctx.Tenant.ZonaHoraria);
        if (L(i, "cita_id") is not { } citaId) return new { ok = false, error = "cita_id_invalido" };
        if (!TryUtc(S(i, "nueva_fecha_hora_inicio"), tz, out var nuevo)) return new { ok = false, error = "fecha_hora_invalida" };

        var r = await booking.ReagendarAsync(ctx.Tenant, ctx.Conversacion.ClienteTelefono, citaId, nuevo, ct);
        if (!r.Ok) return new { ok = false, error = r.Error };
        return new { ok = true, folio = r.Cita!.Folio, fecha_hora = Fechas.Label(TimeZones.ToLocal(r.Cita.FechaHoraInicioUTC, tz)), especialista = r.EspecialistaNombre };
    }

    // ---------- cancelar_cita ----------
    private async Task<object> CancelarAsync(ToolContext ctx, JsonElement i, CancellationToken ct)
    {
        if (L(i, "cita_id") is not { } citaId) return new { ok = false, error = "cita_id_invalido" };
        var r = await booking.CancelarAsync(ctx.Tenant, ctx.Conversacion.ClienteTelefono, citaId, S(i, "motivo"), ct);
        return r.Ok ? new { ok = true, folio = (string?)r.Cita!.Folio, error = (string?)null } : new { ok = false, folio = (string?)null, error = r.Error };
    }

    // ---------- transferir_a_humano ----------
    public async Task<object> TransferirAsync(ToolContext ctx, string motivo, string resumen, CancellationToken ct)
    {
        ctx.Conversacion.EstadoBot = EstadoBot.PausadoPorHumano;
        ctx.Conversacion.MotivoPausa = motivo.Length > 250 ? motivo[..250] : motivo;
        ctx.Conversacion.PausadoDesdeUTC = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        var tel = ctx.Conversacion.ClienteTelefono;
        var nombre = await db.Clientes.AsNoTracking().Where(c => c.TenantId == ctx.Tenant.Id && c.Telefono == tel)
            .Select(c => c.NombreCompleto).FirstOrDefaultAsync(ct);
        await notifier.NotifyHandoffAsync(ctx.Tenant, tel, nombre, motivo, resumen, ct);
        return new { ok = true, mensaje = "Conversación transferida. Despídete en una línea." };
    }

    // ---------- helpers ----------
    private Task<Servicio?> FindServicioAsync(ToolContext ctx, long? id, CancellationToken ct) =>
        db.Servicios.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id && s.TenantId == ctx.Tenant.Id && s.Activo, ct);

    private static string? S(JsonElement e, string p) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind != JsonValueKind.Null
            ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString()) : null;

    private static long? L(JsonElement e, string p) => long.TryParse(S(e, p), out var n) ? n : null;

    /// <summary>Sin offset => hora local del tenant. Con 'Z' u offset => se respeta.</summary>
    private static bool TryUtc(string? s, TimeZoneInfo tz, out DateTime utc)
    {
        utc = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        if (!DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)) return false;
        utc = dt.Kind switch
        {
            DateTimeKind.Utc => dt,
            DateTimeKind.Local => dt.ToUniversalTime(),
            _ => TimeZones.ToUtc(dt, tz)
        };
        return true;
    }

    /// <summary>Un solo slot por hora de inicio (si varios especialistas están libres, el primero), ordenados.</summary>
    private static List<Slot> Unicos(List<Slot> all) =>
        all.GroupBy(s => s.InicioUtc).Select(g => g.First()).OrderBy(s => s.InicioUtc).ToList();

    /// <summary>
    /// Por día: el slot exacto si existe y los más cercanos repartidos antes y después de la hora preferida
    /// (si un lado se queda corto se completa con el otro). Así una hora ocupada recibe alternativas a ambos lados.
    /// </summary>
    private static List<Slot> Cercanos(List<Slot> unique, TimeZoneInfo tz, TimeOnly hora, int perDay, int total)
    {
        var result = new List<Slot>();
        foreach (var day in unique.GroupBy(s => DateOnly.FromDateTime(TimeZones.ToLocal(s.InicioUtc, tz))).OrderBy(g => g.Key))
        {
            TimeSpan T(Slot s) => TimeZones.ToLocal(s.InicioUtc, tz).TimeOfDay;
            var antes = day.Where(s => T(s) < hora.ToTimeSpan()).OrderByDescending(T).ToList();
            var despues = day.Where(s => T(s) >= hora.ToTimeSpan()).OrderBy(T).ToList();   // incluye el exacto
            var nDespues = Math.Min(despues.Count, Math.Max(perDay / 2, perDay - antes.Count));
            var nAntes = Math.Min(antes.Count, perDay - nDespues);
            result.AddRange(antes.Take(nAntes).Concat(despues.Take(nDespues)).OrderBy(s => s.InicioUtc));
            if (result.Count >= total) break;
        }
        return result.Take(total).ToList();
    }

    /// <summary>Acepta "12:30", "12:30:00", "12" o "9".</summary>
    private static bool TryHora(string s, out TimeOnly hora)
    {
        s = s.Trim();
        if (int.TryParse(s, out var h) && h is >= 0 and < 24) { hora = new TimeOnly(h, 0); return true; }
        return TimeOnly.TryParse(s, CultureInfo.InvariantCulture, out hora);
    }

    /// <summary>Hasta N por día, repartidos a lo largo del día (recibe slots ya deduplicados con Unicos).</summary>
    private static List<Slot> Pick(List<Slot> unique, TimeZoneInfo tz, int perDay, int total)
    {
        var result = new List<Slot>();
        foreach (var day in unique.GroupBy(s => DateOnly.FromDateTime(TimeZones.ToLocal(s.InicioUtc, tz))).OrderBy(g => g.Key))
        {
            var d = day.ToList();
            if (d.Count <= perDay) result.AddRange(d);
            else for (var k = 0; k < perDay; k++) result.Add(d[k * (d.Count - 1) / (perDay - 1)]);
            if (result.Count >= total) break;
        }
        return result.Take(total).ToList();
    }

    private static object Dto(Slot s, TimeZoneInfo tz)
    {
        var l = TimeZones.ToLocal(s.InicioUtc, tz);
        return new { inicio_local = Fechas.Iso(l), etiqueta = Fechas.Label(l), especialista_id = s.EspecialistaId, especialista = s.EspecialistaNombre };
    }
}
