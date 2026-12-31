namespace ColdChainPulse.Web.Domain;

public sealed record ZoneDto(
    int Id,
    string Code,
    string Name,
    string TierLabel,
    double NormalMinC,
    double NormalMaxC,
    int MaxCapacityVials,
    int OccupiedVials,
    int BatchCount,
    int SensorCount
);

public sealed record BatchSummaryDto(
    int Id,
    string BatchCode,
    string VaccineName,
    string Manufacturer,
    int ZoneId,
    string ZoneCode,
    string ZoneName,
    int VialCount,
    string Status,
    DateTime ExpiryDateUtc,
    DateTime CreatedAtUtc,
    double? LatestTemperatureC,
    DateTime? LatestReadingAtUtc
);

public sealed record ReadingDto(
    int Id,
    int BatchId,
    string BatchCode,
    int SensorId,
    string SensorCode,
    double TemperatureC,
    double HumidityPct,
    string Inspector,
    string Notes,
    DateTime RecordedAtUtc,
    bool IsOutOfRange,
    bool IsAcknowledged,
    string? AcknowledgedBy,
    DateTime? AcknowledgedAtUtc
);

public sealed record BatchDetailDto(
    int Id,
    string BatchCode,
    string VaccineName,
    string Manufacturer,
    int ZoneId,
    string ZoneCode,
    string ZoneName,
    int VialCount,
    string Status,
    DateTime ExpiryDateUtc,
    DateTime CreatedAtUtc,
    List<ReadingDto> Readings
);

public sealed record CreateBatchRequest(
    string BatchCode,
    string VaccineName,
    string Manufacturer,
    int ZoneId,
    int VialCount,
    DateTime ExpiryDateUtc,
    string OperatorId
);

public sealed record CreateReadingRequest(
    int SensorId,
    double TemperatureC,
    double HumidityPct,
    string Inspector,
    string? Notes,
    DateTime? RecordedAtUtc
);

public sealed record AckReadingRequest(
    string OperatorId,
    string? Notes
);

public sealed record SensorDto(
    int Id,
    string SensorCode,
    string Model,
    int ZoneId,
    string ZoneCode,
    string Status,
    DateTime LastCalibratedUtc,
    int CalibrationCount
);

public sealed record CreateCalibrationRequest(
    double OffsetC,
    string Technician,
    string? Notes
);

public sealed record DashboardSummaryDto(
    int TotalZones,
    int TotalBatches,
    int ActiveBatches,
    int TotalSensors,
    int TotalReadings,
    int UnacknowledgedOutOfRangeReadings,
    List<ZoneDto> Zones
);

public sealed record PagedResult<T>(
    int Page,
    int PageSize,
    int TotalCount,
    List<T> Items
);

public sealed record BatchQualityReportDto(
    string BatchCode,
    string VaccineName,
    string Manufacturer,
    string ZoneCode,
    string Status,
    int VialCount,
    int TotalReadings,
    int OutOfRangeReadings,
    double? MinTemperatureC,
    double? MaxTemperatureC,
    double? AvgTemperatureC,
    DateTime GeneratedAtUtc
);
