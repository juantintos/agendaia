using AgendaIA.Data;
using Microsoft.EntityFrameworkCore;

namespace AgendaIA.Services;

/// <summary>
/// Horario del negocio calculado de los horarios de sus especialistas activos: un día está abierto si al menos uno trabaja.
/// Así el asistente no confunde el horario de citas con HorarioAtencionHumana (cuándo contesta una persona).
/// </summary>
public static class HorarioNegocio
{
    private static readonly string[] Nombres = ["domingo", "lunes", "martes", "miércoles", "jueves", "viernes", "sábado"];
    private static readonly int[] OrdenSemana = [1, 2, 3, 4, 5, 6, 0];

    /// <summary>Intervalos (unidos) por día de la semana: 0 = domingo ... 6 = sábado. Un día sin entrada está cerrado.</summary>
    public static async Task<Dictionary<int, List<(TimeOnly Inicio, TimeOnly Fin)>>> PorDiaAsync(AgendaDbContext db, long tenantId, CancellationToken ct)
    {
        var horarios = await (from h in db.HorariosLaborales.AsNoTracking()
                              join e in db.Especialistas.AsNoTracking() on h.EspecialistaId equals e.Id
                              where h.TenantId == tenantId && e.Activo
                              select new { h.DiaSemana, h.HoraInicio, h.HoraFin }).ToListAsync(ct);

        var r = new Dictionary<int, List<(TimeOnly, TimeOnly)>>();
        foreach (var g in horarios.GroupBy(h => h.DiaSemana))
        {
            var unidos = new List<(TimeOnly Inicio, TimeOnly Fin)>();
            foreach (var h in g.OrderBy(h => h.HoraInicio))
            {
                if (unidos.Count > 0 && h.HoraInicio <= unidos[^1].Fin)
                    unidos[^1] = (unidos[^1].Inicio, h.HoraFin > unidos[^1].Fin ? h.HoraFin : unidos[^1].Fin);
                else unidos.Add((h.HoraInicio, h.HoraFin));
            }
            r[g.Key] = unidos;
        }
        return r;
    }

    /// <summary>Ej.: "lunes a viernes de 10:00 a 14:00 y de 15:00 a 19:00; sábado de 10:00 a 15:00; domingo cerrado".</summary>
    public static string Texto(Dictionary<int, List<(TimeOnly Inicio, TimeOnly Fin)>> porDia)
    {
        if (porDia.Count == 0) return "no configurado";
        string Turnos(int d) => porDia.TryGetValue(d, out var l)
            ? " " + string.Join(" y ", l.Select(x => $"de {x.Inicio:HH\\:mm} a {x.Fin:HH\\:mm}"))
            : " cerrado";

        var partes = new List<string>();
        var i = 0;
        while (i < OrdenSemana.Length)
        {
            var j = i;
            while (j + 1 < OrdenSemana.Length && Turnos(OrdenSemana[j + 1]) == Turnos(OrdenSemana[i])) j++;
            var dias = i == j ? Nombres[OrdenSemana[i]]
                : j == i + 1 ? $"{Nombres[OrdenSemana[i]]} y {Nombres[OrdenSemana[j]]}"
                : $"{Nombres[OrdenSemana[i]]} a {Nombres[OrdenSemana[j]]}";
            partes.Add(dias + Turnos(OrdenSemana[i]));
            i = j + 1;
        }
        return string.Join("; ", partes);
    }
}
