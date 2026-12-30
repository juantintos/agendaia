using AgendaIA;
using AgendaIA.Agent;
using AgendaIA.Data;
using AgendaIA.Dev;
using AgendaIA.Services;
using AgendaIA.Whatsapp;
using AgendaIA.Workers;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<WhatsAppOptions>(builder.Configuration.GetSection("WhatsApp"));
builder.Services.Configure<LlmOptions>(builder.Configuration.GetSection("Llm"));
builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection("Agent"));
builder.Services.Configure<ResumenDiarioOptions>(builder.Configuration.GetSection("ResumenDiario"));

builder.Services.AddDbContext<AgendaDbContext>(o =>
    o.UseMySQL(builder.Configuration.GetConnectionString("Default")!));

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<IAdminNotifier, WhatsAppAdminNotifier>();
builder.Services.AddScoped<OwnerChannel>();

builder.Services.AddScoped<AvailabilityService>();
builder.Services.AddScoped<BookingService>();
builder.Services.AddScoped<PromptBuilder>();
builder.Services.AddScoped<ToolExecutor>();
builder.Services.AddScoped<AgentOrchestrator>();

// LLM: principal (Anthropic u OpenAI-compatible) y, si Llm:Respaldo:ApiKey está puesto, un respaldo OpenAI-compatible.
var llmCfg = builder.Configuration.GetSection("Llm").Get<LlmOptions>() ?? new LlmOptions();
var llmTimeout = TimeSpan.FromSeconds(llmCfg.TimeoutSeconds);
var hayRespaldo = llmCfg.Respaldo.Activo;
builder.Services.AddHttpClient("llm", c => c.Timeout = llmTimeout).AddHttpMessageHandler(sp =>
    new LlmRetryHandler(sp.GetRequiredService<ILogger<LlmRetryHandler>>(), hayRespaldo ? TimeSpan.Zero : TimeSpan.FromSeconds(30)));
if (hayRespaldo)
    builder.Services.AddHttpClient("llm-respaldo", c => c.Timeout = llmTimeout).AddHttpMessageHandler(sp =>
        new LlmRetryHandler(sp.GetRequiredService<ILogger<LlmRetryHandler>>(), TimeSpan.FromSeconds(30)));
builder.Services.AddScoped<ILlmClient>(sp =>
{
    var http = sp.GetRequiredService<IHttpClientFactory>();
    var o = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<LlmOptions>>();
    ILlmClient principal = string.Equals(o.Value.Mode, "OpenAI", StringComparison.OrdinalIgnoreCase)
        ? new OpenAiCompatibleLlmClient(http.CreateClient("llm"),
            new LlmEndpoint("principal", o.Value.BaseUrl, o.Value.ApiKey, o.Value.Model, o.Value.ReasoningEffort, o.Value.MaxTokens),
            sp.GetRequiredService<ILogger<OpenAiCompatibleLlmClient>>())
        : new AnthropicLlmClient(http.CreateClient("llm"), o, sp.GetRequiredService<ILogger<AnthropicLlmClient>>());
    if (!hayRespaldo) return principal;

    var r = o.Value.Respaldo;
    var respaldo = new OpenAiCompatibleLlmClient(http.CreateClient("llm-respaldo"),
        new LlmEndpoint("respaldo", r.BaseUrl, r.ApiKey, r.Model, r.ReasoningEffort, o.Value.MaxTokens),
        sp.GetRequiredService<ILogger<OpenAiCompatibleLlmClient>>());
    return new FallbackLlmClient(principal, respaldo, TimeSpan.FromSeconds(Math.Max(0, r.PausaPrincipalSegundos)),
        sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<FallbackLlmClient>>());
});
var devMode = string.Equals(builder.Configuration["WhatsApp:Mode"], "Log", StringComparison.OrdinalIgnoreCase);
if (devMode)
{
    builder.Services.AddSingleton<IWhatsAppSender, LogWhatsAppSender>();
    builder.Services.AddSingleton<DevTrace>();
    builder.Services.AddHttpClient();
}
else
    builder.Services.AddHttpClient<IWhatsAppSender, WhatsAppCloudSender>(c => c.Timeout = TimeSpan.FromSeconds(20));

builder.Services.AddHostedService<ConversationProcessorWorker>();
builder.Services.AddHostedService<ReminderWorker>();
builder.Services.AddHostedService<PauseExpiryWorker>();
builder.Services.AddHostedService<DailySummaryWorker>();
builder.Services.AddScoped<DailySummary>();

var app = builder.Build();
app.MapGet("/healthz", () => Results.Ok(new { ok = true }));
app.MapWhatsAppWebhook();
if (devMode) app.MapDevChat();   // chat de prueba en /dev/chat, solo con WhatsApp:Mode=Log
app.Run();
