using ColdChainPulse.Web.Domain;
using Microsoft.EntityFrameworkCore;

namespace ColdChainPulse.Web.Data;

public sealed class ColdChainDbContext : DbContext
{
    public ColdChainDbContext(DbContextOptions<ColdChainDbContext> options) : base(options) { }

    public DbSet<StorageZone> StorageZones => Set<StorageZone>();
    public DbSet<SensorDevice> SensorDevices => Set<SensorDevice>();
    public DbSet<SensorCalibration> SensorCalibrations => Set<SensorCalibration>();
    public DbSet<VaccineBatch> VaccineBatches => Set<VaccineBatch>();
    public DbSet<TemperatureReading> TemperatureReadings => Set<TemperatureReading>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<StorageZone>(e =>
        {
            e.HasIndex(x => x.Code).IsUnique();
        });

        modelBuilder.Entity<SensorDevice>(e =>
        {
            e.HasIndex(x => x.SensorCode).IsUnique();
            e.HasOne(x => x.Zone)
                .WithMany(z => z.Sensors)
                .HasForeignKey(x => x.ZoneId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SensorCalibration>(e =>
        {
            e.HasOne(x => x.Sensor)
                .WithMany(s => s.Calibrations)
                .HasForeignKey(x => x.SensorId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<VaccineBatch>(e =>
        {
            e.HasIndex(x => x.BatchCode).IsUnique();
            e.HasOne(x => x.Zone)
                .WithMany(z => z.Batches)
                .HasForeignKey(x => x.ZoneId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TemperatureReading>(e =>
        {
            e.HasOne(x => x.Batch)
                .WithMany(b => b.Readings)
                .HasForeignKey(x => x.BatchId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Sensor)
                .WithMany()
                .HasForeignKey(x => x.SensorId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.BatchId, x.RecordedAtUtc });
        });

        modelBuilder.Entity<AuditLog>(e =>
        {
            e.HasIndex(x => x.CreatedAtUtc);
        });
    }
}
