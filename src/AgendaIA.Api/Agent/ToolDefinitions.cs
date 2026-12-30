namespace AgendaIA.Agent;

public static class ToolDefinitions
{
    private static object Str(string d) => new { type = "string", description = d };
    private static object Int(string d) => new { type = "integer", description = d };
    // Opcionales: aceptan null porque los modelos a veces mandan el campo vacío, y Groq valida el schema estrictamente.
    private static object OptStr(string d) => new { type = new[] { "string", "null" }, description = d };
    private static object OptInt(string d) => new { type = new[] { "integer", "null" }, description = d };

    public static readonly object[] All =
    [
        new
        {
            name = "consultar_disponibilidad",
            description = "Devuelve horarios libres reales para un servicio entre dos fechas locales. Úsala siempre antes de ofrecer horarios. Si el cliente pide un día concreto (\"el viernes\"), consulta solo ese día (fecha_inicio = fecha_fin). Si mencionó una hora, pásala en hora_preferida. Nunca digas que un día no tiene horarios si aparece en dias_con_disponibilidad.",
            input_schema = new
            {
                type = "object",
                properties = new
                {
                    fecha_inicio = Str("Primer día a consultar, formato YYYY-MM-DD (hora local del negocio)."),
                    fecha_fin = Str("Último día a consultar, YYYY-MM-DD. Máximo 14 días de rango."),
                    servicio_id = Int("Id interno del servicio."),
                    especialista_id = OptInt("Opcional. Solo si el cliente pidió un especialista concreto."),
                    hora_preferida = OptStr("Opcional. Hora local HH:mm que pidió el cliente (\"a las 12:30\" => 12:30, \"como a las 5 de la tarde\" => 17:00). Si la das, se devuelven los horarios más cercanos y 'hora_preferida_libre_en' lista los días en que esa hora exacta está libre.")
                },
                required = new[] { "fecha_inicio", "fecha_fin", "servicio_id" }
            }
        },
        new
        {
            name = "crear_cita",
            description = "Crea la cita. Solo después de que el cliente aceptó el horario y dio su nombre completo.",
            input_schema = new
            {
                type = "object",
                properties = new
                {
                    cliente_nombre = Str("Nombre completo del cliente."),
                    servicio_id = Int("Id interno del servicio."),
                    fecha_hora_inicio = Str("Hora local YYYY-MM-DDTHH:mm, tal cual 'inicio_local' devuelto por consultar_disponibilidad."),
                    especialista_id = OptInt("Opcional. Id del especialista de la opción elegida."),
                    notas = OptStr("Opcional. Notas relevantes del cliente.")
                },
                required = new[] { "cliente_nombre", "servicio_id", "fecha_hora_inicio" }
            }
        },
        new
        {
            name = "obtener_citas_cliente",
            description = "Lista las citas futuras confirmadas del teléfono de esta conversación.",
            input_schema = new { type = "object", properties = new { } }
        },
        new
        {
            name = "reagendar_cita",
            description = "Mueve una cita existente a un nuevo horario libre. Solo tras confirmación explícita del cliente.",
            input_schema = new
            {
                type = "object",
                properties = new
                {
                    cita_id = Int("Id de la cita (de obtener_citas_cliente)."),
                    nueva_fecha_hora_inicio = Str("Nueva hora local YYYY-MM-DDTHH:mm (de consultar_disponibilidad).")
                },
                required = new[] { "cita_id", "nueva_fecha_hora_inicio" }
            }
        },
        new
        {
            name = "cancelar_cita",
            description = "Cancela una cita y libera el horario. Solo tras confirmación explícita del cliente.",
            input_schema = new
            {
                type = "object",
                properties = new
                {
                    cita_id = Int("Id de la cita (de obtener_citas_cliente)."),
                    motivo = OptStr("Opcional. Motivo dicho por el cliente.")
                },
                required = new[] { "cita_id" }
            }
        },
        new
        {
            name = "transferir_a_humano",
            description = "Pausa el bot y avisa al equipo. Úsala en emergencias, quejas, reembolsos, solicitudes de hablar con una persona o servicios fuera del catálogo.",
            input_schema = new
            {
                type = "object",
                properties = new
                {
                    motivo = Str("Motivo breve de la transferencia."),
                    resumen = Str("Resumen de la conversación y qué necesita el cliente.")
                },
                required = new[] { "motivo", "resumen" }
            }
        }
    ];

    /// <summary>
    /// Herramientas del modo dueño (lo que escribe el dueño desde Tenants.TelefonoDueno y no es un comando).
    /// Un cliente nunca las recibe: ToolExecutor las ejecuta solo con ToolContext.EsDueno.
    /// Las que cambian la agenda exigen que el último mensaje del dueño sea una confirmación ("sí", "va", "confirmo").
    /// </summary>
    public static readonly object[] Dueno =
    [
        new
        {
            name = "consultar_disponibilidad",
            description = "Horarios libres reales para un servicio entre dos fechas locales. Úsala antes de proponer o agendar un horario. Para el dueño incluye horarios desde ahora mismo (sin anticipo mínimo). Si pide un día concreto, consulta solo ese día (fecha_inicio = fecha_fin).",
            input_schema = new
            {
                type = "object",
                properties = new
                {
                    fecha_inicio = Str("Primer día a consultar, YYYY-MM-DD (hora local del negocio)."),
                    fecha_fin = Str("Último día a consultar, YYYY-MM-DD. Máximo 14 días de rango."),
                    servicio_id = Int("Id interno del servicio."),
                    especialista_id = OptInt("Opcional. Solo si el dueño pidió un especialista concreto."),
                    hora_preferida = OptStr("Opcional. Hora local HH:mm que mencionó el dueño.")
                },
                required = new[] { "fecha_inicio", "fecha_fin", "servicio_id" }
            }
        },
        new
        {
            name = "ver_agenda",
            description = "Citas (no canceladas) y bloqueos del negocio entre dos fechas, de todos los especialistas. Sirve para responder qué hay agendado y para encontrar el cita_id o bloqueo_id antes de mover, cancelar o quitar algo. Con 'buscar' filtra por nombre o celular del cliente.",
            input_schema = new
            {
                type = "object",
                properties = new
                {
                    fecha_inicio = Str("Primer día, YYYY-MM-DD (hora local)."),
                    fecha_fin = Str("Último día, YYYY-MM-DD. Máximo 31 días de rango."),
                    buscar = OptStr("Opcional. Parte del nombre o del celular del cliente.")
                },
                required = new[] { "fecha_inicio", "fecha_fin" }
            }
        },
        new
        {
            name = "crear_cita",
            description = "Agenda una cita a nombre de un cliente (por ejemplo, alguien que llegó al local). Solo después de que el dueño confirmó el resumen.",
            input_schema = new
            {
                type = "object",
                properties = new
                {
                    cliente_nombre = Str("Nombre del cliente, como lo dijo el dueño."),
                    cliente_celular = OptStr("Opcional. Celular del cliente, tal como lo dio el dueño. Sin celular la cita se guarda pero no le llega recordatorio."),
                    servicio_id = Int("Id interno del servicio."),
                    fecha_hora_inicio = Str("Hora local YYYY-MM-DDTHH:mm, tal cual 'inicio_local' de consultar_disponibilidad."),
                    especialista_id = OptInt("Opcional. Id del especialista."),
                    notas = OptStr("Opcional.")
                },
                required = new[] { "cliente_nombre", "servicio_id", "fecha_hora_inicio" }
            }
        },
        new
        {
            name = "mover_cita",
            description = "Mueve cualquier cita del negocio a otro horario libre y, si se pide, a otro especialista. Solo después de que el dueño confirmó.",
            input_schema = new
            {
                type = "object",
                properties = new
                {
                    cita_id = Int("Id de la cita (de ver_agenda)."),
                    nueva_fecha_hora_inicio = Str("Nueva hora local YYYY-MM-DDTHH:mm."),
                    especialista_id = OptInt("Opcional. Nuevo especialista; vacío = el mismo.")
                },
                required = new[] { "cita_id", "nueva_fecha_hora_inicio" }
            }
        },
        new
        {
            name = "cancelar_cita",
            description = "Cancela cualquier cita del negocio y libera el horario. Solo después de que el dueño confirmó.",
            input_schema = new
            {
                type = "object",
                properties = new
                {
                    cita_id = Int("Id de la cita (de ver_agenda)."),
                    motivo = OptStr("Opcional.")
                },
                required = new[] { "cita_id" }
            }
        },
        new
        {
            name = "bloquear_horario",
            description = "Aparta un rato de un especialista para que nadie pueda agendar ahí (comida, salida, día libre). No cancela las citas que ya caen en ese rato: las devuelve en citas_en_ese_horario. Solo después de que el dueño confirmó.",
            input_schema = new
            {
                type = "object",
                properties = new
                {
                    especialista_id = Int("Id del especialista."),
                    inicio = Str("Inicio, hora local YYYY-MM-DDTHH:mm. Día completo: T00:00."),
                    fin = Str("Fin, hora local YYYY-MM-DDTHH:mm. Día completo: T23:59."),
                    motivo = OptStr("Opcional.")
                },
                required = new[] { "especialista_id", "inicio", "fin" }
            }
        },
        new
        {
            name = "quitar_bloqueo",
            description = "Quita un bloqueo para que esas horas vuelvan a estar disponibles. Solo después de que el dueño confirmó.",
            input_schema = new
            {
                type = "object",
                properties = new { bloqueo_id = Int("Id del bloqueo (de ver_agenda o bloquear_horario).") },
                required = new[] { "bloqueo_id" }
            }
        }
    ];

    /// <summary>Las herramientas del dueño que cambian la agenda: requieren confirmación explícita.</summary>
    public static readonly string[] MutacionesDueno = ["crear_cita", "mover_cita", "cancelar_cita", "bloquear_horario", "quitar_bloqueo"];
}
