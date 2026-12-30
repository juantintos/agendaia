-- Para bases creadas antes del 2026-12-08 (001_schema.sql ya lo trae). Córrelo a mano una vez.
-- El dueño puede agendar a un cliente sin celular (llegó al local). El índice único (TenantId, Telefono) admite varios NULL.
ALTER TABLE Clientes MODIFY Telefono VARCHAR(20) NULL;
