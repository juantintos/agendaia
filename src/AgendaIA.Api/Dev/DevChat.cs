using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgendaIA.Data;
using AgendaIA.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgendaIA.Dev;

/// <summary>
/// Chat de prueba en /dev/chat. Solo se registra con WhatsApp:Mode=Log (nunca en producción).
/// Los mensajes entran por el webhook real, firmados con el AppSecret, igual que los de Meta.
/// </summary>
public static class DevChat
{
    public record EnviarReq(string Pnid, string Telefono, string Texto);
    public record ConvReq(string Pnid, string Telefono);

    public static void MapDevChat(this IEndpointRouteBuilder app)
    {
        app.MapGet("/dev/chat", () => Results.Content(Html, "text/html; charset=utf-8"));

        app.MapGet("/dev/chat/tenants", async (AgendaDbContext db, CancellationToken ct) =>
            await db.Tenants.AsNoTracking().Where(t => t.Activo)
                .Select(t => new { t.Id, t.Nombre, pnid = t.WhatsappPhoneNumberId }).ToListAsync(ct));

        app.MapPost("/dev/chat/enviar", async (EnviarReq r, HttpContext http, IHttpClientFactory hf,
            IOptions<WhatsAppOptions> opt, CancellationToken ct) =>
        {
            var payload = JsonSerializer.Serialize(new
            {
                @object = "whatsapp_business_account",
                entry = new[] { new { id = "0", changes = new[] { new { field = "messages", value = new
                {
                    messaging_product = "whatsapp",
                    metadata = new { display_phone_number = "0", phone_number_id = r.Pnid },
                    contacts = new[] { new { profile = new { name = "Chat de prueba" }, wa_id = r.Telefono } },
                    messages = new[] { new
                    {
                        from = r.Telefono, id = "wamid.DEV" + Guid.NewGuid().ToString("N"),
                        timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(),
                        type = "text", text = new { body = r.Texto }
                    } }
                } } } } }
            });
            var bytes = Encoding.UTF8.GetBytes(payload);
            var sig = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(opt.Value.AppSecret), bytes)).ToLowerInvariant();

            using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{http.Connection.LocalPort}/webhooks/whatsapp")
            { Content = new ByteArrayContent(bytes) };
            req.Content.Headers.ContentType = new("application/json");
            req.Headers.Add("X-Hub-Signature-256", "sha256=" + sig);
            using var res = await hf.CreateClient().SendAsync(req, ct);
            return Results.StatusCode((int)res.StatusCode);
        });

        // Estado de la conversación: mensajes nuevos, tools ejecutadas, si el bot está "escribiendo" o pausado.
        app.MapGet("/dev/chat/estado", async (string pnid, string telefono, long despues, long traceDespues,
            AgendaDbContext db, DevTrace trace, CancellationToken ct) =>
        {
            var conv = await (from c in db.Conversaciones.AsNoTracking()
                              join t in db.Tenants on c.TenantId equals t.Id
                              where t.WhatsappPhoneNumberId == pnid && c.ClienteTelefono == telefono
                              select c).FirstOrDefaultAsync(ct);
            if (conv is null) return Results.Ok(new { existe = false });

            var mensajes = await db.Mensajes.AsNoTracking()
                .Where(m => m.ConversacionId == conv.Id && m.Id > despues).OrderBy(m => m.Id)
                .Select(m => new { m.Id, entrante = m.Direccion == DireccionMensaje.Entrante, texto = m.Contenido, utc = m.CreadoUTC })
                .ToListAsync(ct);
            var pendientes = await db.Mensajes.AnyAsync(m => m.ConversacionId == conv.Id
                && m.Direccion == DireccionMensaje.Entrante && !m.Procesado, ct);

            return Results.Ok(new
            {
                existe = true,
                pausado = conv.EstadoBot == EstadoBot.PausadoPorHumano,
                motivoPausa = conv.MotivoPausa,
                escribiendo = pendientes && conv.EstadoBot == EstadoBot.Activo,
                procesando = conv.ProcesandoDesdeUTC != null,
                mensajes,
                tools = trace.Since(conv.Id, traceDespues)
            });
        });

        app.MapPost("/dev/chat/reanudar", async (ConvReq r, AgendaDbContext db, CancellationToken ct) =>
        {
            var tenantId = await db.Tenants.Where(t => t.WhatsappPhoneNumberId == r.Pnid).Select(t => t.Id).FirstOrDefaultAsync(ct);
            await db.Conversaciones.Where(c => c.TenantId == tenantId && c.ClienteTelefono == r.Telefono)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.EstadoBot, EstadoBot.Activo)
                                          .SetProperty(c => c.MotivoPausa, (string?)null)
                                          .SetProperty(c => c.PausadoDesdeUTC, (DateTime?)null)
                                          .SetProperty(c => c.IntentosProceso, 0), ct);
            return Results.Ok();
        });
    }

    private const string Html = """
<!DOCTYPE html>
<html lang="es">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>AgendaIA · chat de prueba</title>
<style>
  :root { --verde:#075e54; --verde2:#128c7e; --fondo:#efeae2; --mio:#d9fdd3; --suyo:#fff; --tinta:#111b21; --gris:#667781; }
  * { box-sizing:border-box; }
  body { margin:0; font:15px/1.4 -apple-system, system-ui, sans-serif; color:var(--tinta); background:#d1d7db; display:flex; height:100vh; }
  #app { display:flex; flex:1; max-width:1200px; margin:0 auto; background:var(--fondo); box-shadow:0 0 20px #0002; }
  #chat { flex:1; display:flex; flex-direction:column; min-width:0; }
  header { background:var(--verde); color:#fff; padding:10px 14px; display:flex; gap:10px; align-items:center; flex-wrap:wrap; }
  header .titulo { font-weight:600; flex:1; min-width:160px; }
  header .sub { font-size:12px; opacity:.85; font-weight:400; display:block; }
  header select, header input { font:inherit; font-size:13px; padding:4px 6px; border-radius:6px; border:0; }
  header input { width:140px; }
  header button, #barra button { font:inherit; font-size:13px; padding:5px 10px; border-radius:6px; border:0; background:var(--verde2); color:#fff; cursor:pointer; }
  #pausa { display:none; background:#fff3c4; color:#5c4400; padding:8px 14px; font-size:13px; align-items:center; gap:10px; }
  #pausa button { margin-left:auto; }
  #mensajes { flex:1; overflow-y:auto; padding:16px 6%; display:flex; flex-direction:column; gap:4px; }
  .msg { max-width:75%; padding:6px 9px 4px; border-radius:8px; box-shadow:0 1px .5px #0002; white-space:pre-wrap; word-wrap:break-word; }
  .msg.in { align-self:flex-end; background:var(--mio); }
  .msg.out { align-self:flex-start; background:var(--suyo); }
  .msg .hora { font-size:11px; color:var(--gris); text-align:right; margin-top:2px; }
  .escribiendo { align-self:flex-start; color:var(--gris); font-style:italic; font-size:13px; padding:4px 8px; }
  #barra { display:flex; gap:8px; padding:8px 12px; background:#f0f2f5; }
  #barra textarea { flex:1; resize:none; font:inherit; padding:9px 12px; border-radius:8px; border:0; height:42px; }
  #barra button { padding:0 18px; }
  aside { width:340px; border-left:1px solid #0001; background:#fafafa; display:flex; flex-direction:column; }
  aside h2 { margin:0; font-size:13px; padding:12px 14px; border-bottom:1px solid #0001; color:var(--gris); text-transform:uppercase; letter-spacing:.04em; }
  #tools { flex:1; overflow-y:auto; padding:8px; display:flex; flex-direction:column; gap:6px; }
  .tool { background:#fff; border:1px solid #0001; border-radius:6px; padding:6px 8px; font-size:12px; }
  .tool b { color:var(--verde); }
  .tool pre { margin:4px 0 0; white-space:pre-wrap; word-break:break-word; font-size:11px; color:#333; max-height:160px; overflow:auto; }
  .tool .err { color:#b00020; }
  .vacio { color:var(--gris); font-size:13px; padding:8px; }
  @media (max-width: 800px) { aside { display:none; } }
</style>
</head>
<body>
<div id="app">
  <section id="chat">
    <header>
      <span class="titulo" id="titulo">AgendaIA<span class="sub">chat de prueba · los mensajes pasan por el webhook real</span></span>
      <select id="tenant" title="Negocio"></select>
      <input id="tel" title="Teléfono del cliente simulado">
      <button id="nuevo" title="Empieza una conversación nueva con otro teléfono">Nuevo cliente</button>
    </header>
    <div id="pausa">⏸ Bot pausado (transferido a humano): <span id="motivo"></span><button id="reanudar">Reanudar bot</button></div>
    <div id="mensajes"></div>
    <div id="barra">
      <textarea id="texto" placeholder="Escribe como si fueras el cliente… (Enter envía, Shift+Enter salto de línea)"></textarea>
      <button id="enviar">Enviar</button>
    </div>
  </section>
  <aside>
    <h2>Tools que llamó el agente</h2>
    <div id="tools"><div class="vacio">Aquí aparecen las llamadas a tools y sus resultados.</div></div>
  </aside>
</div>
<script>
const $ = id => document.getElementById(id);
let ultimoId = 0, ultimaTool = 0, sesion = 0;

const telAleatorio = () => '52133' + String(Math.floor(Math.random() * 1e8)).padStart(8, '0');
$('tel').value = localStorage.getItem('devchat.tel') || telAleatorio();

function reiniciar() {
  sesion++; ultimoId = 0; ultimaTool = 0;
  $('mensajes').innerHTML = '';
  $('tools').innerHTML = '<div class="vacio">Aquí aparecen las llamadas a tools y sus resultados.</div>';
  localStorage.setItem('devchat.tel', $('tel').value);
}

function hora(utc) {
  return new Date(utc.endsWith('Z') ? utc : utc + 'Z').toLocaleTimeString('es-MX', { hour: '2-digit', minute: '2-digit' });
}

// Formato de WhatsApp (*negritas*, _cursivas_, ~tachado~), escapando HTML primero.
function formatoWhatsApp(t) {
  const esc = t.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
  return esc
    .replace(/(^|[\s(])\*([^*\n]+)\*(?=[\s.,!?:;)]|$)/gm, '$1<b>$2</b>')
    .replace(/(^|[\s(])_([^_\n]+)_(?=[\s.,!?:;)]|$)/gm, '$1<i>$2</i>')
    .replace(/(^|[\s(])~([^~\n]+)~(?=[\s.,!?:;)]|$)/gm, '$1<s>$2</s>');
}

function pintarMensaje(m) {
  const d = document.createElement('div');
  d.className = 'msg ' + (m.entrante ? 'in' : 'out');
  d.innerHTML = formatoWhatsApp(m.texto);
  const h = document.createElement('div'); h.className = 'hora'; h.textContent = hora(m.utc);
  d.appendChild(h);
  $('mensajes').insertBefore(d, $('mensajes').querySelector('.escribiendo'));
}

function bonito(s) { try { return JSON.stringify(JSON.parse(s), null, 1); } catch { return s; } }

function pintarTool(t) {
  if ($('tools').querySelector('.vacio')) $('tools').innerHTML = '';
  const d = document.createElement('div'); d.className = 'tool';
  const error = /"(error|ok)":\s*(false|"[^"]*")/.test(t.output) && !/"ok":\s*true/.test(t.output);
  d.innerHTML = '<b></b> <span class="hora"></span><pre class="in"></pre><pre class="out"></pre>';
  d.querySelector('b').textContent = t.tool;
  d.querySelector('.hora').textContent = hora(t.utc);
  d.querySelector('.in').textContent = '→ ' + bonito(t.input);
  d.querySelector('.out').textContent = '← ' + bonito(t.output);
  if (error) d.querySelector('.out').classList.add('err');
  $('tools').appendChild(d);
  $('tools').scrollTop = $('tools').scrollHeight;
}

async function refrescar() {
  const s = sesion;
  const q = new URLSearchParams({ pnid: $('tenant').value, telefono: $('tel').value, despues: ultimoId, traceDespues: ultimaTool });
  const r = await fetch('/dev/chat/estado?' + q).then(r => r.json()).catch(() => null);
  if (!r || s !== sesion || !r.existe) return;

  const abajo = $('mensajes').scrollHeight - $('mensajes').scrollTop - $('mensajes').clientHeight < 60;
  for (const m of r.mensajes) { pintarMensaje(m); ultimoId = m.id; }
  for (const t of r.tools) { pintarTool(t); ultimaTool = t.seq; }

  let e = $('mensajes').querySelector('.escribiendo');
  if (r.escribiendo && !e) { e = document.createElement('div'); e.className = 'escribiendo'; $('mensajes').appendChild(e); }
  if (e) {
    if (r.escribiendo) e.textContent = r.procesando ? 'escribiendo…' : 'esperando más mensajes (debounce)…';
    else e.remove();
  }
  $('pausa').style.display = r.pausado ? 'flex' : 'none';
  $('motivo').textContent = r.motivoPausa || '';
  if (abajo || r.mensajes.length) $('mensajes').scrollTop = $('mensajes').scrollHeight;
}

async function enviar() {
  const texto = $('texto').value.trim();
  if (!texto) return;
  $('texto').value = '';
  const r = await fetch('/dev/chat/enviar', {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ pnid: $('tenant').value, telefono: $('tel').value, texto })
  });
  if (!r.ok) alert('El webhook respondió ' + r.status);
  refrescar();
}

$('enviar').onclick = enviar;
$('texto').addEventListener('keydown', e => { if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); enviar(); } });
$('nuevo').onclick = () => { $('tel').value = telAleatorio(); reiniciar(); $('texto').focus(); };
$('tel').onchange = reiniciar;
$('tenant').onchange = () => { localStorage.setItem('devchat.pnid', $('tenant').value); reiniciar(); };
$('reanudar').onclick = async () => {
  await fetch('/dev/chat/reanudar', { method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ pnid: $('tenant').value, telefono: $('tel').value }) });
  refrescar();
};

(async () => {
  const tenants = await fetch('/dev/chat/tenants').then(r => r.json());
  for (const t of tenants) $('tenant').add(new Option(t.nombre, t.pnid));
  const guardado = localStorage.getItem('devchat.pnid');
  if (guardado && tenants.some(t => t.pnid === guardado)) $('tenant').value = guardado;
  reiniciar();
  setInterval(refrescar, 1000);
  $('texto').focus();
})();
</script>
</body>
</html>
""";
}
