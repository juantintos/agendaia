-- Para bases creadas antes del 2026-12-01 (001_schema.sql ya trae la columna en instalaciones nuevas).
-- Las subcarpetas de db/ no se ejecutan en el arranque de MySQL: córrelo a mano una vez.
ALTER TABLE Tenants ADD COLUMN TelefonoDueno VARCHAR(20) NULL AFTER MetodosPago;
