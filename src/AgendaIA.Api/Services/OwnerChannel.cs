using System.Globalization;
using System.Text;
using AgendaIA.Data;
using AgendaIA.Domain;
using AgendaIA.Whatsapp;
using Microsoft.EntityFrameworkCore;

namespace AgendaIA.Services;

/// <summary>
/// El canal del dueño: lo que escribe desde Tenants.TelefonoDueno al número del negocio son comandos, no mensajes de cliente.
///   PAUSA            → el asistente deja de contestar a todos los clientes (los recordatorios siguen saliendo).
///   PAUSA 3312345678 → deja de contestarle a ese cliente.
///   SIGUE            → quita la pausa general; si no la hay y solo una conversación está en pausa, reactiva esa.
///   SIGUE 3312345678 → vuelve a atender a ese cliente.
///   CITAS            → citas de hoy y mañana (no canceladas), por hora.
///   RESUMEN          → el resumen diario (citas de hoy y lo que hizo el asistente ayer), a pedido.
///   ESTADO           → cómo está el asistente y la lista de comandos.  AYUDA → solo la lista.
/// Un comando es el mensaje completo: la palabra sola, o con un número detrás. Todo lo demás ("¿qué tengo libre
/// mañana?", "agéndale a Pedro a las 4", "sí") lo contesta el asistente en modo dueño (AgentOrchestrator), que
/// consulta la agenda y agenda, mueve, cancela o bloquea con su confirmación.
/// Mientras un cliente está en pausa (general o suya), sus mensajes se reenvían al dueño como texto libre.
/// El texto libre solo llega si el dueño escribió en las últimas 24 h (regla de WhatsApp); si no, se omite y se registra.
/// </summary>
public class OwnerChannel(AgendaDbContext db, IWhatsAppSender wa, DailySummary resumen,
    Microsoft.Extensions.Options.IOptions<AgendaIA.WhatsAppOptions> waOpt, TimeProvider clock, ILogger<OwnerChannel> log)
{
    private static readonly TimeSpan VentanaWhatsApp = TimeSpan.FromHours(24);
    private const int MaxLista = 10;

    public static string Ultimos10(string? s)
    {
        var d = string.IsNullOrEmpty(s) ? "" : new string(s.Where(char.IsAsciiDigit).ToArray());
        return d.Length <= 10 ? d : d[^10..];
    }

    public static bool EsDueno(Tenant t, string from)
    {
        var dueno = Ultimos10(t.TelefonoDueno);
        return dueno.Length == 10 && dueno == Ultimos10(from);
    }

    private static string TelDueno(Tenant t) => new(t.TelefonoDueno!.Where(char.IsAsciiDigit).ToArray());

    /// <summary>
    /// Mensaje entrante del dueño: se guarda (deduplicado por WaMessageId). Si es un comando se ejecuta aquí;
    /// si no, queda sin procesar y el ConversationProcessorWorker lo pasa al asistente en modo dueño.
    /// </summary>
    public async Task HandleIncomingAsync(Tenant t, string waMessageId, string texto, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var (cmd, numero) = Parse(texto);
        var conv = await ConversationStore.GetOrCreateAsync(db, t.Id, TelDueno(t), now, ct);
        var msg = new Mensaje
        {
            TenantId = t.Id, ConversacionId = conv.Id, Direccion = DireccionMensaje.Entrante,
            Contenido = texto, WaMessageId = waMessageId, CreadoUTC = now,
            Procesado = cmd != Libre,   // los comandos nunca pasan por el LLM
        };
        db.Mensajes.Add(msg);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { db.Entry(msg).State = EntityState.Detached; return; }   // reintento de Meta: ya se atendió
        if (cmd == Libre) return;

        var reply = cmd switch
        {
            "PAUSA" => numero is null ? await PausarTodoAsync(t, now, ct) : await PausarClienteAsync(t, numero, ct),
            "SIGUE" => numero is null ? await SeguirAsync(t, ct) : await SeguirClienteAsync(t, numero, ct),
            "ESTADO" => await EstadoAsync(t, ct),
            "CITAS" => await CitasAsync(t, ct),
            "RESUMEN" => (await resumen.BuildAsync(t, ct)).Texto,
            _ => Ayuda(),   // AYUDA
        };
        await SendAsync(t, reply, ct);
    }

    /// <summary>Reenvía al dueño lo que escribió un cliente al que el asistente no le está contestando.</summary>
    public async Task ReenviarAsync(Tenant t, string telCliente, string texto, CancellationToken ct)
    {
        if (Ultimos10(t.TelefonoDueno).Length != 10) return;
        var nombre = await NombreAsync(t.Id, telCliente, ct);
        var quien = nombre is null ? $"{Ultimos10(telCliente)}" : $"{nombre} ({Ultimos10(telCliente)})";
        await SendAsync(t, $"*{quien}* escribió:\n{texto}\n\nContéstale: https://wa.me/{telCliente}", ct);
    }

    // ---------- comandos ----------

    private async Task<string> PausarTodoAsync(Tenant t, DateTime now, CancellationToken ct)
    {
        var desde = await db.Tenants.Where(x => x.Id == t.Id).Select(x => x.BotPausadoDesdeUTC).FirstAsync(ct);
        if (desde is not null)
            return $"El asistente ya estaba en *pausa* desde {Hora(t, desde.Value)}. Escribe *SIGUE* para reactivarlo.";

        await db.Tenants.Where(x => x.Id == t.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.BotPausadoDesdeUTC, now), ct);
        return "Listo: el asistente quedó en *pausa* y no le va a contestar a ningún cliente. " +
               "Te reenvío aquí lo que te escriban. Los recordatorios de citas siguen saliendo.\n\n" +
               "Escribe *SIGUE* para reactivarlo.";
    }

    private async Task<string> PausarClienteAsync(Tenant t, string numero, CancellationToken ct)
    {
        var conv = await BuscarAsync(t, numero, ct);
        if (conv is null) return $"No encontré una conversación con {numero}. Revisa el número (10 dígitos).";

        await db.Conversaciones.Where(c => c.Id == conv.Id).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.EstadoBot, EstadoBot.PausadoPorHumano)
            .SetProperty(c => c.MotivoPausa, "pausa pedida por el dueño")
            .SetProperty(c => c.PausadoDesdeUTC, clock.GetUtcNow().UtcDateTime), ct);
        var quien = await QuienAsync(t.Id, conv.ClienteTelefono, ct);
        return $"Listo: el asistente ya no le contesta a {quien}. Te reenvío aquí sus mensajes.\n\n" +
               $"Escribe *SIGUE {Ultimos10(conv.ClienteTelefono)}* para reactivarlo.";
    }

    private async Task<string> SeguirAsync(Tenant t, CancellationToken ct)
    {
        var desde = await db.Tenants.Where(x => x.Id == t.Id).Select(x => x.BotPausadoDesdeUTC).FirstAsync(ct);
        var enPausa = await PausadasAsync(t, ct);

        if (desde is not null)
        {
            await db.Tenants.Where(x => x.Id == t.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.BotPausadoDesdeUTC, (DateTime?)null), ct);
            var r = "Listo: el asistente vuelve a contestar a tus clientes.";
            if (enPausa.Count > 0)
                r += "\n\nEstas conversaciones siguen en pausa:\n" + Lista(enPausa) +
                     "\n\nPara reactivar una, escribe *SIGUE* y su número.";
            return r;
        }

        return enPausa.Count switch
        {
            0 => "El asistente ya está activo con todos tus clientes.",
            1 => await ReactivarAsync(t, enPausa[0].Conv, ct),
            _ => "Hay varias conversaciones en pausa:\n" + Lista(enPausa) +
                 "\n\nEscribe *SIGUE* y el número de la que quieras reactivar.",
        };
    }

    private async Task<string> SeguirClienteAsync(Tenant t, string numero, CancellationToken ct)
    {
        var conv = await BuscarAsync(t, numero, ct);
        if (conv is null) return $"No encontré una conversación con {numero}. Revisa el número (10 dígitos).";
        return await ReactivarAsync(t, conv, ct);
    }

    private async Task<string> ReactivarAsync(Tenant t, Conversacion conv, CancellationToken ct)
    {
        await db.Conversaciones.Where(c => c.Id == conv.Id).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.EstadoBot, EstadoBot.Activo)
            .SetProperty(c => c.MotivoPausa, (string?)null)
            .SetProperty(c => c.PausadoDesdeUTC, (DateTime?)null)
            .SetProperty(c => c.IntentosProceso, 0), ct);
        var r = $"Listo: el asistente vuelve a atender a {await QuienAsync(t.Id, conv.ClienteTelefono, ct)}. " +
                "Contestará su próximo mensaje.";
        var general = await db.Tenants.Where(x => x.Id == t.Id).Select(x => x.BotPausadoDesdeUTC).FirstAsync(ct);
        if (general is not null) r += "\n\nOjo: el asistente sigue en *pausa general*. Escribe *SIGUE* para reactivarlo con todos.";
        return r;
    }

    private async Task<string> EstadoAsync(Tenant t, CancellationToken ct)
    {
        var desde = await db.Tenants.Where(x => x.Id == t.Id).Select(x => x.BotPausadoDesdeUTC).FirstAsync(ct);
        var enPausa = await PausadasAsync(t, ct);
        var r = desde is null ? "El asistente está *activo*." : $"El asistente está en *pausa* desde {Hora(t, desde.Value)}.";
        r += enPausa.Count == 0 ? "\nNinguna conversación está en pausa." : "\n\nConversaciones en pausa:\n" + Lista(enPausa);
        return r + "\n\n" + Ayuda();
    }

    private static string Ayuda() =>
        "Escríbeme normal para manejar tu agenda, por ejemplo:\n" +
        "• ¿Qué tengo libre mañana en la tarde?\n" +
        "• Agéndale a Pedro un corte a las 4 con Luis, su cel 3312345678\n" +
        "• Cancela la cita de Ana del viernes\n" +
        "• Bloquea a Beto hoy de 2 a 4\n" +
        "Antes de cambiar algo te pregunto si lo confirmas. Lo que lleva ✅ es lo que quedó hecho.\n\n" +
        "Comandos:\n" +
        "*PAUSA*: el asistente deja de contestar a todos.\n" +
        "*PAUSA 3312345678*: deja de contestarle a ese cliente.\n" +
        "*SIGUE*: el asistente vuelve a contestar.\n" +
        "*SIGUE 3312345678*: vuelve a atender a ese cliente.\n" +
        "*CITAS*: tus citas de hoy y mañana.\n" +
        "*RESUMEN*: tus citas de hoy y lo que hizo el asistente ayer.\n" +
        "*ESTADO*: cómo está el asistente.\n" +
        "*AYUDA*: este mensaje.";

    private async Task<string> CitasAsync(Tenant t, CancellationToken ct)
    {
        var tz = TimeZones.Get(t.ZonaHoraria);
        var hoy = DateOnly.FromDateTime(TimeZones.ToLocal(clock.GetUtcNow().UtcDateTime, tz));
        var desdeUtc = TimeZoneInfo.ConvertTimeToUtc(hoy.ToDateTime(TimeOnly.MinValue), tz);
        var hastaUtc = TimeZoneInfo.ConvertTimeToUtc(hoy.AddDays(2).ToDateTime(TimeOnly.MinValue), tz);

        var citas = await db.Citas.AsNoTracking()
            .Where(c => c.TenantId == t.Id && c.Estado != EstadoCita.Cancelada
                        && c.FechaHoraInicioUTC >= desdeUtc && c.FechaHoraInicioUTC < hastaUtc)
            .OrderBy(c => c.FechaHoraInicioUTC)
            .Select(c => new { c.FechaHoraInicioUTC, Cliente = c.Cliente.NombreCompleto, c.Cliente.Telefono, Servicio = c.Servicio.Nombre, Especialista = c.Especialista.Nombre })
            .ToListAsync(ct);

        string Bloque(DateOnly dia, string etiqueta)
        {
            var delDia = citas.Select(c => (c, local: TimeZones.ToLocal(c.FechaHoraInicioUTC, tz)))
                .Where(x => DateOnly.FromDateTime(x.local) == dia).ToList();
            var titulo = $"*{etiqueta}, {Fechas.Dia(dia)}*";
            if (delDia.Count == 0) return $"{titulo}\nSin citas.";
            var n = delDia.Count == 1 ? "1 cita" : $"{delDia.Count} citas";
            return $"{titulo} ({n})\n" + string.Join("\n", delDia.Select(x =>
                $"• {Fechas.Hora(x.local)} · {x.c.Cliente ?? Ultimos10(x.c.Telefono)} · {x.c.Servicio} · con {x.c.Especialista}"));
        }

        return Bloque(hoy, "Hoy") + "\n\n" + Bloque(hoy.AddDays(1), "Mañana");
    }

    /// <summary>Avisa al dueño qué conversaciones volvieron solas al asistente (solo si su ventana de 24 h está abierta).</summary>
    public async Task AvisarReactivadasAsync(Tenant t, IReadOnlyList<string> telefonos, int horas, CancellationToken ct)
    {
        if (telefonos.Count == 0 || Ultimos10(t.TelefonoDueno).Length != 10) return;
        var nombres = await db.Clientes.AsNoTracking().Where(c => c.TenantId == t.Id && telefonos.Contains(c.Telefono))
            .ToDictionaryAsync(c => c.Telefono!, c => c.NombreCompleto, ct);
        var lista = string.Join("\n", telefonos.Select(tel =>
            $"• {(nombres.GetValueOrDefault(tel) is { } n ? n + " · " : "")}{Ultimos10(tel)}"));
        var cuantas = telefonos.Count == 1 ? "Esta conversación llevaba" : "Estas conversaciones llevaban";
        await SendAsync(t, $"{cuantas} más de {horas} h en pausa sin mensajes, así que el asistente volvió a atenderlas:\n{lista}\n\n" +
                           $"Si quieres que siga callado con alguno, escribe *PAUSA* y su número.", ct);
    }

    /// <summary>
    /// Resumen diario automático. Con la ventana de 24 h abierta va completo como texto libre; si no, va la plantilla
    /// utility corta (cuesta como un recordatorio) que invita a responder CITAS, lo que abre la ventana. Nunca lanza.
    /// </summary>
    public async Task EnviarResumenDiarioAsync(Tenant t, DailySummary.Resumen r, CancellationToken ct)
    {
        if (Ultimos10(t.TelefonoDueno).Length != 10) return;
        if (await SendAsync(t, r.Texto, ct)) return;
        try
        {
            await wa.SendTemplateAsync(t, TelDueno(t), waOpt.Value.TemplateResumenDiario, r.VariablesPlantilla, ct);
            var conv = await ConversationStore.GetOrCreateAsync(db, t.Id, TelDueno(t), clock.GetUtcNow().UtcDateTime, ct);
            db.Mensajes.Add(new Mensaje
            {
                TenantId = t.Id, ConversacionId = conv.Id, Direccion = DireccionMensaje.Saliente, Procesado = true,
                Contenido = $"[plantilla {waOpt.Value.TemplateResumenDiario}] " + string.Join(" | ", r.VariablesPlantilla),
                CreadoUTC = clock.GetUtcNow().UtcDateTime,
            });
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "No se pudo mandar el resumen diario al dueño del negocio {Tenant}", t.Id);
        }
    }

    // ---------- helpers ----------

    /// <summary>Lo que no es un comando: lo contesta el asistente en modo dueño.</summary>
    internal const string Libre = "LIBRE";

    internal static (string Cmd, string? Numero) Parse(string texto)
    {
        var norm = SinAcentos(texto).ToUpperInvariant().Trim().TrimEnd('.', '!', '?', ' ');
        var palabra = new string(norm.TakeWhile(char.IsLetter).ToArray());
        // Comando = la palabra sola o seguida solo de un número. "Agenda a Pedro mañana" no es el comando AGENDA.
        var resto = norm[palabra.Length..];
        if (palabra.Length == 0 || resto.Any(ch => !(char.IsAsciiDigit(ch) || ch is ' ' or '+' or '-' or '(' or ')')))
            return (Libre, null);
        var cmd = palabra switch
        {
            "PAUSA" or "PAUSAR" or "PAUSE" or "ALTO" => "PAUSA",
            "SIGUE" or "SEGUIR" or "REANUDA" or "REANUDAR" or "ACTIVA" or "ACTIVAR" => "SIGUE",
            "ESTADO" or "STATUS" => "ESTADO",
            "CITAS" or "CITA" or "AGENDA" => "CITAS",
            "RESUMEN" or "REPORTE" => "RESUMEN",
            "AYUDA" or "COMANDOS" or "MENU" or "HELP" => "AYUDA",
            _ => Libre,
        };
        var digitos = Ultimos10(resto);
        if (cmd == Libre || (digitos.Length > 0 && digitos.Length != 10))
            return (Libre, null);   // "Sigue 5" o "Citas 3" no son comandos claros: que lo interprete el asistente
        return (cmd, digitos.Length == 10 ? digitos : null);
    }

    private static string SinAcentos(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch);
        return sb.ToString();
    }

    private async Task<Conversacion?> BuscarAsync(Tenant t, string numero10, CancellationToken ct)
    {
        var dueno = TelDueno(t);
        return await db.Conversaciones.AsNoTracking()
            .Where(c => c.TenantId == t.Id && c.ClienteTelefono != dueno && c.ClienteTelefono.EndsWith(numero10))
            .OrderByDescending(c => c.Id).FirstOrDefaultAsync(ct);
    }

    private record Pausada(Conversacion Conv, string? Nombre);

    private async Task<List<Pausada>> PausadasAsync(Tenant t, CancellationToken ct)
    {
        var dueno = TelDueno(t);
        var convs = await db.Conversaciones.AsNoTracking()
            .Where(c => c.TenantId == t.Id && c.EstadoBot == EstadoBot.PausadoPorHumano && c.ClienteTelefono != dueno)
            .OrderByDescending(c => c.Id).Take(MaxLista).ToListAsync(ct);
        var tels = convs.Select(c => c.ClienteTelefono).ToList();
        var nombres = await db.Clientes.AsNoTracking().Where(c => c.TenantId == t.Id && tels.Contains(c.Telefono!))
            .ToDictionaryAsync(c => c.Telefono!, c => c.NombreCompleto, ct);
        return convs.Select(c => new Pausada(c, nombres.GetValueOrDefault(c.ClienteTelefono))).ToList();
    }

    private static string Lista(List<Pausada> ps) => string.Join("\n", ps.Select(p =>
        $"• {(p.Nombre is null ? "" : p.Nombre + " · ")}{Ultimos10(p.Conv.ClienteTelefono)}" +
        (string.IsNullOrWhiteSpace(p.Conv.MotivoPausa) ? "" : $" ({p.Conv.MotivoPausa})")));

    private Task<string?> NombreAsync(long tenantId, string tel, CancellationToken ct) =>
        db.Clientes.AsNoTracking().Where(c => c.TenantId == tenantId && c.Telefono == tel).Select(c => c.NombreCompleto).FirstOrDefaultAsync(ct);

    private async Task<string> QuienAsync(long tenantId, string tel, CancellationToken ct) =>
        await NombreAsync(tenantId, tel, ct) is { } n ? $"{n} ({Ultimos10(tel)})" : Ultimos10(tel);

    private static string Hora(Tenant t, DateTime utc) => Fechas.Label(TimeZones.ToLocal(utc, TimeZones.Get(t.ZonaHoraria)));

    /// <summary>Texto libre al dueño, solo si su ventana de 24 h está abierta. Se guarda en su conversación. Nunca lanza.
    /// Devuelve si se envió.</summary>
    private async Task<bool> SendAsync(Tenant t, string body, CancellationToken ct)
    {
        var tel = TelDueno(t);
        var now = clock.GetUtcNow().UtcDateTime;
        try
        {
            var conv = await ConversationStore.GetOrCreateAsync(db, t.Id, tel, now, ct);
            var ultimo = await db.Mensajes.Where(m => m.ConversacionId == conv.Id && m.Direccion == DireccionMensaje.Entrante)
                .MaxAsync(m => (DateTime?)m.CreadoUTC, ct);
            if (ultimo is null || now - ultimo > VentanaWhatsApp)
            {
                log.LogWarning("Ventana de 24 h cerrada con el dueño del negocio {Tenant}: no se le mandó texto libre", t.Id);
                return false;
            }

            await wa.SendTextAsync(t, tel, body, ct);
            db.Mensajes.Add(new Mensaje
            {
                TenantId = t.Id, ConversacionId = conv.Id, Direccion = DireccionMensaje.Saliente,
                Contenido = body, CreadoUTC = now, Procesado = true,
            });
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "No se pudo escribirle al dueño del negocio {Tenant}", t.Id);
            return false;
        }
    }
}
