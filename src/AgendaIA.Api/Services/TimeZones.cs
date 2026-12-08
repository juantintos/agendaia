using System.Collections.Concurrent;
using System.Globalization;

namespace AgendaIA.Services;

public static class TimeZones
{
    private static readonly ConcurrentDictionary<string, TimeZoneInfo> Cache = new();

    public static TimeZoneInfo Get(string id) => Cache.GetOrAdd(id, TimeZoneInfo.FindSystemTimeZoneById);

    /// <summary>Hora local (sin zona) del tenant -> UTC. Si cae en un hueco de horario de verano, avanza una hora.</summary>
    public static DateTime ToUtc(DateTime local, TimeZoneInfo tz)
    {
        var l = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(l)) l = l.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(l, tz);
    }

    public static DateTime ToLocal(DateTime utc, TimeZoneInfo tz) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), tz);
}

public static class Fechas
{
    private static readonly string[] Dias = ["domingo", "lunes", "martes", "miércoles", "jueves", "viernes", "sábado"];
    private static readonly string[] Meses =
        ["enero", "febrero", "marzo", "abril", "mayo", "junio", "julio", "agosto", "septiembre", "octubre", "noviembre", "diciembre"];

    /// <summary>"martes 1 de diciembre, 10:00 a.m." (sin depender de la cultura/ICU del servidor).</summary>
    public static string DiaSemana(DateOnly d) => Dias[(int)d.DayOfWeek];

    public static string Label(DateTime local)
    {
        var h12 = local.Hour % 12 == 0 ? 12 : local.Hour % 12;
        var ampm = local.Hour < 12 ? "a.m." : "p.m.";
        return $"{Dias[(int)local.DayOfWeek]} {local.Day} de {Meses[local.Month - 1]}, {h12}:{local.Minute:00} {ampm}";
    }

    public static string DiaSemana(DateTime local) => Dias[(int)local.DayOfWeek];
    /// <summary>"10:00 a.m."</summary>
    public static string Hora(DateTime local) =>
        $"{(local.Hour % 12 == 0 ? 12 : local.Hour % 12)}:{local.Minute:00} {(local.Hour < 12 ? "a.m." : "p.m.")}";
    /// <summary>"lunes 7 de diciembre"</summary>
    public static string Dia(DateOnly d) => $"{Dias[(int)d.DayOfWeek]} {d.Day} de {Meses[d.Month - 1]}";
    public static string Iso(DateTime local) => local.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture);
}
