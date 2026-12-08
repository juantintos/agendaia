using System.Text.RegularExpressions;

namespace AgendaIA.Whatsapp;

/// <summary>
/// Convierte el Markdown que a veces escriben los LLM al formato de WhatsApp antes de enviar:
/// **negritas** → *negritas*, __cursivas__ → _cursivas_, "# Título" → *Título*. El prompt ya lo pide;
/// esto es la red de seguridad, porque en WhatsApp el Markdown se ve con los símbolos literales.
/// </summary>
public static partial class WhatsAppFormat
{
    [GeneratedRegex(@"\*\*(.+?)\*\*", RegexOptions.Singleline)] private static partial Regex DobleAsterisco();
    [GeneratedRegex(@"__(.+?)__", RegexOptions.Singleline)] private static partial Regex DobleGuion();
    [GeneratedRegex(@"^#{1,6}\s+(.+)$", RegexOptions.Multiline)] private static partial Regex Titulo();
    [GeneratedRegex(@"[ \t]+$", RegexOptions.Multiline)] private static partial Regex EspaciosFinales();

    public static string FromMarkdown(string text)
    {
        var t = DobleAsterisco().Replace(text, "*$1*");
        t = DobleGuion().Replace(t, "_$1_");
        t = Titulo().Replace(t, "*$1*");
        return EspaciosFinales().Replace(t, "").Trim();
    }
}
