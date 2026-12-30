namespace AgendaIA.Domain;

public enum EstadoCita { Confirmada, PendienteRecordatorio, Cancelada, Completada }
public enum OrigenCita { BotIA, Manual }
public enum EstadoBot { Activo, PausadoPorHumano }
public enum DireccionMensaje { Entrante, Saliente }

public class Tenant
{
    public long Id { get; set; }
    public string Nombre { get; set; } = "";
    public string Giro { get; set; } = "";
    public string NombreAgente { get; set; } = "Asistente";
    public string ZonaHoraria { get; set; } = "America/Mexico_City";
    public string WhatsappPhoneNumberId { get; set; } = "";
    public string? WhatsappAccessToken { get; set; }   // cifrar en reposo en producción
    public string TonoComunicacion { get; set; } = "cercano y profesional";
    public string? PoliticasTexto { get; set; }
    public string? HorarioAtencionHumana { get; set; }
    public string? Direccion { get; set; }
    public string? LinkMaps { get; set; }
    public string? MetodosPago { get; set; }
    /// <summary>WhatsApp personal del dueño (solo dígitos con lada, ej. 5213312345678). Recibe los avisos de transferencia.</summary>
    public string? TelefonoDueno { get; set; }
    /// <summary>Pausa general pedida por el dueño (comando PAUSA). Null = el asistente contesta.</summary>
    public DateTime? BotPausadoDesdeUTC { get; set; }
    /// <summary>Si el dueño recibe el resumen diario por WhatsApp.</summary>
    public bool ResumenDiarioActivo { get; set; } = true;
    /// <summary>Día local del último resumen diario enviado (evita mandarlo dos veces).</summary>
    public DateOnly? ResumenDiarioUltimoDia { get; set; }
    public int PasoSlotMinutos { get; set; } = 15;
    public int MinAnticipoMinutos { get; set; } = 60;
    public int MaxDiasAgenda { get; set; } = 60;
    public bool Activo { get; set; } = true;
    public DateTime CreadoUTC { get; set; }
}

public class Especialista
{
    public long Id { get; set; }
    public long TenantId { get; set; }
    public string Nombre { get; set; } = "";
    public string? Especialidad { get; set; }
    public string? GoogleCalendarId { get; set; }
    public bool Activo { get; set; } = true;
}

public class HorarioLaboral
{
    public long Id { get; set; }
    public long TenantId { get; set; }
    public long EspecialistaId { get; set; }
    public int DiaSemana { get; set; }          // 0 = domingo ... 6 = sábado
    public TimeOnly HoraInicio { get; set; }    // hora local del tenant
    public TimeOnly HoraFin { get; set; }
}

public class BloqueoEspecialista
{
    public long Id { get; set; }
    public long TenantId { get; set; }
    public long EspecialistaId { get; set; }
    public DateTime InicioUTC { get; set; }
    public DateTime FinUTC { get; set; }
    public string? Motivo { get; set; }
}

public class Servicio
{
    public long Id { get; set; }
    public long TenantId { get; set; }
    public string Nombre { get; set; } = "";
    public string? Descripcion { get; set; }
    public decimal Precio { get; set; }
    public string Moneda { get; set; } = "MXN";
    public int DuracionMinutos { get; set; }
    public int BufferMinutos { get; set; }
    public bool RequiereAnticipo { get; set; }
    public bool Activo { get; set; } = true;
}

public class EspecialistaServicio
{
    public long TenantId { get; set; }
    public long EspecialistaId { get; set; }
    public long ServicioId { get; set; }
}

public class Cliente
{
    public long Id { get; set; }
    public long TenantId { get; set; }
    /// <summary>Null = cliente que agendó el dueño sin celular (no recibe recordatorios).</summary>
    public string? Telefono { get; set; }
    public string? NombreCompleto { get; set; }
    public string? Notas { get; set; }
    public DateTime CreadoUTC { get; set; }
}

public class Cita
{
    public long Id { get; set; }
    public long TenantId { get; set; }
    public long ClienteId { get; set; }
    public long EspecialistaId { get; set; }
    public long ServicioId { get; set; }
    public string Folio { get; set; } = "";
    public DateTime FechaHoraInicioUTC { get; set; }
    public DateTime FechaHoraFinUTC { get; set; }          // fin real del servicio
    public DateTime FechaHoraFinBloqueoUTC { get; set; }   // fin + buffer: lo que realmente ocupa la agenda
    public EstadoCita Estado { get; set; } = EstadoCita.Confirmada;
    public bool Recordatorio24hEnviado { get; set; }
    public bool Recordatorio2hEnviado { get; set; }
    public OrigenCita Origen { get; set; } = OrigenCita.BotIA;
    public string? Notas { get; set; }
    public string? MotivoCancelacion { get; set; }
    public DateTime CreadaUTC { get; set; }
    public DateTime ActualizadaUTC { get; set; }

    public Cliente Cliente { get; set; } = null!;
    public Servicio Servicio { get; set; } = null!;
    public Especialista Especialista { get; set; } = null!;
}

public class Conversacion
{
    public long Id { get; set; }
    public long TenantId { get; set; }
    public string ClienteTelefono { get; set; } = "";
    public EstadoBot EstadoBot { get; set; } = EstadoBot.Activo;
    public string? MotivoPausa { get; set; }
    /// <summary>Cuándo se pausó (transferencia o comando PAUSA del dueño). Cuenta para la reactivación automática.</summary>
    public DateTime? PausadoDesdeUTC { get; set; }
    public DateTime? ProcesandoDesdeUTC { get; set; }   // "lock" distribuido del worker
    public int IntentosProceso { get; set; }
    public DateTime CreadoUTC { get; set; }
}

public class Mensaje
{
    public long Id { get; set; }
    public long TenantId { get; set; }
    public long ConversacionId { get; set; }
    public DireccionMensaje Direccion { get; set; }
    public string Contenido { get; set; } = "";
    public string? WaMessageId { get; set; }
    public bool Procesado { get; set; }
    public DateTime CreadoUTC { get; set; }
}
