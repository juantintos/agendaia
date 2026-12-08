using AgendaIA.Data;
using AgendaIA.Domain;
using Microsoft.EntityFrameworkCore;

namespace AgendaIA.Services;

/// <summary>
/// Arma el resumen diario del dueño: las citas de hoy y lo que pasó ayer (conversaciones atendidas, citas agendadas
/// por el asistente, cancelaciones) más las conversaciones que siguen en pausa. Lo usan el comando RESUMEN y el
/// DailySummaryWorker. Todas las fechas son del día local del negocio.
/// </summary>
public class DailySummary(AgendaDbContext db, TimeProvider clock)
{
    private const int MaxCitas = 15;

    /// <param name="Texto">Mensaje completo (texto libre).</param>
    /// <param name="VariablesPlantilla">Las 4 variables de la plantilla resumen_diario_dueno, sin saltos de línea.</param>
    /// <param name="HayAlgo">False si no hay citas hoy ni movimiento ayer ni pausas: el aviso automático se omite.</param>
    public record Resumen(string Texto, string[] VariablesPlantilla, bool HayAlgo);

    public async Task<Resumen> BuildAsync(Tenant t, CancellationToken ct)
    {
        var tz = TimeZones.Get(t.ZonaHoraria);
        var hoy = DateOnly.FromDateTime(TimeZones.ToLocal(clock.GetUtcNow().UtcDateTime, tz));
        var ayer = hoy.AddDays(-1);
        DateTime Utc(DateOnly d) => TimeZones.ToUtc(d.ToDateTime(TimeOnly.MinValue), tz);
        DateTime ayerIni = Utc(ayer), hoyIni = Utc(hoy), mananaIni = Utc(hoy.AddDays(1));
        var dueno = new string((t.TelefonoDueno ?? "").Where(char.IsAsciiDigit).ToArray());

        var citasHoy = await db.Citas.AsNoTracking()
            .Where(c => c.TenantId == t.Id && c.Estado != EstadoCita.Cancelada
                        && c.FechaHoraInicioUTC >= hoyIni && c.FechaHoraInicioUTC < mananaIni)
            .OrderBy(c => c.FechaHoraInicioUTC)
            .Select(c => new { c.FechaHoraInicioUTC, Cliente = c.Cliente.NombreCompleto, c.Cliente.Telefono, Servicio = c.Servicio.Nombre, Especialista = c.Especialista.Nombre })
            .ToListAsync(ct);

        var agendadas = await db.Citas.CountAsync(c => c.TenantId == t.Id && c.Origen == OrigenCita.BotIA
                                                        && c.CreadaUTC >= ayerIni && c.CreadaUTC < hoyIni, ct);
        var canceladas = await db.Citas.CountAsync(c => c.TenantId == t.Id && c.Estado == EstadoCita.Cancelada
                                                         && c.ActualizadaUTC >= ayerIni && c.ActualizadaUTC < hoyIni, ct);
        var conversaciones = await db.Mensajes
            .Where(m => m.TenantId == t.Id && m.Direccion == DireccionMensaje.Entrante && m.CreadoUTC >= ayerIni && m.CreadoUTC < hoyIni)
            .Join(db.Conversaciones.Where(c => c.ClienteTelefono != dueno), m => m.ConversacionId, c => c.Id, (m, c) => c.Id)
            .Distinct().CountAsync(ct);
        var enPausa = await db.Conversaciones.CountAsync(c => c.TenantId == t.Id && c.EstadoBot == EstadoBot.PausadoPorHumano
                                                               && c.ClienteTelefono != dueno, ct);
        var pausaGeneral = await db.Tenants.Where(x => x.Id == t.Id).Select(x => x.BotPausadoDesdeUTC).FirstAsync(ct) is not null;
        var abreHoy = (await HorarioNegocio.PorDiaAsync(db, t.Id, ct)).ContainsKey((int)hoy.DayOfWeek);

        // ---- texto libre ----
        var n = citasHoy.Count;
        var cuantas = n == 1 ? "1 cita" : $"{n} citas";
        var hoyTxt = $"*Hoy, {Fechas.Dia(hoy)}*";
        if (n == 0) hoyTxt += abreHoy ? "\nSin citas por ahora." : "\nSin citas. Hoy no abres.";
        else
        {
            hoyTxt += $" ({cuantas})\n" + string.Join("\n", citasHoy.Take(MaxCitas).Select(c =>
                $"• {Fechas.Hora(TimeZones.ToLocal(c.FechaHoraInicioUTC, tz))} · {c.Cliente ?? OwnerChannel.Ultimos10(c.Telefono)} · {c.Servicio} · con {c.Especialista}"));
            if (n > MaxCitas) hoyTxt += $"\n…y {n - MaxCitas} más.";
        }

        var actividad = Actividad(conversaciones, agendadas, canceladas);
        var ayerTxt = $"*Ayer, {Fechas.Dia(ayer)}*\n• {Mayuscula(actividad)}.";
        if (enPausa > 0)
            ayerTxt += $"\n• {(enPausa == 1 ? "1 conversación sigue" : $"{enPausa} conversaciones siguen")} en pausa. Escribe *ESTADO* para verlas.";
        if (pausaGeneral) ayerTxt += "\n• Ojo: el asistente está en *pausa general*. Escribe *SIGUE* para reactivarlo.";

        var texto = $"Buen día. Resumen de *{t.Nombre}*\n\n{hoyTxt}\n\n{ayerTxt}";

        // ---- plantilla (una línea por variable) ----
        var primera = n == 0 ? "" : $", la primera a las {Fechas.Hora(TimeZones.ToLocal(citasHoy[0].FechaHoraInicioUTC, tz))}";
        var hoyVar = n == 0 ? (abreHoy ? "sin citas por ahora" : "sin citas (hoy no abres)") : $"{cuantas}{primera}";
        var ayerVar = actividad + (enPausa > 0 ? $"; {(enPausa == 1 ? "1 conversación sigue" : $"{enPausa} conversaciones siguen")} en pausa" : "");
        string[] vars =
        [
            WhatsAppAdminNotifier.Param(t.Nombre, 60),
            WhatsAppAdminNotifier.Param(Fechas.Dia(hoy), 40),
            WhatsAppAdminNotifier.Param(hoyVar, 80),
            WhatsAppAdminNotifier.Param(ayerVar, 200),
        ];

        var hayAlgo = n > 0 || conversaciones > 0 || agendadas > 0 || canceladas > 0 || enPausa > 0 || pausaGeneral;
        return new Resumen(texto, vars, hayAlgo);
    }

    /// <summary>"el asistente atendió 5 conversaciones y agendó 2 citas; se canceló 1 cita"</summary>
    internal static string Actividad(int conversaciones, int agendadas, int canceladas)
    {
        if (conversaciones == 0 && agendadas == 0 && canceladas == 0) return "no hubo mensajes de clientes";
        var partes = new List<string>();
        if (conversaciones > 0) partes.Add($"atendió {Plural(conversaciones, "conversación", "conversaciones")}");
        partes.Add(agendadas > 0 ? $"agendó {Plural(agendadas, "cita", "citas")}" : "no agendó citas");
        var r = "el asistente " + string.Join(" y ", partes);
        if (canceladas > 0) r += canceladas == 1 ? "; se canceló 1 cita" : $"; se cancelaron {canceladas} citas";
        return r;
    }

    private static string Plural(int n, string uno, string varios) => n == 1 ? $"1 {uno}" : $"{n} {varios}";
    private static string Mayuscula(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
