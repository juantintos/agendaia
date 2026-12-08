using AgendaIA.Domain;

namespace AgendaIA.Whatsapp;

/// <summary>Para desarrollo local (WhatsApp:Mode=Log): no llama a Meta, solo escribe en el log.</summary>
public class LogWhatsAppSender(ILogger<LogWhatsAppSender> log) : IWhatsAppSender
{
    public Task SendTextAsync(Tenant t, string to, string body, CancellationToken ct)
    {
        log.LogInformation("[WA→{To}] ({Tenant}) {Body}", to, t.Nombre, body);
        return Task.CompletedTask;
    }

    public Task SendTemplateAsync(Tenant t, string to, string template, string[] bodyParams, CancellationToken ct)
    {
        log.LogInformation("[WA→{To}] ({Tenant}) plantilla {Template}: {Params}", to, t.Nombre, template, string.Join(" | ", bodyParams));
        return Task.CompletedTask;
    }
}
