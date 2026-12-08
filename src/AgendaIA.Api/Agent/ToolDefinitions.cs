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
}
