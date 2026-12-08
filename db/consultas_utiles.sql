-- Consultas útiles para revisar AgendaIA. En VS Code (Database Client): selecciona una y Cmd+Enter.
-- Las fechas se guardan en UTC; CONVERT_TZ las pasa a hora de Ciudad de México / Guadalajara (UTC-6).
USE agendaia;

-- Citas próximas (hora local)
SELECT c.Id, c.Folio, cl.NombreCompleto AS cliente, cl.Telefono, s.Nombre AS servicio, e.Nombre AS especialista,
       CONVERT_TZ(c.FechaHoraInicioUTC, '+00:00', '-06:00') AS inicio_local, c.Estado, c.Origen
FROM Citas c
JOIN Clientes cl ON cl.Id = c.ClienteId
JOIN Servicios s ON s.Id = c.ServicioId
JOIN Especialistas e ON e.Id = c.EspecialistaId
WHERE c.FechaHoraInicioUTC >= UTC_TIMESTAMP()
ORDER BY c.FechaHoraInicioUTC;

-- Conversaciones (las pausadas son las que pasaron a humano)
SELECT Id, ClienteTelefono, EstadoBot, MotivoPausa, IntentosProceso, CreadoUTC
FROM Conversaciones ORDER BY Id DESC;

-- Mensajes de un teléfono (cambia el número)
SELECT m.Id, m.Direccion, m.Procesado, CONVERT_TZ(m.CreadoUTC, '+00:00', '-06:00') AS hora_local, m.Contenido
FROM Mensajes m JOIN Conversaciones c ON c.Id = m.ConversacionId
WHERE c.ClienteTelefono = '5213300000001'
ORDER BY m.Id;

-- Reanudar el bot en una conversación pasada a humano (cambia el número)
-- UPDATE Conversaciones SET EstadoBot = 'Activo', MotivoPausa = NULL, IntentosProceso = 0 WHERE ClienteTelefono = '5213300000001';
