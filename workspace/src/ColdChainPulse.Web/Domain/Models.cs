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
    public int MaxCapacityVials { get; set; }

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

    public DateTime ExpiryDateUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }

    public List<TemperatureReading> Readings { get; set; } = new();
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
    public bool IsAcknowledged { get; set; }

    [MaxLength(64)]
    public string? AcknowledgedBy { get; set; }

    public DateTime? AcknowledgedAtUtc { get; set; }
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
