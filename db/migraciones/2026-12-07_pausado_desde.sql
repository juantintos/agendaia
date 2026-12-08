-- Para bases creadas antes del 2026-12-07 (001_schema.sql ya la trae). Córrelo a mano una vez.
ALTER TABLE Conversaciones ADD COLUMN PausadoDesdeUTC DATETIME(6) NULL AFTER MotivoPausa;
