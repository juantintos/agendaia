using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgendaIA.Agent;

/// <summary>Una tool ejecutada en el turno actual y lo que devolvió.</summary>
public record ToolCallRecord(string Name, string Output)
{
    public bool Ok => (bool?)Parse()?["ok"] == true;
    public JsonNode? Parse() { try { return JsonNode.Parse(Output); } catch (JsonException) { return null; } }
}

/// <summary>
/// Revisa la respuesta final del LLM ANTES de enviarla al cliente. Atrapa lo que el prompt no garantiza:
/// afirmar una acción que no se ejecutó, citar folios que no existen o filtrar texto interno (tools, ids, JSON).
/// Devuelve el problema en lenguaje natural (para pedirle al modelo que corrija) o null si la respuesta es válida.
/// </summary>
public static partial class ReplyGuard
{
    private static readonly string[] ToolNames = JsonSerializer.SerializeToNode(ToolDefinitions.All.Concat(ToolDefinitions.Dueno).ToArray())!
        .AsArray().Select(t => (string)t!["name"]!).Distinct().ToArray();

    private static readonly string[] Mutaciones = ["crear_cita", "reagendar_cita", "mover_cita", "cancelar_cita", "bloquear_horario", "quitar_bloqueo"];
    private static readonly string[] Consultas = ["obtener_citas_cliente", "ver_agenda"];

    // "tu cita está confirmada", "la cita quedó agendada", "ya he cancelado", "has agendado", "cancelé la cita",
    // "*Cita creada*", "quité el bloqueo"... Solo pasa si en el turno se ejecutó con éxito una acción que cambia la agenda.
    [GeneratedRegex(@"\b(tu|la|su|una) cita (ya )?(est[aá]|qued[oó]|ha quedado|ha sido|fue)( ya)?\s+(confirmada|agendada|reservada|registrada|creada|reprogramada|reagendada|movida|cambiada|cancelada)|\b(he|hemos|ya|has|ha) (agendado|reservado|registrado|reprogramado|reagendado|movido|cancelado|bloqueado|desbloqueado)\b|\b(qued[oó]|est[aá]|ha quedado)( ya)? (bloqueado|bloqueada|desbloqueado|desbloqueada|liberado|liberada)\b|\b(cancelé|agendé|reservé|reagendé|registré|moví|bloqueé|desbloqueé|quité)\b|\bcita (creada|agendada|movida|reagendada|cancelada)\b|\bbloqueo (creado|quitado|eliminado|listo)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex AfirmaAccion();

    // "transfiero tu conversación a un asesor", "paso tu solicitud a una persona del equipo"...
    [GeneratedRegex(@"\b(transfiero|transferir[eé]|transfiriendo|he transferido|paso|pasar[eé]|pasando|he pasado|canalizo|canalizar[eé])\b.{0,40}\b(asesor|agente|persona|humano|equipo)",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AfirmaTransferencia();

    // El token del folio debe tener al menos un dígito, para no capturar palabras ("el folio para confirmar").
    [GeneratedRegex(@"folio\W{0,6}#?([A-Za-z0-9-]*\d[A-Za-z0-9-]*)", RegexOptions.IgnoreCase)]
    private static partial Regex Folio();

    [GeneratedRegex(@"\b(servicio_id|especialista_id|cita_id|bloqueo_id|tool_use|tool_call)\b|\b(bloqueo|cita) id\b|\{\s*""", RegexOptions.IgnoreCase)]
    private static partial Regex TextoInterno();

    [GeneratedRegex(@"\p{Zs}")]
    internal static partial Regex Espacios();

    /// <param name="esDueno">Modo dueño: no hay transferencia a una persona (el dueño ES la persona).</param>
    public static string? Check(string reply, IReadOnlyList<ToolCallRecord> turno, Func<IReadOnlySet<string>> foliosDelCliente,
        bool esDueno = false)
    {
        // Los modelos usan espacios especiales (U+202F en "a. m.", "ID 1"): sin esto los patrones no los ven.
        reply = Espacios().Replace(reply, " ");
        if (TextoInterno().IsMatch(reply) || ToolNames.Any(n => reply.Contains(n, StringComparison.OrdinalIgnoreCase)))
            return "incluye texto interno (nombres de herramientas, ids o JSON) que el cliente no debe ver. Si querías usar una herramienta, llámala; no la escribas como texto";

        var hizoMutacion = turno.Any(t => Mutaciones.Contains(t.Name) && t.Ok);
        var consultoCitas = turno.Any(t => Consultas.Contains(t.Name));
        if (AfirmaAccion().IsMatch(reply) && !hizoMutacion && !consultoCitas)
            return "afirma que una cita se creó, movió o canceló, pero en este turno no se ejecutó ninguna de esas acciones con éxito";

        if (!esDueno && AfirmaTransferencia().IsMatch(reply) && !turno.Any(t => t.Name == "transferir_a_humano"))
            return "dice que transfiere la conversación a una persona, pero no llamaste a transferir_a_humano. Si de verdad corresponde transferir, llama a la herramienta; si no (por ejemplo, una pregunta fuera de tema), no lo menciones";

        var citados = Folio().Matches(reply).Select(m => m.Groups[1].Value.ToUpperInvariant()).Distinct().ToList();
        if (citados.Count > 0)
        {
            var reales = new HashSet<string>(FoliosEnTools(turno), StringComparer.OrdinalIgnoreCase);
            reales.UnionWith(foliosDelCliente());
            var falsos = citados.Where(f => !reales.Contains(f)).ToList();
            if (falsos.Count > 0)
                return $"menciona el folio {string.Join(", ", falsos)}, que no existe para este cliente. Usa solo folios devueltos por las herramientas";
        }
        return null;
    }

    private static IEnumerable<string> FoliosEnTools(IEnumerable<ToolCallRecord> turno)
    {
        foreach (var t in turno)
        {
            var n = t.Parse();
            if ((string?)n?["folio"] is { } f) yield return f;
            if (n?["citas"] is JsonArray citas)
                foreach (var c in citas) if ((string?)c?["folio"] is { } cf) yield return cf;
        }
    }
}
