-- Para bases creadas antes del 2026-12-07 (001_schema.sql ya las trae). Córrelo a mano una vez.
ALTER TABLE Tenants
  ADD COLUMN ResumenDiarioActivo    TINYINT(1) NOT NULL DEFAULT 1 AFTER BotPausadoDesdeUTC,
  ADD COLUMN ResumenDiarioUltimoDia DATE       NULL              AFTER ResumenDiarioActivo;
