using System.Text.RegularExpressions;
using AgendaIA.Domain;
using AgendaIA.Whatsapp;
using Microsoft.Extensions.Options;

namespace AgendaIA.Services;

public interface IAdminNotifier
{
    Task NotifyHandoffAsync(Tenant tenant, string telefonoCliente, string? nombreCliente, string motivo, string resumen, CancellationToken ct);
}

/// <summary>
/// Avisa al dueño por WhatsApp (plantilla utility) que un cliente pidió hablar con una persona.
/// Se usa plantilla y no texto libre porque el dueño casi nunca tiene abierta la ventana de 24 h con el número del negocio.
/// Nunca lanza: si el aviso falla, la transferencia ya quedó hecha y solo se registra el error.
/// </summary>
public partial class WhatsAppAdminNotifier(IWhatsAppSender wa, IOptions<WhatsAppOptions> opt, ILogger<WhatsAppAdminNotifier> log) : IAdminNotifier
{
    public async Task NotifyHandoffAsync(Tenant tenant, string telefonoCliente, string? nombreCliente, string motivo, string resumen, CancellationToken ct)
    {
        log.LogWarning("HANDOFF tenant={Tenant} tel={Tel} motivo={Motivo}", tenant.Id, telefonoCliente, motivo);

        var dueno = SoloDigitos(tenant.TelefonoDueno);
        if (dueno.Length < 10)
        {
            log.LogWarning("El negocio {Tenant} no tiene TelefonoDueno: no se avisó la transferencia", tenant.Id);
            return;
        }

        var digitosCliente = SoloDigitos(telefonoCliente);
        string[] vars =
        [
            Param(tenant.Nombre, 60),
            Param(string.IsNullOrWhiteSpace(nombreCliente) ? $"+{digitosCliente}" : $"{nombreCliente} (+{digitosCliente})", 80),
            Param(MotivoLegible(motivo), 120),
            Param(resumen, 300),
            $"https://wa.me/{digitosCliente}",
        ];

        try
        {
            await wa.SendTemplateAsync(tenant, dueno, opt.Value.TemplateAvisoDueno, vars, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "No se pudo avisar al dueño del negocio {Tenant} sobre la transferencia de {Tel}", tenant.Id, telefonoCliente);
        }
    }

    private static string MotivoLegible(string motivo) => motivo switch
    {
        "error_tecnico" => "falla técnica del asistente",
        _ => motivo.Replace('_', ' '),
    };

    private static string SoloDigitos(string? s) => string.IsNullOrEmpty(s) ? "" : new string(s.Where(char.IsAsciiDigit).ToArray());

    /// <summary>Meta rechaza variables con saltos de línea, tabuladores o más de 4 espacios seguidos, o vacías.</summary>
    internal static string Param(string? s, int max)
    {
        var t = Espacios().Replace(s ?? "", " ").Trim();
        if (t.Length == 0) t = "-";
        return t.Length <= max ? t : t[..(max - 1)].TrimEnd() + "…";
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Espacios();
}
