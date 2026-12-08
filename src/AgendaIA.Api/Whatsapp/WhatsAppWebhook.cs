using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgendaIA.Data;
using AgendaIA.Domain;
using AgendaIA.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgendaIA.Whatsapp;

public record Incoming(string PhoneNumberId, string From, string MessageId, string Text);

public static class WhatsAppWebhook
{
    public static void MapWhatsAppWebhook(this IEndpointRouteBuilder app)
    {
        // Verificación inicial de Meta
        app.MapGet("/webhooks/whatsapp", (HttpRequest req, IOptions<WhatsAppOptions> opt) =>
            req.Query["hub.mode"] == "subscribe" && req.Query["hub.verify_token"] == opt.Value.VerifyToken
                ? Results.Text(req.Query["hub.challenge"].ToString())
                : Results.StatusCode(403));

        // Mensajes entrantes. Responde 200 rápido: el LLM se invoca en el worker (debounce), no aquí.
        app.MapPost("/webhooks/whatsapp", async (
            HttpRequest req, AgendaDbContext db, OwnerChannel owner, IOptions<WhatsAppOptions> opt,
            TimeProvider clock, ILoggerFactory lf, CancellationToken ct) =>
        {
            var log = lf.CreateLogger("WhatsAppWebhook");
            using var ms = new MemoryStream();
            await req.Body.CopyToAsync(ms, ct);
            var raw = ms.ToArray();

            if (!ValidSignature(req.Headers["X-Hub-Signature-256"].ToString(), raw, opt.Value.AppSecret))
                return Results.Unauthorized();

            try
            {
                using var doc = JsonDocument.Parse(raw);
                foreach (var inc in Extract(doc.RootElement).ToList())
                {
                    var tenant = await db.Tenants.AsNoTracking()
                        .FirstOrDefaultAsync(t => t.WhatsappPhoneNumberId == inc.PhoneNumberId && t.Activo, ct);
                    if (tenant is null) { log.LogWarning("Tenant desconocido para phone_number_id {Id}", inc.PhoneNumberId); continue; }

                    // El dueño no es un cliente: lo que escribe son comandos (PAUSA / SIGUE / ESTADO).
                    if (OwnerChannel.EsDueno(tenant, inc.From))
                    {
                        await owner.HandleIncomingAsync(tenant, inc.MessageId, inc.Text, ct);
                        continue;
                    }

                    var now = clock.GetUtcNow().UtcDateTime;
                    var conv = await ConversationStore.GetOrCreateAsync(db, tenant.Id, inc.From, now, ct);
                    // Pausa de esta conversación (transferida a una persona) o pausa general del dueño.
                    var silenciado = conv.EstadoBot == EstadoBot.PausadoPorHumano || tenant.BotPausadoDesdeUTC is not null;

                    var msg = new Mensaje
                    {
                        TenantId = tenant.Id, ConversacionId = conv.Id, Direccion = DireccionMensaje.Entrante,
                        Contenido = inc.Text, WaMessageId = inc.MessageId, CreadoUTC = now,
                        // Bot pausado: se guarda para el humano pero NO se procesa con el LLM.
                        Procesado = silenciado
                    };
                    db.Mensajes.Add(msg);
                    try { await db.SaveChangesAsync(ct); }
                    catch (DbUpdateException) { db.Entry(msg).State = EntityState.Detached; continue; /* reintento de Meta: ya existe */ }

                    if (silenciado) await owner.ReenviarAsync(tenant, inc.From, inc.Text, ct);   // nunca lanza
                }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                log.LogError(ex, "Payload de WhatsApp no válido");   // 200 igualmente para evitar tormenta de reintentos
            }
            return Results.Ok();
        });
    }

    private static bool ValidSignature(string header, byte[] body, string secret)
    {
        if (string.IsNullOrEmpty(secret) || !header.StartsWith("sha256=", StringComparison.Ordinal)) return false;
        byte[] provided;
        try { provided = Convert.FromHexString(header["sha256=".Length..]); } catch (FormatException) { return false; }
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body);
        return CryptographicOperations.FixedTimeEquals(expected, provided);
    }

    private static IEnumerable<Incoming> Extract(JsonElement root)
    {
        if (!root.TryGetProperty("entry", out var entries)) yield break;
        foreach (var entry in entries.EnumerateArray())
        {
            if (!entry.TryGetProperty("changes", out var changes)) continue;
            foreach (var ch in changes.EnumerateArray())
            {
                if (!ch.TryGetProperty("value", out var v) || !v.TryGetProperty("messages", out var msgs)) continue; // "statuses" se ignoran
                var pnid = v.GetProperty("metadata").GetProperty("phone_number_id").GetString()!;
                foreach (var m in msgs.EnumerateArray())
                {
                    var type = m.GetProperty("type").GetString() ?? "";
                    var text = type switch
                    {
                        "text" => m.GetProperty("text").GetProperty("body").GetString() ?? "",
                        "button" => m.GetProperty("button").GetProperty("text").GetString() ?? "",   // respuesta rápida de plantilla
                        "interactive" => InteractiveTitle(m.GetProperty("interactive")),
                        _ => $"[El cliente envió un mensaje de tipo '{type}', que no puedo leer]"
                    };
                    yield return new Incoming(pnid, m.GetProperty("from").GetString()!, m.GetProperty("id").GetString()!, text);
                }
            }
        }
    }

    private static string InteractiveTitle(JsonElement i)
    {
        foreach (var key in new[] { "button_reply", "list_reply" })
            if (i.TryGetProperty(key, out var r) && r.TryGetProperty("title", out var t)) return t.GetString() ?? "";
        return "";
    }
}
