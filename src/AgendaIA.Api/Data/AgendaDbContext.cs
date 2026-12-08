using AgendaIA.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace AgendaIA.Data;

public class AgendaDbContext(DbContextOptions<AgendaDbContext> options) : DbContext(options)
{
    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<Especialista> Especialistas => Set<Especialista>();
    public DbSet<HorarioLaboral> HorariosLaborales => Set<HorarioLaboral>();
    public DbSet<BloqueoEspecialista> Bloqueos => Set<BloqueoEspecialista>();
    public DbSet<Servicio> Servicios => Set<Servicio>();
    public DbSet<EspecialistaServicio> EspecialistaServicios => Set<EspecialistaServicio>();
    public DbSet<Cliente> Clientes => Set<Cliente>();
    public DbSet<Cita> Citas => Set<Cita>();
    public DbSet<Conversacion> Conversaciones => Set<Conversacion>();
    public DbSet<Mensaje> Mensajes => Set<Mensaje>();

    protected override void ConfigureConventions(ModelConfigurationBuilder cb)
    {
        // Todo DateTime se lee/escribe como UTC.
        cb.Properties<DateTime>().HaveConversion<UtcConverter>();
        cb.Properties<DateTime?>().HaveConversion<UtcNullableConverter>();
        // El conector oficial de MySQL (MySql.EntityFrameworkCore) devuelve TIME como TimeSpan: se convierte a TimeOnly.
        cb.Properties<TimeOnly>().HaveConversion<TimeOnlyConverter>();
        cb.Properties<DateOnly>().HaveConversion<DateOnlyConverter>();
        cb.Properties<DateOnly?>().HaveConversion<DateOnlyNullableConverter>();
        // Enums como texto (columnas ENUM de MySQL).
        cb.Properties<EstadoCita>().HaveConversion<string>();
        cb.Properties<OrigenCita>().HaveConversion<string>();
        cb.Properties<EstadoBot>().HaveConversion<string>();
        cb.Properties<DireccionMensaje>().HaveConversion<string>();
    }

    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<Tenant>().ToTable("Tenants");
        mb.Entity<Especialista>().ToTable("Especialistas");
        mb.Entity<HorarioLaboral>().ToTable("HorariosLaborales");
        mb.Entity<BloqueoEspecialista>().ToTable("BloqueosEspecialista");
        mb.Entity<Servicio>().ToTable("Servicios");
        mb.Entity<EspecialistaServicio>().ToTable("EspecialistaServicios")
            .HasKey(x => new { x.EspecialistaId, x.ServicioId });
        mb.Entity<Cliente>().ToTable("Clientes");
        mb.Entity<Cita>().ToTable("Citas");
        mb.Entity<Conversacion>().ToTable("Conversaciones");
        mb.Entity<Mensaje>().ToTable("Mensajes");
    }

    private sealed class TimeOnlyConverter() : ValueConverter<TimeOnly, TimeSpan>(
        v => v.ToTimeSpan(),
        v => TimeOnly.FromTimeSpan(v));

    private sealed class DateOnlyConverter() : ValueConverter<DateOnly, DateTime>(
        v => v.ToDateTime(TimeOnly.MinValue),
        v => DateOnly.FromDateTime(v));

    private sealed class DateOnlyNullableConverter() : ValueConverter<DateOnly?, DateTime?>(
        v => v.HasValue ? v.Value.ToDateTime(TimeOnly.MinValue) : null,
        v => v.HasValue ? DateOnly.FromDateTime(v.Value) : null);

    private sealed class UtcConverter() : ValueConverter<DateTime, DateTime>(
        v => v.Kind == DateTimeKind.Local ? v.ToUniversalTime() : v,
        v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

    private sealed class UtcNullableConverter() : ValueConverter<DateTime?, DateTime?>(
        v => v.HasValue && v.Value.Kind == DateTimeKind.Local ? v.Value.ToUniversalTime() : v,
        v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
}
