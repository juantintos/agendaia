using System.Text.Json;
using System.Text.Json.Nodes;
using AgendaIA.Data;
using AgendaIA.Dev;
using AgendaIA.Domain;
using AgendaIA.Whatsapp;
using AgendaIA.Workers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgendaIA.Agent;

/// <summary>Procesa una conversación: arma contexto, corre el ciclo de tool calling y responde por WhatsApp.</summary>
public class AgentOrchestrator(
    AgendaDbContext db, ILlmClient llm, ToolExecutor tools, PromptBuilder prompts,
    IWhatsAppSender wa, IOptions<AgentOptions> opt, TimeProvider clock, ILogger<AgentOrchestrator> log,
    DevTrace? trace = null)
{
    private const string FallbackHandoff = "Para ayudarte mejor, voy a pasar tu conversación con una persona del equipo. Te contactarán en cuanto sea posible.";

    public async Task ProcessAsync(long conversacionId, CancellationToken ct)
    {
        var conv = await db.Conversaciones.FirstOrDefaultAsync(c => c.Id == conversacionId, ct);
        if (conv is null) return;
        var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Id == conv.TenantId && t.Activo, ct);
        if (tenant is null) return;

        var pending = await db.Mensajes.Where(m => m.TenantId == tenant.Id && m.ConversacionId == conv.Id
            && m.Direccion == DireccionMensaje.Entrante && !m.Procesado).ToListAsync(ct);
        if (pending.Count == 0) { await ReleaseAsync(conv.Id, ct); return; }

        if (conv.EstadoBot == EstadoBot.PausadoPorHumano)
        {
            await MarkProcessedAsync(tenant.Id, conv.Id, pending.Max(m => m.Id), ct);
            await ReleaseAsync(conv.Id, ct);
            return;
        }
        var maxId = pending.Max(m => m.Id);

        var history = await db.Mensajes.AsNoTracking()
            .Where(m => m.TenantId == tenant.Id && m.ConversacionId == conv.Id && m.Id <= maxId)
            .OrderByDescending(m => m.Id).Take(opt.Value.HistoryMessages).ToListAsync(ct);
        history.Reverse();

        var messages = BuildMessages(history);
        var system = await prompts.BuildAsync(tenant, ct);
        var ctx = new ToolContext(tenant, conv);
        var reply = "";
        var turno = new List<ToolCallRecord>();
        var correcciones = 0;
        IReadOnlySet<string>? folios = null;
        IReadOnlySet<string> FoliosDelCliente() => folios ??= (
            from c in db.Citas join cl in db.Clientes on c.ClienteId equals cl.Id
            where c.TenantId == tenant.Id && cl.TenantId == tenant.Id && cl.Telefono == conv.ClienteTelefono
            select c.Folio).ToHashSet(StringComparer.OrdinalIgnoreCase);

        for (var iter = 0; iter < opt.Value.MaxToolIterations; iter++)
        {
            var resp = await llm.CompleteAsync(system, messages, ToolDefinitions.All, ct);
            var blocks = resp.Content.OfType<JsonObject>().ToList();
            var toolUses = blocks.Where(b => (string?)b["type"] == "tool_use").ToList();

            if (toolUses.Count == 0)
            {
                var candidata = string.Join("\n\n", blocks.Where(b => (string?)b["type"] == "text")
                    .Select(b => (string?)b["text"]).Where(t => !string.IsNullOrWhiteSpace(t)));

                // Guardia: la respuesta no se envía si afirma algo que no ocurrió o filtra texto interno.
                var problema = string.IsNullOrWhiteSpace(candidata) ? null : ReplyGuard.Check(candidata, turno, FoliosDelCliente);
                if (problema is null) { reply = WhatsAppFormat.FromMarkdown(candidata); break; }

                log.LogWarning("Guardia rechazó respuesta (conv={Conv}, corrección {N}): {Problema}. Texto: {Texto}", conv.Id, correcciones + 1, problema, candidata);
                trace?.Add(conv.Id, "⚠ guardia", candidata, problema);
                if (++correcciones > 1) break;   // segunda respuesta inválida: reply vacío => pasa a humano (abajo)

                messages.Add(new LlmMessage("assistant", resp.Content.DeepClone()));
                messages.Add(new LlmMessage("user", JsonValue.Create(
                    $"[Mensaje del sistema, no del cliente] Tu respuesta anterior NO se envió porque {problema}. " +
                    "Si querías realizar una acción, llama primero a la herramienta correspondiente; si no, reescribe la respuesta sin afirmarla. " +
                    "Responde solo con el mensaje final para el cliente.")!));
                continue;
            }

            messages.Add(new LlmMessage("assistant", resp.Content.DeepClone()));
            var results = new JsonArray();
            foreach (var tu in toolUses)
            {
                var input = JsonSerializer.SerializeToElement(tu["input"]);
                var output = await tools.ExecuteAsync(ctx, (string)tu["name"]!, input, ct);
                turno.Add(new ToolCallRecord((string)tu["name"]!, output));
                trace?.Add(conv.Id, (string)tu["name"]!, input.GetRawText(), output);
                results.Add(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = (string)tu["id"]!, ["content"] = output });
            }
            messages.Add(new LlmMessage("user", results));
        }

        if (string.IsNullOrWhiteSpace(reply))
        {
            // El modelo no cerró en N iteraciones: mejor un humano que un bucle.
            log.LogWarning("Sin respuesta final tras {N} iteraciones. conv={Conv}", opt.Value.MaxToolIterations, conv.Id);
            if (conv.EstadoBot == EstadoBot.Activo)
                await tools.TransferirAsync(ctx, "sin_respuesta_del_agente", "El agente no pudo completar la solicitud.", ct);
            reply = FallbackHandoff;
        }

        // Enviar primero y persistir después: ante un fallo es preferible un duplicado a un cliente sin respuesta.
        await wa.SendTextAsync(tenant, conv.ClienteTelefono, reply, ct);

        await MarkProcessedAsync(tenant.Id, conv.Id, maxId, ct);
        db.Mensajes.Add(new Mensaje
        {
            TenantId = tenant.Id, ConversacionId = conv.Id, Direccion = DireccionMensaje.Saliente,
            Contenido = reply, Procesado = true, CreadoUTC = clock.GetUtcNow().UtcDateTime
        });
        await db.SaveChangesAsync(ct);
        await ReleaseAsync(conv.Id, ct);
    }

    /// <summary>Se llama desde un scope NUEVO tras una excepción. A los 3 fallos seguidos, pasa a humano.</summary>
    public async Task OnFailureAsync(long conversacionId, Exception ex, CancellationToken ct)
    {
        var conv = await db.Conversaciones.FirstOrDefaultAsync(c => c.Id == conversacionId, ct);
        if (conv is null) return;
        conv.IntentosProceso++;
        // Reintento con backoff corto (15 s, 30 s...) en vez de esperar a que el lock caduque (2 min):
        // se "envejece" el lock para que el worker lo vea abandonado al cumplirse el backoff.
        var backoff = TimeSpan.FromSeconds(15 * conv.IntentosProceso);
        conv.ProcesandoDesdeUTC = clock.GetUtcNow().UtcDateTime - ConversationProcessorWorker.StaleLock + backoff;
        await db.SaveChangesAsync(ct);

        if (conv.IntentosProceso < 3) return;
        var tenant = await db.Tenants.FirstAsync(t => t.Id == conv.TenantId, ct);
        await tools.TransferirAsync(new ToolContext(tenant, conv), "error_tecnico", $"El agente falló 3 veces: {ex.Message}", ct);
        var maxId = await db.Mensajes.Where(m => m.ConversacionId == conv.Id).MaxAsync(m => m.Id, ct);
        await MarkProcessedAsync(tenant.Id, conv.Id, maxId, ct);
        const string aviso = "Tuve un problema técnico. Una persona del equipo te contactará para ayudarte.";
        try
        {
            await wa.SendTextAsync(tenant, conv.ClienteTelefono, aviso, ct);
            // Se guarda como cualquier mensaje saliente: lo ve el equipo en el historial (y el chat de prueba).
            db.Mensajes.Add(new Mensaje
            {
                TenantId = tenant.Id, ConversacionId = conv.Id, Direccion = DireccionMensaje.Saliente,
                Contenido = aviso, Procesado = true, CreadoUTC = clock.GetUtcNow().UtcDateTime
            });
            await db.SaveChangesAsync(ct);
        }
        catch (Exception sendEx) { log.LogError(sendEx, "No se pudo avisar al cliente del fallo"); }
    }

    private Task MarkProcessedAsync(long tenantId, long convId, long upToId, CancellationToken ct) =>
        db.Mensajes.Where(m => m.TenantId == tenantId && m.ConversacionId == convId
                               && m.Direccion == DireccionMensaje.Entrante && !m.Procesado && m.Id <= upToId)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Procesado, true), ct);

    private Task ReleaseAsync(long convId, CancellationToken ct) =>
        db.Conversaciones.Where(c => c.Id == convId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ProcesandoDesdeUTC, (DateTime?)null).SetProperty(c => c.IntentosProceso, 0), ct);

    /// <summary>Entrante=user, Saliente=assistant; fusiona turnos consecutivos del mismo rol y asegura que empiece con user.</summary>
    private static List<LlmMessage> BuildMessages(List<Mensaje> history)
    {
        var turns = new List<(string Role, string Text)>();
        foreach (var m in history)
        {
            var role = m.Direccion == DireccionMensaje.Entrante ? "user" : "assistant";
            if (turns.Count > 0 && turns[^1].Role == role) turns[^1] = (role, turns[^1].Text + "\n" + m.Contenido);
            else turns.Add((role, m.Contenido));
        }
        while (turns.Count > 0 && turns[0].Role != "user") turns.RemoveAt(0);
        return turns.Select(t => new LlmMessage(t.Role, JsonValue.Create(t.Text)!)).ToList();
    }
}
