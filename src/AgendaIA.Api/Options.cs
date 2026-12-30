namespace AgendaIA;

public class WhatsAppOptions
{
    /// <summary>"Cloud" (Meta) o "Log" (desarrollo: no envía nada, solo loguea).</summary>
    public string Mode { get; set; } = "Cloud";
    public string AppSecret { get; set; } = "";
    public string VerifyToken { get; set; } = "";
    public string GraphVersion { get; set; } = "v21.0";
    public string DefaultAccessToken { get; set; } = "";
    public string TemplateLanguage { get; set; } = "es_MX";
    /// <summary>Recordatorio 24 h antes. Apagado por defecto: basta con el de 2 h (cada plantilla utility cuesta ~USD 0.0085 en MX).</summary>
    public bool EnviarRecordatorio24h { get; set; } = false;
    public string TemplateRecordatorio24h { get; set; } = "recordatorio_cita_24h";
    public string TemplateRecordatorio2h { get; set; } = "recordatorio_cita_2h";
    /// <summary>Plantilla utility para avisar al dueño que un cliente pidió una persona (5 variables).</summary>
    public string TemplateAvisoDueno { get; set; } = "aviso_transferencia_dueno";
    /// <summary>Plantilla utility del resumen diario al dueño (4 variables). Solo se usa si su ventana de 24 h está cerrada.</summary>
    public string TemplateResumenDiario { get; set; } = "resumen_diario_dueno";
}

public class ResumenDiarioOptions
{
    /// <summary>Apaga el resumen diario para todos los negocios.</summary>
    public bool Activo { get; set; } = true;
    /// <summary>Hora local del negocio a partir de la cual se manda (si el servidor estuvo caído, se manda hasta 4 h después).</summary>
    public int HoraLocal { get; set; } = 8;
}

public class LlmOptions
{
    /// <summary>"Anthropic" (Claude) u "OpenAI" (cualquier API compatible con OpenAI Chat Completions, p. ej. Groq).</summary>
    public string Mode { get; set; } = "Anthropic";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "claude-sonnet-5-5";
    /// <summary>Solo Mode=OpenAI: URL base compatible con OpenAI (Groq: https://api.groq.com/openai/v1).</summary>
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";
    /// <summary>Solo Mode=OpenAI, modelos de razonamiento (p. ej. gpt-oss en Groq): "low" | "medium" | "high"; vacío = no se envía.</summary>
    public string ReasoningEffort { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 60;
    public int MaxTokens { get; set; } = 1024;
    /// <summary>Segundo proveedor (compatible con OpenAI) para cuando el principal falla o está en su límite de uso.</summary>
    public LlmRespaldoOptions Respaldo { get; set; } = new();
}

/// <summary>
/// Respaldo del LLM. Se activa con solo poner ApiKey. Por defecto Cerebras, que sirve el mismo modelo que Groq
/// (gpt-oss-120b): el prompt y las herramientas se comportan igual al cambiar de uno a otro.
/// </summary>
public class LlmRespaldoOptions
{
    public string ApiKey { get; set; } = "";
    public string BaseUrl { get; set; } = "https://api.cerebras.ai/v1";
    public string Model { get; set; } = "gpt-oss-120b";
    public string ReasoningEffort { get; set; } = "";
    /// <summary>Tras un 429 del principal, cuántos segundos se va directo al respaldo sin volver a intentar el principal.</summary>
    public int PausaPrincipalSegundos { get; set; } = 60;
    public bool Activo => !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(Model) && !string.IsNullOrWhiteSpace(BaseUrl);
}

/// <summary>Un proveedor compatible con OpenAI ya resuelto (principal o respaldo).</summary>
public record LlmEndpoint(string Nombre, string BaseUrl, string ApiKey, string Model, string? ReasoningEffort, int MaxTokens);

public class AgentOptions
{
    public int DebounceSeconds { get; set; } = 4;
    public int HistoryMessages { get; set; } = 15;
    public int MaxToolIterations { get; set; } = 6;
    /// <summary>Una conversación en pausa vuelve sola al asistente tras estas horas sin mensajes ni pausa nueva. 0 = nunca.</summary>
    public int ReactivarPausaHoras { get; set; } = 24;
}
