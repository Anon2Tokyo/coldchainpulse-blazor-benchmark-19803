using System.ComponentModel.DataAnnotations;

namespace ColdChainPulse.Web.Domain;

public sealed class StorageZone
{
    public int Id { get; set; }

    [MaxLength(32)]
    public string Code { get; set; } = string.Empty;

    [MaxLength(120)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(40)]
    public string TierLabel { get; set; } = "Standard";

    public double NormalMinC { get; set; }
    public double NormalMaxC { get; set; }
    public double WarningOffsetC { get; set; } = 2.0;
    public double CriticalOffsetC { get; set; } = 5.0;
    public int MaxCapacityVials { get; set; }

    public DateTime? SilenceStartUtc { get; set; }
    public DateTime? SilenceEndUtc { get; set; }

    [MaxLength(240)]
    public string? SilenceReason { get; set; }

    public List<SensorDevice> Sensors { get; set; } = new();
    public List<VaccineBatch> Batches { get; set; } = new();
}

public sealed class SensorDevice
{
    public int Id { get; set; }

    [MaxLength(32)]
    public string SensorCode { get; set; } = string.Empty;

    [MaxLength(80)]
    public string Model { get; set; } = string.Empty;

    public int ZoneId { get; set; }
    public StorageZone? Zone { get; set; }

    [MaxLength(24)]
    public string Status { get; set; } = "Online";

    public DateTime LastCalibratedUtc { get; set; }

    public List<SensorCalibration> Calibrations { get; set; } = new();
}

public sealed class SensorCalibration
{
    public int Id { get; set; }
    public int SensorId { get; set; }
    public SensorDevice? Sensor { get; set; }

    public double OffsetC { get; set; }

    [MaxLength(64)]
    public string Technician { get; set; } = string.Empty;

    [MaxLength(240)]
    public string Notes { get; set; } = string.Empty;

    public DateTime CalibratedAtUtc { get; set; }
}

public sealed class VaccineBatch
{
    public int Id { get; set; }

    [MaxLength(48)]
    public string BatchCode { get; set; } = string.Empty;

    [MaxLength(120)]
    public string VaccineName { get; set; } = string.Empty;

    [MaxLength(120)]
    public string Manufacturer { get; set; } = string.Empty;

    public int ZoneId { get; set; }
    public StorageZone? Zone { get; set; }

    public int VialCount { get; set; }

    [MaxLength(32)]
    public string Status { get; set; } = "Active";

    [ConcurrencyCheck]
    public int RowVersion { get; set; } = 1;

    [MaxLength(64)]
    public string? FreezeRequestedBy { get; set; }

    [MaxLength(240)]
    public string? FreezeReason { get; set; }

    public DateTime? FreezeRequestedAtUtc { get; set; }

    [MaxLength(64)]
    public string? FreezeApprovedBy { get; set; }

    public DateTime? FreezeApprovedAtUtc { get; set; }

    [MaxLength(64)]
    public string? UnfreezeRequestedBy { get; set; }

    [MaxLength(240)]
    public string? UnfreezeReason { get; set; }

    public DateTime? UnfreezeRequestedAtUtc { get; set; }

    [MaxLength(64)]
    public string? UnfreezeApprovedBy { get; set; }

    public DateTime? UnfreezeApprovedAtUtc { get; set; }

    public DateTime ExpiryDateUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }

    public List<TemperatureReading> Readings { get; set; } = new();
    public List<BatchTransferRecord> Transfers { get; set; } = new();
}

public sealed class TemperatureReading
{
    public int Id { get; set; }
    public int BatchId { get; set; }
    public VaccineBatch? Batch { get; set; }

    public int SensorId { get; set; }
    public SensorDevice? Sensor { get; set; }

    public double TemperatureC { get; set; }
    public double HumidityPct { get; set; }

    [MaxLength(64)]
    public string Inspector { get; set; } = string.Empty;

    [MaxLength(300)]
    public string Notes { get; set; } = string.Empty;

    public DateTime RecordedAtUtc { get; set; }

    public bool IsOutOfRange { get; set; }

    [MaxLength(24)]
    public string Severity { get; set; } = "Normal";

    public bool RecordedWhileFrozen { get; set; }
    public bool IsAcknowledged { get; set; }

    [MaxLength(64)]
    public string? AcknowledgedBy { get; set; }

    public DateTime? AcknowledgedAtUtc { get; set; }
}

public sealed class AlertRecord
{
    public int Id { get; set; }
    public int BatchId { get; set; }
    public VaccineBatch? Batch { get; set; }

    public int ZoneId { get; set; }
    public StorageZone? Zone { get; set; }

    public int ReadingId { get; set; }
    public TemperatureReading? Reading { get; set; }

    [MaxLength(24)]
    public string Severity { get; set; } = "Warning";

    public double TemperatureC { get; set; }
    public bool EscalatedFromConsecutiveWarning { get; set; }
    public bool SuppressedBySilence { get; set; }
    public bool SilenceBypassed { get; set; }
    public bool IsActive { get; set; } = true;

    [MaxLength(300)]
    public string Message { get; set; } = string.Empty;

    public DateTime TriggeredAtUtc { get; set; }
}

public sealed class BatchTransferRecord
{
    public int Id { get; set; }
    public int BatchId { get; set; }
    public VaccineBatch? Batch { get; set; }

    public int FromZoneId { get; set; }

    [MaxLength(32)]
    public string FromZoneCode { get; set; } = string.Empty;

    public int ToZoneId { get; set; }

    [MaxLength(32)]
    public string ToZoneCode { get; set; } = string.Empty;

    public int VialCount { get; set; }

    [MaxLength(64)]
    public string OperatorId { get; set; } = string.Empty;

    [MaxLength(240)]
    public string Reason { get; set; } = string.Empty;

    public int ResultingRowVersion { get; set; }
    public DateTime TransferredAtUtc { get; set; }
}

public sealed class ImportJob
{
    public int Id { get; set; }

    [MaxLength(128)]
    public string IdempotencyKey { get; set; } = string.Empty;

    [MaxLength(64)]
    public string ContentHash { get; set; } = string.Empty;

    [MaxLength(64)]
    public string OperatorId { get; set; } = string.Empty;

    public int TotalRows { get; set; }
    public int ImportedRows { get; set; }
    public int FailedRows { get; set; }
    public int AlertsGenerated { get; set; }
    public int SuppressedAlerts { get; set; }

    public string ErrorsJson { get; set; } = "[]";
    public DateTime CreatedAtUtc { get; set; }
}

public sealed class AuditLog
{
    public int Id { get; set; }

    [MaxLength(64)]
    public string EntityType { get; set; } = string.Empty;

    [MaxLength(64)]
    public string EntityId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string Action { get; set; } = string.Empty;

    [MaxLength(64)]
    public string Actor { get; set; } = string.Empty;

    [MaxLength(500)]
    public string Summary { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; }
}
