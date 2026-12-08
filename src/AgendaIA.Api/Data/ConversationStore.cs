using AgendaIA.Domain;
using Microsoft.EntityFrameworkCore;

namespace AgendaIA.Data;

public static class ConversationStore
{
    /// <summary>Obtiene o crea la conversación (TenantId + teléfono). Tolera la carrera de dos webhooks simultáneos.</summary>
    public static async Task<Conversacion> GetOrCreateAsync(
        AgendaDbContext db, long tenantId, string telefono, DateTime nowUtc, CancellationToken ct)
    {
        var c = await db.Conversaciones.FirstOrDefaultAsync(x => x.TenantId == tenantId && x.ClienteTelefono == telefono, ct);
        if (c is not null) return c;

        c = new Conversacion { TenantId = tenantId, ClienteTelefono = telefono, CreadoUTC = nowUtc };
        db.Conversaciones.Add(c);
        try
        {
            await db.SaveChangesAsync(ct);
            return c;
        }
        catch (DbUpdateException)
        {
            db.Entry(c).State = EntityState.Detached;
            return await db.Conversaciones.FirstAsync(x => x.TenantId == tenantId && x.ClienteTelefono == telefono, ct);
        }
    }
}
