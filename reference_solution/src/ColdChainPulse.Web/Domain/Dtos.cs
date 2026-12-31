namespace ColdChainPulse.Web.Domain;

public sealed record ZoneDto(
    int Id,
    string Code,
    string Name,
    string TierLabel,
    double NormalMinC,
    double NormalMaxC,
    double WarningOffsetC,
    double CriticalOffsetC,
    int MaxCapacityVials,
    int OccupiedVials,
    int BatchCount,
    int SensorCount,
    DateTime? SilenceStartUtc,
    DateTime? SilenceEndUtc,
    string? SilenceReason,
    int ActiveAlertCount,
    int CriticalAlertCount
);

public sealed record UpdateSilenceWindowRequest(
    DateTime? SilenceStartUtc,
    DateTime? SilenceEndUtc,
    string? Reason,
    string? OperatorId = null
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
    int RowVersion,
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
    string Severity,
    bool RecordedWhileFrozen,
    bool IsAcknowledged,
    string? AcknowledgedBy,
    DateTime? AcknowledgedAtUtc
);

public sealed record AlertDto(
    int Id,
    int BatchId,
    string BatchCode,
    int ZoneId,
    string ZoneCode,
    int ReadingId,
    string Severity,
    double TemperatureC,
    bool EscalatedFromConsecutiveWarning,
    bool SuppressedBySilence,
    bool SilenceBypassed,
    bool IsActive,
    string Message,
    DateTime TriggeredAtUtc
);

public sealed record BatchTransferDto(
    int Id,
    int BatchId,
    string BatchCode,
    int FromZoneId,
    string FromZoneCode,
    int ToZoneId,
    string ToZoneCode,
    int VialCount,
    string OperatorId,
    string Reason,
    int ResultingRowVersion,
    DateTime TransferredAtUtc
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
    int RowVersion,
    string? FreezeRequestedBy,
    string? FreezeReason,
    DateTime? FreezeRequestedAtUtc,
    string? FreezeApprovedBy,
    DateTime? FreezeApprovedAtUtc,
    string? UnfreezeRequestedBy,
    string? UnfreezeReason,
    DateTime? UnfreezeRequestedAtUtc,
    string? UnfreezeApprovedBy,
    DateTime? UnfreezeApprovedAtUtc,
    DateTime ExpiryDateUtc,
    DateTime CreatedAtUtc,
    List<ReadingDto> Readings,
    List<BatchTransferDto> Transfers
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

public sealed record FreezeRequestDto(
    string RequestedBy,
    string Reason,
    int ExpectedRowVersion
);

public sealed record FreezeReviewDto(
    string ReviewerId,
    bool Approve,
    string? Notes,
    int ExpectedRowVersion
);

public sealed record TransferBatchRequest(
    int TargetZoneId,
    string OperatorId,
    string Reason,
    int ExpectedRowVersion
);

public sealed record CsvImportRequest(
    string CsvContent,
    string? OperatorId
);

public sealed record CsvRowErrorDto(
    int RowNumber,
    string Error
);

public sealed record CsvImportResultDto(
    int ImportJobId,
    string IdempotencyKey,
    string ContentHash,
    bool IdempotentReplay,
    int TotalRows,
    int ImportedRows,
    int FailedRows,
    int AlertsGenerated,
    int SuppressedAlerts,
    List<CsvRowErrorDto> Errors
);

public sealed record ColdChainEventDto(
    string EventType,
    int? BatchId,
    string? BatchCode,
    int? ZoneId,
    string? ZoneCode,
    int? RowVersion,
    string Severity,
    string Summary,
    DateTime TimestampUtc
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
    int FrozenBatches,
    int PendingFreezeBatches,
    int TotalSensors,
    int TotalReadings,
    int UnacknowledgedOutOfRangeReadings,
    int ActiveAlerts,
    int CriticalAlerts,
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
    int RowVersion,
    int VialCount,
    int TotalReadings,
    int OutOfRangeReadings,
    double? MinTemperatureC,
    double? MaxTemperatureC,
    double? AvgTemperatureC,
    DateTime GeneratedAtUtc
);
