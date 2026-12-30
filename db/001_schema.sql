-- =====================================================================
-- AgendaIA - Esquema MySQL 8.0+ (InnoDB, utf8mb4)
-- Todas las fechas/horas de eventos se guardan en UTC (DATETIME(6)).
-- HorariosLaborales.HoraInicio/HoraFin son HORA LOCAL del tenant.
-- Aislamiento multi-tenant: TODA tabla hija lleva TenantId y las llaves
-- foráneas son COMPUESTAS (TenantId, Id), de modo que la BD rechaza
-- que, por ejemplo, una cita de un tenant apunte a un servicio de otro.
-- =====================================================================
CREATE DATABASE IF NOT EXISTS agendaia CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;
USE agendaia;
SET NAMES utf8mb4;

CREATE TABLE Tenants (
  Id                      BIGINT        NOT NULL AUTO_INCREMENT,
  Nombre                  VARCHAR(150)  NOT NULL,
  Giro                    VARCHAR(80)   NOT NULL,
  NombreAgente            VARCHAR(60)   NOT NULL DEFAULT 'Asistente',
  ZonaHoraria             VARCHAR(64)   NOT NULL DEFAULT 'America/Mexico_City',  -- ID IANA
  WhatsappPhoneNumberId   VARCHAR(40)   NOT NULL,
  WhatsappAccessToken     VARCHAR(512)  NULL,           -- guardar CIFRADO; NULL = usar el token global
  TonoComunicacion        VARCHAR(120)  NOT NULL DEFAULT 'cercano y profesional',
  PoliticasTexto          TEXT          NULL,
  HorarioAtencionHumana   VARCHAR(255)  NULL,
  Direccion               VARCHAR(255)  NULL,
  LinkMaps                VARCHAR(500)  NULL,
  MetodosPago             VARCHAR(255)  NULL,
  TelefonoDueno           VARCHAR(20)   NULL,           -- WhatsApp del dueño: avisos y comandos PAUSA/SIGUE
  BotPausadoDesdeUTC      DATETIME(6)   NULL,           -- pausa general (comando PAUSA); NULL = activo
  ResumenDiarioActivo     TINYINT(1)    NOT NULL DEFAULT 1,  -- resumen diario al dueño por WhatsApp
  ResumenDiarioUltimoDia  DATE          NULL,           -- día local del último resumen enviado
  PasoSlotMinutos         INT           NOT NULL DEFAULT 15,   -- granularidad de los horarios ofrecidos
  MinAnticipoMinutos      INT           NOT NULL DEFAULT 60,   -- no agendar con menos de X min de anticipación
  MaxDiasAgenda           INT           NOT NULL DEFAULT 60,   -- horizonte máximo de agenda
  Activo                  TINYINT(1)    NOT NULL DEFAULT 1,
  CreadoUTC               DATETIME(6)   NOT NULL DEFAULT (UTC_TIMESTAMP(6)),
  PRIMARY KEY (Id),
  UNIQUE KEY UX_Tenants_WaPhone (WhatsappPhoneNumberId)
) ENGINE=InnoDB;

CREATE TABLE Especialistas (
  Id                BIGINT        NOT NULL AUTO_INCREMENT,
  TenantId          BIGINT        NOT NULL,
  Nombre            VARCHAR(120)  NOT NULL,
  Especialidad      VARCHAR(120)  NULL,
  GoogleCalendarId  VARCHAR(255)  NULL,
  Activo            TINYINT(1)    NOT NULL DEFAULT 1,
  PRIMARY KEY (Id),
  UNIQUE KEY UX_Especialistas_Tenant_Id (TenantId, Id),
  CONSTRAINT FK_Especialistas_Tenant FOREIGN KEY (TenantId) REFERENCES Tenants (Id)
) ENGINE=InnoDB;

CREATE TABLE HorariosLaborales (
  Id              BIGINT      NOT NULL AUTO_INCREMENT,
  TenantId        BIGINT      NOT NULL,
  EspecialistaId  BIGINT      NOT NULL,
  DiaSemana       TINYINT     NOT NULL,        -- 0 = domingo ... 6 = sábado
  HoraInicio      TIME        NOT NULL,
  HoraFin         TIME        NOT NULL,
  PRIMARY KEY (Id),
  KEY IX_Horarios_Esp_Dia (EspecialistaId, DiaSemana),
  CONSTRAINT CK_Horarios_Dia  CHECK (DiaSemana BETWEEN 0 AND 6),
  CONSTRAINT CK_Horarios_Hora CHECK (HoraFin > HoraInicio),
  CONSTRAINT FK_Horarios_Esp FOREIGN KEY (TenantId, EspecialistaId) REFERENCES Especialistas (TenantId, Id)
) ENGINE=InnoDB;

-- Vacaciones, comidas, permisos, etc. (el especialista no está disponible).
CREATE TABLE BloqueosEspecialista (
  Id              BIGINT        NOT NULL AUTO_INCREMENT,
  TenantId        BIGINT        NOT NULL,
  EspecialistaId  BIGINT        NOT NULL,
  InicioUTC       DATETIME(6)   NOT NULL,
  FinUTC          DATETIME(6)   NOT NULL,
  Motivo          VARCHAR(200)  NULL,
  PRIMARY KEY (Id),
  KEY IX_Bloqueos_Esp_Rango (EspecialistaId, InicioUTC, FinUTC),
  CONSTRAINT CK_Bloqueos_Rango CHECK (FinUTC > InicioUTC),
  CONSTRAINT FK_Bloqueos_Esp FOREIGN KEY (TenantId, EspecialistaId) REFERENCES Especialistas (TenantId, Id)
) ENGINE=InnoDB;

CREATE TABLE Servicios (
  Id                BIGINT         NOT NULL AUTO_INCREMENT,
  TenantId          BIGINT         NOT NULL,
  Nombre            VARCHAR(150)   NOT NULL,
  Descripcion       VARCHAR(500)   NULL,
  Precio            DECIMAL(10,2)  NOT NULL,
  Moneda            CHAR(3)        NOT NULL DEFAULT 'MXN',
  DuracionMinutos   INT            NOT NULL,
  BufferMinutos     INT            NOT NULL DEFAULT 0,
  RequiereAnticipo  TINYINT(1)     NOT NULL DEFAULT 0,
  Activo            TINYINT(1)     NOT NULL DEFAULT 1,
  PRIMARY KEY (Id),
  UNIQUE KEY UX_Servicios_Tenant_Id (TenantId, Id),
  UNIQUE KEY UX_Servicios_Tenant_Nombre (TenantId, Nombre),
  CONSTRAINT CK_Servicios_Dur CHECK (DuracionMinutos > 0 AND BufferMinutos >= 0),
  CONSTRAINT FK_Servicios_Tenant FOREIGN KEY (TenantId) REFERENCES Tenants (Id)
) ENGINE=InnoDB;

CREATE TABLE EspecialistaServicios (
  TenantId        BIGINT NOT NULL,
  EspecialistaId  BIGINT NOT NULL,
  ServicioId      BIGINT NOT NULL,
  PRIMARY KEY (EspecialistaId, ServicioId),
  KEY IX_EspServ_Tenant_Servicio (TenantId, ServicioId),
  CONSTRAINT FK_EspServ_Esp FOREIGN KEY (TenantId, EspecialistaId) REFERENCES Especialistas (TenantId, Id),
  CONSTRAINT FK_EspServ_Serv FOREIGN KEY (TenantId, ServicioId) REFERENCES Servicios (TenantId, Id)
) ENGINE=InnoDB;

CREATE TABLE Clientes (
  Id              BIGINT        NOT NULL AUTO_INCREMENT,
  TenantId        BIGINT        NOT NULL,
  Telefono        VARCHAR(20)   NULL,            -- formato E.164 sin '+', tal como lo envía WhatsApp; NULL = agendado por el dueño sin celular
  NombreCompleto  VARCHAR(150)  NULL,
  Notas           TEXT          NULL,
  CreadoUTC       DATETIME(6)   NOT NULL DEFAULT (UTC_TIMESTAMP(6)),
  PRIMARY KEY (Id),
  UNIQUE KEY UX_Clientes_Tenant_Id (TenantId, Id),
  UNIQUE KEY UX_Clientes_Tenant_Tel (TenantId, Telefono),
  CONSTRAINT FK_Clientes_Tenant FOREIGN KEY (TenantId) REFERENCES Tenants (Id)
) ENGINE=InnoDB;

CREATE TABLE Citas (
  Id                      BIGINT       NOT NULL AUTO_INCREMENT,
  TenantId                BIGINT       NOT NULL,
  ClienteId               BIGINT       NOT NULL,
  EspecialistaId          BIGINT       NOT NULL,
  ServicioId              BIGINT       NOT NULL,
  Folio                   CHAR(8)      NOT NULL,
  FechaHoraInicioUTC      DATETIME(6)  NOT NULL,
  FechaHoraFinUTC         DATETIME(6)  NOT NULL,   -- fin real del servicio
  FechaHoraFinBloqueoUTC  DATETIME(6)  NOT NULL,   -- fin + buffer: lo que ocupa la agenda (usar en traslapes)
  Estado                  ENUM('Confirmada','PendienteRecordatorio','Cancelada','Completada') NOT NULL DEFAULT 'Confirmada',
  Recordatorio24hEnviado  TINYINT(1)   NOT NULL DEFAULT 0,
  Recordatorio2hEnviado   TINYINT(1)   NOT NULL DEFAULT 0,
  Origen                  ENUM('BotIA','Manual') NOT NULL DEFAULT 'BotIA',
  Notas                   VARCHAR(500) NULL,
  MotivoCancelacion       VARCHAR(300) NULL,
  CreadaUTC               DATETIME(6)  NOT NULL DEFAULT (UTC_TIMESTAMP(6)),
  ActualizadaUTC          DATETIME(6)  NOT NULL DEFAULT (UTC_TIMESTAMP(6)),
  PRIMARY KEY (Id),
  UNIQUE KEY UX_Citas_Tenant_Folio (TenantId, Folio),
  KEY IX_Citas_Agenda (TenantId, EspecialistaId, FechaHoraInicioUTC, FechaHoraFinBloqueoUTC),
  KEY IX_Citas_Cliente (TenantId, ClienteId, FechaHoraInicioUTC),
  KEY IX_Citas_Recordatorios (Estado, FechaHoraInicioUTC),
  CONSTRAINT CK_Citas_Rango CHECK (FechaHoraFinUTC > FechaHoraInicioUTC AND FechaHoraFinBloqueoUTC >= FechaHoraFinUTC),
  CONSTRAINT FK_Citas_Cliente FOREIGN KEY (TenantId, ClienteId)       REFERENCES Clientes (TenantId, Id),
  CONSTRAINT FK_Citas_Esp     FOREIGN KEY (TenantId, EspecialistaId)  REFERENCES Especialistas (TenantId, Id),
  CONSTRAINT FK_Citas_Serv    FOREIGN KEY (TenantId, ServicioId)      REFERENCES Servicios (TenantId, Id)
) ENGINE=InnoDB;

CREATE TABLE Conversaciones (
  Id                  BIGINT        NOT NULL AUTO_INCREMENT,
  TenantId            BIGINT        NOT NULL,
  ClienteTelefono     VARCHAR(20)   NOT NULL,
  EstadoBot           ENUM('Activo','PausadoPorHumano') NOT NULL DEFAULT 'Activo',
  MotivoPausa         VARCHAR(250)  NULL,
  PausadoDesdeUTC     DATETIME(6)   NULL,           -- inicio de la pausa (reactivación automática tras N horas sin mensajes)
  ProcesandoDesdeUTC  DATETIME(6)   NULL,           -- lock distribuido del worker (expira a los 2 min)
  IntentosProceso     INT           NOT NULL DEFAULT 0,
  CreadoUTC           DATETIME(6)   NOT NULL DEFAULT (UTC_TIMESTAMP(6)),
  PRIMARY KEY (Id),
  UNIQUE KEY UX_Conv_Tenant_Id (TenantId, Id),
  UNIQUE KEY UX_Conv_Tenant_Tel (TenantId, ClienteTelefono),
  CONSTRAINT FK_Conv_Tenant FOREIGN KEY (TenantId) REFERENCES Tenants (Id)
) ENGINE=InnoDB;

CREATE TABLE Mensajes (
  Id              BIGINT       NOT NULL AUTO_INCREMENT,
  TenantId        BIGINT       NOT NULL,
  ConversacionId  BIGINT       NOT NULL,
  Direccion       ENUM('Entrante','Saliente') NOT NULL,
  Contenido       TEXT         NOT NULL,
  WaMessageId     VARCHAR(120) NULL,                -- idempotencia ante reintentos del webhook de Meta
  Procesado       TINYINT(1)   NOT NULL DEFAULT 0,  -- solo relevante para Entrante
  CreadoUTC       DATETIME(6)  NOT NULL DEFAULT (UTC_TIMESTAMP(6)),
  PRIMARY KEY (Id),
  UNIQUE KEY UX_Mensajes_Tenant_WaId (TenantId, WaMessageId),   -- permite varios NULL (mensajes salientes)
  KEY IX_Mensajes_Conv (ConversacionId, Id),
  KEY IX_Mensajes_Pendientes (Procesado, Direccion, ConversacionId, CreadoUTC),
  CONSTRAINT FK_Mensajes_Conv FOREIGN KEY (TenantId, ConversacionId) REFERENCES Conversaciones (TenantId, Id)
) ENGINE=InnoDB;
