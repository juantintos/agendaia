using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using AgendaIA.Data;
using AgendaIA.Domain;
using AgendaIA.Services;
using Microsoft.EntityFrameworkCore;

namespace AgendaIA.Agent;

/// <param name="EsDueno">La conversación es la del dueño (Tenants.TelefonoDueno): se usan las herramientas del dueño.</param>
/// <param name="DuenoConfirmo">El último mensaje del dueño es una confirmación ("sí", "va"): sin ella no se cambia la agenda.</param>
public record ToolContext(Tenant Tenant, Conversacion Conversacion, bool EsDueno = false, bool DuenoConfirmo = false);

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
            result = ctx.EsDueno ? await DuenoAsync(ctx, name, input, ct) : name switch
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

        // "a las 7" en un negocio que abre de 10 a 19 es a las 7 p. m.: los modelos suelen mandar 07:00.
        // Si la hora de la mañana cae fuera del horario y la misma de la tarde está dentro (o justo al cierre), se usa la de la tarde.
        var horarioPorDia = await HorarioNegocio.PorDiaAsync(db, ctx.Tenant.Id, ct);
        var diasRango = Enumerable.Range(0, hasta.DayNumber - desde.DayNumber + 1).Select(n => (int)desde.AddDays(n).DayOfWeek).Distinct().ToList();
        bool EnHorario(TimeOnly h, bool incluyeCierre) => diasRango.Any(d => horarioPorDia.TryGetValue(d, out var ints)
            && ints.Any(x => x.Inicio <= h && (incluyeCierre ? h <= x.Fin : h < x.Fin)));
        string? horaInterpretada = null;
        if (hora is { Hour: >= 1 and <= 11, Minute: var _ } h0 && !EnHorario(h0, false) && EnHorario(h0.AddHours(12), true))
        {
            hora = h0.AddHours(12);
            horaInterpretada = $"Se pidió {h0:HH:mm}; como el negocio no abre a esa hora de la mañana, se tomó como {hora:HH:mm} (tarde).";
        }

        var todosConEsp = await availability.GetSlotsAsync(ctx.Tenant, servicio, desde, hasta, espId, ct, ctx.EsDueno);
        var todos = Unicos(todosConEsp);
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
        var abiertos = horarioPorDia.Keys.ToHashSet();
        var cerrados = Enumerable.Range(0, hasta.DayNumber - desde.DayNumber + 1).Select(desde.AddDays)
            .Where(d => !abiertos.Contains((int)d.DayOfWeek)).ToList();
        object[] proximos = [];
        if (slots.Count == 0)
        {
            var next = await availability.GetSlotsAsync(ctx.Tenant, servicio, hasta.AddDays(1), hasta.AddDays(14), espId, ct, ctx.EsDueno);
            proximos = Pick(Unicos(next), tz, 2, 4).Select(s => Dto(s, tz)).ToArray();
        }
        // Resumen del día completo: los slots de arriba son solo unos cuantos ejemplos, y sin esto el modelo cree que
        // un día casi vacío tiene 3 horarios. Hasta 7 días con algo libre, para no inflar el resultado.
        var paso = TimeSpan.FromMinutes(Math.Max(5, ctx.Tenant.PasoSlotMinutos));
        var rangos = todosConEsp
            .GroupBy(x => DateOnly.FromDateTime(TimeZones.ToLocal(x.InicioUtc, tz))).OrderBy(g => g.Key).Take(7)
            .Select(g => new
            {
                dia = $"{Fechas.DiaSemana(g.Key)} {g.Key:yyyy-MM-dd}",
                cualquier_especialista = Rangos(Unicos(g.ToList()), tz, paso),
                por_especialista = g.GroupBy(x => x.EspecialistaNombre)
                    .ToDictionary(e => e.Key, e => Rangos(e.OrderBy(x => x.InicioUtc).ToList(), tz, paso))
            }).ToArray();

        return new
        {
            servicio = servicio.Nombre,
            duracion_min = servicio.DuracionMinutos,
            rangos_libres = rangos,
            nota_rangos = "rangos_libres resume TODAS las horas de inicio libres de cada día (cada rango va de la primera a la última hora en que se puede empezar). 'slots' son solo algunos ejemplos. Si preguntan qué hay libre, responde con los rangos.",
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
            hora_interpretada = horaInterpretada,
            hora_preferida_libre_en = libreEn,
            nota_hora = libreEn is { Length: 0 }
                ? $"La hora pedida ({hora:HH:mm}) NO está libre en el rango consultado. Dilo claramente primero y luego ofrece los horarios cercanos de 'slots'."
                : null,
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

    // ---------- modo dueño ----------
    private const string SinAvisoAlCliente = "Al cliente no le llega aviso automático de este cambio: díselo al dueño para que le avise él.";

    private async Task<object> DuenoAsync(ToolContext ctx, string name, JsonElement i, CancellationToken ct)
    {
        if (ToolDefinitions.MutacionesDueno.Contains(name) && !ctx.DuenoConfirmo)
            return new
            {
                ok = false, error = "falta_confirmacion",
                mensaje = "No se ejecutó. Escríbele al dueño en una o dos líneas exactamente lo que vas a hacer (cliente, servicio, día, hora, especialista) y pregúntale si lo confirmas. Se ejecuta cuando responda que sí."
            };

        return name switch
        {
            "consultar_disponibilidad" => await ConsultarAsync(ctx, i, ct),
            "ver_agenda" => await VerAgendaAsync(ctx, i, ct),
            "crear_cita" => await CrearPorDuenoAsync(ctx, i, ct),
            "mover_cita" => await ReagendarPorDuenoAsync(ctx, i, ct),
            "cancelar_cita" => await CancelarPorDuenoAsync(ctx, i, ct),
            "bloquear_horario" => await BloquearAsync(ctx, i, ct),
            "quitar_bloqueo" => await QuitarBloqueoAsync(ctx, i, ct),
            _ => new { error = "herramienta_desconocida" }
        };
    }

    private async Task<object> VerAgendaAsync(ToolContext ctx, JsonElement i, CancellationToken ct)
    {
        var tz = TimeZones.Get(ctx.Tenant.ZonaHoraria);
        if (!TryUtc(S(i, "fecha_inicio"), tz, out var a)) return new { error = "fecha_inicio_invalida", formato = "YYYY-MM-DD" };
        var desde = DateOnly.FromDateTime(TimeZones.ToLocal(a, tz));
        var hasta = TryUtc(S(i, "fecha_fin"), tz, out var b) ? DateOnly.FromDateTime(TimeZones.ToLocal(b, tz)) : desde;
        if (hasta < desde) (desde, hasta) = (hasta, desde);
        if (hasta > desde.AddDays(30)) hasta = desde.AddDays(30);
        var ini = TimeZones.ToUtc(desde.ToDateTime(TimeOnly.MinValue), tz);
        var fin = TimeZones.ToUtc(hasta.AddDays(1).ToDateTime(TimeOnly.MinValue), tz);

        var q = db.Citas.AsNoTracking().Where(c => c.TenantId == ctx.Tenant.Id && c.Estado != EstadoCita.Cancelada
                                                   && c.FechaHoraInicioUTC >= ini && c.FechaHoraInicioUTC < fin);
        var buscar = S(i, "buscar")?.Trim();
        if (!string.IsNullOrEmpty(buscar))
        {
            var digitos = new string(buscar.Where(char.IsAsciiDigit).ToArray());
            q = digitos.Length >= 4
                ? q.Where(c => c.Cliente.Telefono != null && c.Cliente.Telefono.Contains(digitos))
                : q.Where(c => c.Cliente.NombreCompleto != null && c.Cliente.NombreCompleto.Contains(buscar));
        }
        const int max = 60;
        var citas = await q.OrderBy(c => c.FechaHoraInicioUTC).Take(max + 1)
            .Select(c => new { c.Id, c.Folio, c.FechaHoraInicioUTC, Cliente = c.Cliente.NombreCompleto, c.Cliente.Telefono,
                               Servicio = c.Servicio.Nombre, Especialista = c.Especialista.Nombre })
            .ToListAsync(ct);

        var bloqueos = string.IsNullOrEmpty(buscar)
            ? await db.Bloqueos.AsNoTracking()
                .Where(x => x.TenantId == ctx.Tenant.Id && x.InicioUTC < fin && x.FinUTC > ini)
                .Join(db.Especialistas, x => x.EspecialistaId, e => e.Id, (x, e) => new { x.Id, x.InicioUTC, x.FinUTC, x.Motivo, e.Nombre })
                .OrderBy(x => x.InicioUTC).Take(30).ToListAsync(ct)
            : [];

        return new
        {
            rango = desde == hasta ? Fechas.Dia(desde) : $"{Fechas.Dia(desde)} a {Fechas.Dia(hasta)}",
            citas = citas.Take(max).Select(c => new
            {
                cita_id = c.Id, folio = c.Folio, fecha_hora = Fechas.Label(TimeZones.ToLocal(c.FechaHoraInicioUTC, tz)),
                cliente = c.Cliente ?? "(sin nombre)", celular = c.Telefono is null ? "sin celular" : OwnerChannel.Ultimos10(c.Telefono),
                servicio = c.Servicio, especialista = c.Especialista
            }).ToArray(),
            nota = citas.Count > max ? $"Hay más de {max} citas: la lista está recortada. Consulta un rango más corto." : null,
            bloqueos = bloqueos.Select(x => new
            {
                bloqueo_id = x.Id, especialista = x.Nombre, motivo = x.Motivo,
                desde = Fechas.Label(TimeZones.ToLocal(x.InicioUTC, tz)), hasta = Fechas.Label(TimeZones.ToLocal(x.FinUTC, tz))
            }).ToArray()
        };
    }

    private async Task<object> CrearPorDuenoAsync(ToolContext ctx, JsonElement i, CancellationToken ct)
    {
        var tz = TimeZones.Get(ctx.Tenant.ZonaHoraria);
        var nombre = S(i, "cliente_nombre")?.Trim();
        if (string.IsNullOrWhiteSpace(nombre)) return new { ok = false, error = "falta_nombre" };
        var servicio = await FindServicioAsync(ctx, L(i, "servicio_id"), ct);
        if (servicio is null) return new { ok = false, error = "servicio_no_encontrado" };
        if (!TryUtc(S(i, "fecha_hora_inicio"), tz, out var inicio)) return new { ok = false, error = "fecha_hora_invalida" };

        string? tel = null;
        if (!string.IsNullOrWhiteSpace(S(i, "cliente_celular")))
        {
            tel = await booking.ResolverTelefonoAsync(ctx.Tenant.Id, S(i, "cliente_celular"), ct);
            if (tel is null) return new { ok = false, error = "celular_invalido", mensaje = "Pídele al dueño el celular a 10 dígitos, o agenda sin celular si no lo tiene." };
            if (OwnerChannel.EsDueno(ctx.Tenant, tel)) return new { ok = false, error = "es_el_celular_del_dueno", mensaje = "Ese es el celular del dueño, no el del cliente." };
        }

        var r = await booking.CrearCitaAsync(ctx.Tenant, tel, nombre, servicio.Id, inicio, L(i, "especialista_id"), S(i, "notas"), ct, porDueno: true);
        if (!r.Ok) return new { ok = false, error = r.Error, mensaje = "No se pudo agendar ese horario. Consulta disponibilidad de nuevo y propón alternativas." };

        return new
        {
            ok = true, folio = r.Cita!.Folio, cita_id = r.Cita.Id, cliente = nombre, servicio = servicio.Nombre,
            fecha_hora = Fechas.Label(TimeZones.ToLocal(r.Cita.FechaHoraInicioUTC, tz)), especialista = r.EspecialistaNombre,
            recordatorio = tel is null ? "sin celular: no le llega recordatorio"
                : r.Cita.Recordatorio2hEnviado ? "la cita es en menos de 2 h: no se manda recordatorio"
                : "se le mandará un recordatorio por WhatsApp 2 h antes de la cita (todavía no se envía)"
        };
    }

    private async Task<object> ReagendarPorDuenoAsync(ToolContext ctx, JsonElement i, CancellationToken ct)
    {
        var tz = TimeZones.Get(ctx.Tenant.ZonaHoraria);
        if (L(i, "cita_id") is not { } citaId) return new { ok = false, error = "cita_id_invalido" };
        if (!TryUtc(S(i, "nueva_fecha_hora_inicio"), tz, out var nuevo)) return new { ok = false, error = "fecha_hora_invalida" };

        var r = await booking.ReagendarAsync(ctx.Tenant, null, citaId, nuevo, ct, L(i, "especialista_id"));
        if (!r.Ok) return new { ok = false, error = r.Error };
        return new
        {
            ok = true, folio = r.Cita!.Folio, fecha_hora = Fechas.Label(TimeZones.ToLocal(r.Cita.FechaHoraInicioUTC, tz)),
            especialista = r.EspecialistaNombre, nota = SinAvisoAlCliente
        };
    }

    private async Task<object> CancelarPorDuenoAsync(ToolContext ctx, JsonElement i, CancellationToken ct)
    {
        if (L(i, "cita_id") is not { } citaId) return new { ok = false, error = "cita_id_invalido" };
        var r = await booking.CancelarAsync(ctx.Tenant, null, citaId, S(i, "motivo") ?? "cancelada por el dueño", ct);
        if (!r.Ok) return new { ok = false, error = r.Error };
        var cliente = await db.Clientes.AsNoTracking().Where(c => c.Id == r.Cita!.ClienteId).Select(c => c.NombreCompleto).FirstOrDefaultAsync(ct);
        return new
        {
            ok = true, folio = r.Cita!.Folio, cliente = cliente ?? "(sin nombre)",
            fecha_hora = Fechas.Label(TimeZones.ToLocal(r.Cita.FechaHoraInicioUTC, TimeZones.Get(ctx.Tenant.ZonaHoraria))),
            nota = SinAvisoAlCliente
        };
    }

    private async Task<object> QuitarBloqueoAsync(ToolContext ctx, JsonElement i, CancellationToken ct)
    {
        var tz = TimeZones.Get(ctx.Tenant.ZonaHoraria);
        if (L(i, "bloqueo_id") is not { } id) return new { ok = false, error = "bloqueo_id_invalido" };
        var b = await db.Bloqueos.AsNoTracking().Where(x => x.Id == id && x.TenantId == ctx.Tenant.Id)
            .Join(db.Especialistas, x => x.EspecialistaId, e => e.Id, (x, e) => new { x.InicioUTC, x.FinUTC, e.Nombre })
            .FirstOrDefaultAsync(ct);
        if (b is null || !await booking.QuitarBloqueoAsync(ctx.Tenant, id, ct)) return new { ok = false, error = "bloqueo_no_encontrado" };
        return new
        {
            ok = true, especialista = b.Nombre,
            desde = Fechas.Label(TimeZones.ToLocal(b.InicioUTC, tz)), hasta = Fechas.Label(TimeZones.ToLocal(b.FinUTC, tz))
        };
    }

    private async Task<object> BloquearAsync(ToolContext ctx, JsonElement i, CancellationToken ct)
    {
        var tz = TimeZones.Get(ctx.Tenant.ZonaHoraria);
        if (L(i, "especialista_id") is not { } espId) return new { ok = false, error = "especialista_id_invalido" };
        if (!TryUtc(S(i, "inicio"), tz, out var ini) || !TryUtc(S(i, "fin"), tz, out var fin))
            return new { ok = false, error = "fecha_hora_invalida", formato = "YYYY-MM-DDTHH:mm" };

        var r = await booking.BloquearAsync(ctx.Tenant, espId, ini, fin, S(i, "motivo"), ct);
        if (!r.Ok) return new { ok = false, error = r.Error };
        var citas = r.CitasEnElRango!;
        return new
        {
            ok = true, bloqueo_id = r.Bloqueo!.Id, especialista = r.EspecialistaNombre,
            desde = Fechas.Label(TimeZones.ToLocal(ini, tz)), hasta = Fechas.Label(TimeZones.ToLocal(fin, tz)),
            citas_en_ese_horario = citas.Select(c => new
            {
                cita_id = c.Id, folio = c.Folio, fecha_hora = Fechas.Label(TimeZones.ToLocal(c.FechaHoraInicioUTC, tz)),
                cliente = c.Cliente.NombreCompleto ?? "(sin nombre)", servicio = c.Servicio.Nombre
            }).ToArray(),
            nota = citas.Count > 0
                ? "Estas citas ya estaban en ese horario y NO se cancelaron. Díselo al dueño y pregúntale si las mueve o las cancela."
                : null
        };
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

    /// <summary>Horas de inicio consecutivas (separadas por un paso) unidas en rangos: "10:00 a.m. a 1:15 p.m.".</summary>
    private static string[] Rangos(List<Slot> ordenados, TimeZoneInfo tz, TimeSpan paso)
    {
        var r = new List<string>();
        for (var i = 0; i < ordenados.Count;)
        {
            var j = i;
            while (j + 1 < ordenados.Count && ordenados[j + 1].InicioUtc - ordenados[j].InicioUtc == paso) j++;
            var a = Fechas.Hora(TimeZones.ToLocal(ordenados[i].InicioUtc, tz));
            r.Add(i == j ? a : $"{a} a {Fechas.Hora(TimeZones.ToLocal(ordenados[j].InicioUtc, tz))}");
            i = j + 1;
        }
        return r.ToArray();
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
