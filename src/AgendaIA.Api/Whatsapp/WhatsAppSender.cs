using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgendaIA.Domain;
using Microsoft.Extensions.Options;

namespace AgendaIA.Whatsapp;

public interface IWhatsAppSender
{
    Task SendTextAsync(Tenant tenant, string to, string body, CancellationToken ct);
    Task SendTemplateAsync(Tenant tenant, string to, string template, string[] bodyParams, CancellationToken ct);
}

/// <summary>WhatsApp Cloud API. Texto libre solo dentro de la ventana de 24h; fuera de ella, plantillas (HSM).</summary>
public class WhatsAppCloudSender(HttpClient http, IOptions<WhatsAppOptions> opt) : IWhatsAppSender
{
    public Task SendTextAsync(Tenant t, string to, string body, CancellationToken ct) =>
        PostAsync(t, new { messaging_product = "whatsapp", to, type = "text", text = new { body, preview_url = false } }, ct);

    public Task SendTemplateAsync(Tenant t, string to, string template, string[] bodyParams, CancellationToken ct) =>
        PostAsync(t, new
        {
            messaging_product = "whatsapp", to, type = "template",
            template = new
            {
                name = template,
                language = new { code = opt.Value.TemplateLanguage },
                components = new[] { new { type = "body", parameters = bodyParams.Select(p => new { type = "text", text = p }).ToArray() } }
            }
        }, ct);

    private async Task PostAsync(Tenant t, object payload, CancellationToken ct)
    {
        var token = string.IsNullOrWhiteSpace(t.WhatsappAccessToken) ? opt.Value.DefaultAccessToken : t.WhatsappAccessToken;
        using var req = new HttpRequestMessage(HttpMethod.Post,
            $"https://graph.facebook.com/{opt.Value.GraphVersion}/{t.WhatsappPhoneNumberId}/messages")
        { Content = JsonContent.Create(payload) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var res = await http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode)
            throw new HttpRequestException($"WhatsApp {(int)res.StatusCode}: {await res.Content.ReadAsStringAsync(ct)}");
    }
}
