using ColdChainPulse.Web.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace ColdChainPulse.Web.Data;

public sealed class ColdChainDbContext : DbContext
{
    public ColdChainDbContext(DbContextOptions<ColdChainDbContext> options) : base(options) { }

    public DbSet<StorageZone> StorageZones => Set<StorageZone>();
    public DbSet<SensorDevice> SensorDevices => Set<SensorDevice>();
    public DbSet<SensorCalibration> SensorCalibrations => Set<SensorCalibration>();
    public DbSet<VaccineBatch> VaccineBatches => Set<VaccineBatch>();
    public DbSet<TemperatureReading> TemperatureReadings => Set<TemperatureReading>();
    public DbSet<AlertRecord> AlertRecords => Set<AlertRecord>();
    public DbSet<BatchTransferRecord> BatchTransferRecords => Set<BatchTransferRecord>();
    public DbSet<ImportJob> ImportJobs => Set<ImportJob>();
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
            e.Property(x => x.RowVersion).IsConcurrencyToken();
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

        modelBuilder.Entity<AlertRecord>(e =>
        {
            e.HasOne(x => x.Batch).WithMany().HasForeignKey(x => x.BatchId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Zone).WithMany().HasForeignKey(x => x.ZoneId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.Reading).WithMany().HasForeignKey(x => x.ReadingId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.ZoneId, x.IsActive, x.Severity });
        });

        modelBuilder.Entity<BatchTransferRecord>(e =>
        {
            e.HasOne(x => x.Batch).WithMany(b => b.Transfers).HasForeignKey(x => x.BatchId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.BatchId, x.TransferredAtUtc });
        });

        modelBuilder.Entity<ImportJob>(e =>
        {
            e.HasIndex(x => x.IdempotencyKey).IsUnique();
        });

        modelBuilder.Entity<AuditLog>(e =>
        {
            e.HasIndex(x => x.CreatedAtUtc);
        });

        var utcConverter = new ValueConverter<DateTime, DateTime>(
            v => v.Kind == DateTimeKind.Utc ? v : (v.Kind == DateTimeKind.Local ? v.ToUniversalTime() : DateTime.SpecifyKind(v, DateTimeKind.Utc)),
            v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        var nullableUtcConverter = new ValueConverter<DateTime?, DateTime?>(
            v => v.HasValue
                ? (v.Value.Kind == DateTimeKind.Utc ? v.Value : (v.Value.Kind == DateTimeKind.Local ? v.Value.ToUniversalTime() : DateTime.SpecifyKind(v.Value, DateTimeKind.Utc)))
                : null,
            v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entityType.GetProperties())
            {
                if (property.ClrType == typeof(DateTime))
                    property.SetValueConverter(utcConverter);
                else if (property.ClrType == typeof(DateTime?))
                    property.SetValueConverter(nullableUtcConverter);
            }
        }
    }
}
