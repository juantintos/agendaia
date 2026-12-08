-- Datos de demo: una barbería con 2 barberos. Reemplaza el phone_number_id por el de tu número de prueba de Meta.
USE agendaia;
SET NAMES utf8mb4;

INSERT INTO Tenants (Id, Nombre, Giro, NombreAgente, ZonaHoraria, WhatsappPhoneNumberId, TonoComunicacion,
                     PoliticasTexto, HorarioAtencionHumana, Direccion, MetodosPago, TelefonoDueno)
VALUES (1, 'Barbería El Patrón', 'barbería', 'Rodrigo', 'America/Mexico_City', 'REEMPLAZAR_PHONE_NUMBER_ID',
        'cercano y profesional',
        'Tolerancia de 10 minutos. Cancela o reagenda con al menos 3 horas de anticipación.',
        'Lunes a sábado de 10:00 a 19:00', 'Av. Chapultepec 123, Guadalajara, Jal.', 'Efectivo y tarjeta',
        '5213300000099');   -- dueño ficticio: REEMPLAZAR por el WhatsApp real del dueño

INSERT INTO Especialistas (Id, TenantId, Nombre, Especialidad) VALUES
  (1, 1, 'Carlos', 'Barbero'), (2, 1, 'Miguel', 'Barbero');

INSERT INTO Servicios (Id, TenantId, Nombre, Descripcion, Precio, DuracionMinutos, BufferMinutos) VALUES
  (1, 1, 'Corte de cabello', 'Incluye lavado', 250, 45, 5),
  (2, 1, 'Corte y barba',    'Corte + perfilado de barba', 380, 60, 5),
  (3, 1, 'Arreglo de barba', NULL, 180, 30, 0);

INSERT INTO EspecialistaServicios (TenantId, EspecialistaId, ServicioId)
SELECT 1, e.Id, s.Id FROM Especialistas e JOIN Servicios s ON s.TenantId = e.TenantId WHERE e.TenantId = 1;

-- Lunes a viernes 10:00-19:00 (descanso 14:00-15:00) y sábado 10:00-15:00
INSERT INTO HorariosLaborales (TenantId, EspecialistaId, DiaSemana, HoraInicio, HoraFin)
SELECT 1, e.Id, d.dow, '10:00', '14:00' FROM Especialistas e
JOIN (SELECT 1 dow UNION SELECT 2 UNION SELECT 3 UNION SELECT 4 UNION SELECT 5) d WHERE e.TenantId = 1;
INSERT INTO HorariosLaborales (TenantId, EspecialistaId, DiaSemana, HoraInicio, HoraFin)
SELECT 1, e.Id, d.dow, '15:00', '19:00' FROM Especialistas e
JOIN (SELECT 1 dow UNION SELECT 2 UNION SELECT 3 UNION SELECT 4 UNION SELECT 5) d WHERE e.TenantId = 1;
INSERT INTO HorariosLaborales (TenantId, EspecialistaId, DiaSemana, HoraInicio, HoraFin)
SELECT 1, e.Id, 6, '10:00', '15:00' FROM Especialistas e WHERE e.TenantId = 1;
