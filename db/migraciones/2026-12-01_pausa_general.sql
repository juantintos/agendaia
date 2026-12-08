-- Para bases creadas antes del 2026-12-01 (001_schema.sql ya la trae). Córrelo a mano una vez.
ALTER TABLE Tenants ADD COLUMN BotPausadoDesdeUTC DATETIME(6) NULL AFTER TelefonoDueno;
