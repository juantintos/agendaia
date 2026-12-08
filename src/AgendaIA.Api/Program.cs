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

builder.Services.AddTransient<LlmRetryHandler>();
var llmTimeout = TimeSpan.FromSeconds(builder.Configuration.GetValue("Llm:TimeoutSeconds", 60));
switch (builder.Configuration["Llm:Mode"]?.ToLowerInvariant())
{
    case "openai": builder.Services.AddHttpClient<ILlmClient, OpenAiCompatibleLlmClient>(c => c.Timeout = llmTimeout).AddHttpMessageHandler<LlmRetryHandler>(); break;
    default: builder.Services.AddHttpClient<ILlmClient, AnthropicLlmClient>(c => c.Timeout = llmTimeout).AddHttpMessageHandler<LlmRetryHandler>(); break;
}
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
