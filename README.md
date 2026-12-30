# AgendaIA – Recepcionista virtual multi-tenant por WhatsApp

**Stack:** .NET 10 LTS (ASP.NET Core) · EF Core 10 + MySql.EntityFrameworkCore, el conector oficial de Oracle (MySQL 8) · WhatsApp Cloud API · LLM con tool calling (Anthropic Messages API, detrás de `ILlmClient`).

## Estructura

```
agendaia/
├── db/
│   ├── 001_schema.sql            # Tablas, índices, FKs compuestas por TenantId
│   └── 002_seed_demo.sql         # Barbería de ejemplo con 2 barberos
└── src/AgendaIA.Api/
    ├── Program.cs                # DI, endpoints, workers
    ├── Options.cs                # WhatsApp / Llm / Agent
    ├── Domain/Entities.cs        # Entidades y enums
    ├── Data/                     # AgendaDbContext, ConversationStore
    ├── Services/
    │   ├── AvailabilityService   # Cálculo de slots + validación de traslapes
    │   ├── BookingService        # Crear / reagendar / cancelar (transacción + lock)
    │   ├── TimeZones.cs          # UTC <-> hora local del tenant, etiquetas en español
    │   └── AdminNotifier.cs      # Alerta de handoff (stub: loguea)
    ├── Agent/
    │   ├── PromptBuilder         # System prompt dinámico por tenant
    │   ├── ToolDefinitions       # Esquemas de las 6 tools
    │   ├── ToolExecutor          # Ejecuta tools (TenantId/teléfono vienen del contexto)
    │   ├── AgentOrchestrator     # Ciclo de tool calling + envío + persistencia
    │   └── ILlmClient / AnthropicLlmClient
    ├── Whatsapp/
    │   ├── WhatsAppWebhook       # Firma HMAC, idempotencia, bot pausado
    │   └── WhatsAppSender        # Texto y plantillas (HSM)
    └── Workers/
        ├── ConversationProcessorWorker   # Debounce multi-instancia (BD)
        └── ReminderWorker                # Recordatorio 2h antes cada 15 min (24h opcional)
```

## Puesta en marcha (Docker)

```bash
cp .env.example .env          # pon tu LLM_API_KEY (Groq)
docker compose up -d --build  # MySQL 8 (carga db/*.sql en el primer arranque) + API en :8080
scripts/simular_mensaje.sh "Hola, quiero un corte mañana a las 11"
docker compose logs -f api    # con WHATSAPP_MODE=Log las respuestas salen aquí como [WA→teléfono]
```

- El script firma el payload con `WHATSAPP_APP_SECRET` igual que Meta y usa el `phone_number_id` del seed demo.
- Por defecto usa Groq (`LLM_MODE=OpenAI`, `openai/gpt-oss-120b`): pon tu key en `LLM_API_KEY`. Para Claude: `LLM_MODE=Anthropic`, `LLM_MODEL=claude-sonnet-5-5` y `ANTHROPIC_API_KEY`.
- Chat de prueba en tiempo real: http://localhost:8080/dev/chat (solo con `WHATSAPP_MODE=Log`). Muestra las tools que llamó el agente y lo que rechazó la guardia.
- **LLM de respaldo (opcional):** pon `LLM_RESPALDO_API_KEY` en `.env` y, si el LLM principal falla (límite de uso 429, caída, timeout, llamada a una herramienta mal formada), la misma llamada se repite en el respaldo. Por defecto es Cerebras (`https://api.cerebras.ai/v1`, `gpt-oss-120b`, el mismo modelo que en Groq); sirve cualquier API compatible con OpenAI con tools cambiando `LLM_RESPALDO_BASE_URL` y `LLM_RESPALDO_MODEL`. Con respaldo, el principal no espera en un 429: pasa directo al respaldo y lo salta durante 60 s (`Llm:Respaldo:PausaPrincipalSegundos`). En los logs: `LLM principal falló (…); uso el respaldo`.
- Para reinicializar la base (volver a correr los `.sql`): `docker compose down -v`.
- Para hablar con WhatsApp real: `WHATSAPP_MODE=Cloud` y los valores de Meta en `.env`.

Webhook de Meta: `GET/POST https://<tu-host>/webhooks/whatsapp` (usa ngrok o similar en local).
Plantillas a aprobar en Meta: `recordatorio_cita_2h` (y `recordatorio_cita_24h` solo si activas `WhatsApp__EnviarRecordatorio24h=true`), con 4 variables

**Aviso al dueño** (`aviso_transferencia_dueno`, categoría *Utility*, idioma es_MX). Cuando el bot pasa una conversación a una persona, la pausa y le manda esto al WhatsApp del dueño (`Tenants.TelefonoDueno`, solo dígitos con lada). Si el negocio no tiene ese teléfono o el envío falla, la transferencia sigue y el error queda en el log. Texto sugerido para Meta:

```
Hola, un cliente de {{1}} pidió hablar con una persona y el asistente dejó la conversación en pausa.
Cliente: {{2}}
Motivo: {{3}}
Resumen: {{4}}
Contéstale aquí: {{5}}
Cuando termines, escribe aquí SIGUE y su número para que el asistente lo vuelva a atender.
```

**Comandos del dueño.** Lo que se escribe desde `TelefonoDueno` al número del negocio no lo contesta el asistente: son comandos (`Services/OwnerChannel.cs`). No distingue mayúsculas ni acentos y acepta el número con espacios o con lada.

| Comando | Qué hace |
|---|---|
| `PAUSA` | El asistente deja de contestar a todos los clientes. Sus mensajes se le reenvían al dueño. Los recordatorios siguen saliendo. |
| `PAUSA 3312345678` | Deja de contestarle a ese cliente. |
| `SIGUE` | Quita la pausa general. Si no la hay y solo una conversación está en pausa, la reactiva. Si hay varias, las lista. |
| `SIGUE 3312345678` | Vuelve a atender a ese cliente desde su próximo mensaje. |
| `CITAS` (o `AGENDA`) | Citas no canceladas de hoy y mañana, por hora: cliente, servicio y especialista. |
| `RESUMEN` (o `REPORTE`) | El resumen diario a pedido (ver abajo). |
| `ESTADO` | Estado del asistente, conversaciones en pausa y la lista de comandos. |
| `AYUDA` | Ejemplos de lo que se puede pedir y la lista de comandos. |

Un comando es el mensaje completo: la palabra sola o seguida de un número. "Agenda a Pedro mañana" **no** es el comando `AGENDA`.

**Modo dueño (agenda por WhatsApp).** Lo que el dueño escribe y no es un comando lo contesta el asistente con otro prompt (`PromptBuilder.BuildOwnerAsync`) y otras herramientas (`ToolDefinitions.Dueno`). Así puede manejar la agenda cuando alguien llega al local o le llama:

> ¿Qué tengo libre mañana en la tarde para corte? · Agéndale a Pedro a las 4 con Carlos, su cel 3312345678 · Acaba de llegar Juan, quiere corte ahorita, no trae cel · Mueve la de Juan a las 11:15 · Cancela la de Ana del viernes · Bloquea a Miguel hoy de 2 a 4

- Herramientas: `consultar_disponibilidad` (sin el anticipo mínimo de los clientes: puede agendar para ahora mismo), `ver_agenda` (citas y bloqueos de todos, con búsqueda por nombre o celular), `crear_cita`, `mover_cita` (también a otro especialista), `cancelar_cita` (cualquier cita del negocio), `bloquear_horario` y `quitar_bloqueo` (tabla `BloqueosEspecialista`; un bloqueo no cancela las citas que ya caen ahí: las devuelve para que el dueño decida).
- **Confirmación obligatoria en el código:** las herramientas que cambian la agenda solo se ejecutan si el último mensaje del dueño es un "sí" (sí, va, dale, ok, confirmo…) sin números ni correcciones ("sí, pero a las 5", "mejor no"). Si no, devuelven `falta_confirmacion` y el modelo tiene que resumir y preguntar.
- **Comprobantes ✅:** cada cambio que de verdad se ejecutó lo escribe el código como una línea ✅ al inicio de la respuesta; el modelo no puede escribir ✅. Si no se ejecutó nada, la respuesta se corta en la pregunta de confirmación.
- El celular del cliente es opcional (`Clientes.Telefono` acepta NULL): sin celular la cita bloquea el horario pero no hay recordatorio. Un celular de 10 dígitos se guarda como `521` + número (el formato en que WhatsApp identifica a los celulares de México) salvo que ya exista un cliente con esos 10 dígitos.
- Mover o cancelar desde el modo dueño **no** le avisa al cliente: el asistente se lo recuerda al dueño.
- La pausa general (`PAUSA`) calla al asistente con los clientes, no con el dueño. Las citas del dueño se guardan con `Origen = Manual`.

Bases anteriores al 2026-12-08: corre `db/migraciones/2026-12-08_cliente_sin_telefono.sql`.

**Reactivación automática.** Una conversación en pausa (transferida a una persona o pausada con `PAUSA <número>`) vuelve sola al asistente después de `Agent:ReactivarPausaHoras` (24 por defecto; 0 = nunca) sin mensajes ni pausa nueva, y se le avisa al dueño (`Workers/PauseExpiryWorker.cs`). La pausa general (`PAUSA` sin número) no expira. Bases anteriores al 2026-12-07: corre `db/migraciones/2026-12-07_pausado_desde.sql`.

**Resumen diario** (`Workers/DailySummaryWorker.cs`, `Services/DailySummary.cs`). Cada día, a partir de `ResumenDiario:HoraLocal` (8 por defecto, en la zona horaria del negocio, con 4 h de margen si el servidor estuvo caído), el dueño recibe las citas de hoy y lo que hizo el asistente ayer: conversaciones atendidas, citas agendadas, cancelaciones y conversaciones que siguen en pausa. Se manda una vez por día (`Tenants.ResumenDiarioUltimoDia`). Si no hay nada que contar, no se manda. Se apaga por negocio con `Tenants.ResumenDiarioActivo = 0`, o para todos con `ResumenDiario:Activo = false`.

Si el dueño escribió al negocio en las últimas 24 h, el resumen llega completo como texto libre. Si no, se manda la plantilla `resumen_diario_dueno` (*Utility*, es_MX, 4 variables; cuesta como un recordatorio, unos USD 0.26 al mes por negocio), y al responder `CITAS` ya ve el detalle. Texto sugerido para Meta:

```
Buen día. Este es el resumen de {{1}} para hoy, {{2}}: {{3}}.
Ayer {{4}}.
Responde CITAS para ver el detalle de tus citas.
```

Ejemplo de variables: `Barbería El Patrón` · `lunes 7 de diciembre` · `1 cita, la primera a las 11:30 a.m.` · `el asistente atendió 1 conversación y agendó 1 cita; se canceló 1 cita`. Bases anteriores al 2026-12-07: corre `db/migraciones/2026-12-07_resumen_diario.sql`.

Las respuestas y los reenvíos son texto libre: WhatsApp solo los entrega si el dueño escribió al negocio en las últimas 24 h. Si no, se omiten y queda una advertencia en el log. El número del dueño ya no puede usarse como cliente de prueba.

Bases creadas antes del 2026-12-01: corre una vez los dos scripts de `db/migraciones/` (`2026-12-01_telefono_dueno.sql` y `2026-12-01_pausa_general.sql`).
(`{{1}}` nombre, `{{2}}` servicio, `{{3}}` fecha y hora, `{{4}}` negocio) y botones de respuesta rápida *Confirmar* / *Reagendar*.

## Decisiones de diseño

- **Concurrencia:** `crear_cita` y `reagendar_cita` abren una transacción `READ COMMITTED`, bloquean la fila del especialista con `SELECT … FOR UPDATE`, **revalidan** el hueco y luego insertan. Dos clientes al mismo segundo se serializan: el segundo ve el hueco ocupado.
- **Buffer en el traslape:** `Citas` guarda `FechaHoraFinBloqueoUTC` (fin + buffer). Todos los traslapes usan `(Inicio < FinPropuesto) AND (FinBloqueo > InicioPropuesto)`.
- **Aislamiento:** cada consulta filtra por `TenantId` de forma explícita, y la BD lo refuerza con FKs compuestas `(TenantId, Id)`. El LLM nunca recibe ni controla `TenantId` ni el teléfono: salen del webhook.
- **Debounce sin memoria compartida:** el webhook solo guarda el mensaje. Un worker busca conversaciones con mensajes sin procesar cuyo último mensaje tiene más de 4 s, y las reclama con un `UPDATE` atómico (`ProcesandoDesdeUTC`). Funciona con varias instancias.
- **Idempotencia:** `UNIQUE(TenantId, WaMessageId)` absorbe los reintentos de Meta; `crear_cita` devuelve la cita existente si un reintento ya la creó.
- **Fallos del agente:** el lock expira a los 2 min y se reintenta; a los 3 fallos la conversación pasa a humano y se avisa al cliente.
- **Recordatorios:** si una cita se crea con menos de 24 h (o 2 h) de anticipación, esa bandera nace en `true` para no mandar un recordatorio absurdo al instante. Las banderas se reclaman con `UPDATE` atómico.
- **Guardia de respuestas (`ReplyGuard`):** antes de enviar, se rechaza la respuesta si afirma que una cita se creó/movió/canceló sin que la tool correspondiente haya tenido éxito en el turno, si dice que transfiere a una persona sin llamar a `transferir_a_humano`, si cita un folio que no es del cliente o si filtra texto interno (nombres de tools, ids, JSON). Se le pide al modelo una corrección; si vuelve a fallar, la conversación pasa a humano. Las detecciones de afirmaciones son por regex en español: atrapan los casos comunes, no todos.
- **Alcance:** el prompt prohíbe responder temas ajenos al negocio (cultura general, tareas, política…) y distingue las preguntas del negocio sin dato (estacionamiento, facturación…), que se derivan a un asesor sin afirmar ni negar.
- **Caché de prompt:** lo que cambia (fecha y hora) va al final del system prompt. Con Claude se marca lo fijo con `cache_control`; los logs muestran tokens leídos/escritos del caché.
- **Reintentos del LLM:** 429/503/529 se reintentan respetando `Retry-After` (máx. 30 s); si el turno falla, el worker reintenta a los 15 s, 30 s… y al tercer fallo pasa a humano.
- **Mensajes no textuales:** audios, imágenes, etc. entran como un texto marcador y el LLM responde que por ahora solo lee texto.

## Cambios respecto al documento original (revisa si estás de acuerdo)

1. `Citas.FechaHoraFinBloqueoUTC` y `Citas.Folio` (columnas nuevas).
2. Tabla `BloqueosEspecialista`: el documento menciona "bloqueos" por especialista pero no la definía.
3. `Tenants` añade `NombreAgente`, `Direccion`, `LinkMaps`, `MetodosPago`, `PasoSlotMinutos`, `MinAnticipoMinutos`, `MaxDiasAgenda` y `WhatsappAccessToken`.
4. `Conversaciones` añade `ProcesandoDesdeUTC`, `IntentosProceso` y `MotivoPausa`; `Mensajes` añade `WaMessageId` y `Procesado`.
5. El estado `PendienteRecordatorio` está en el esquema, pero **no lo uso**: su significado era ambiguo y el worker solo busca `Confirmada`. Dime qué querías que representara.

## Pendiente / limitaciones conocidas

- **Probado con Groq (gpt-oss-120b):** reservas, choque de horarios, reagendar, cancelar, aislamiento entre clientes, handoff y preguntas fuera de tema. Falta probar con Claude (API key) y el caché de prompt de Anthropic.
- El plan gratuito de Groq limita a ~8,000 tokens/min (≈4 llamadas al LLM por minuto): con tráfico real hace falta un plan de pago.
- Sincronización con Google Calendar (`GoogleCalendarId` existe, pero no hay integración).
- Panel de administración, endpoint para **reanudar el bot** tras un handoff y envío de mensajes humanos desde el panel. Al pausar desde el panel, marca como procesados los mensajes pendientes.
- Las políticas de cancelación (p. ej. "3 horas antes") solo se le dan al LLM como texto; el servidor no las impone.
- El historial que ve el LLM solo incluye el texto visible, no los resultados de tools de turnos anteriores.
- Cifrado en reposo de `WhatsappAccessToken`, rate limiting por teléfono y pruebas automatizadas.
- Si mañana hay un cambio de horario de verano en la zona del tenant, `TimeZones.ToUtc` desplaza una hora los horarios que caen en el hueco; conviene probarlo.
