namespace ColdChainPulse.Alt.Infrastructure;

public sealed record ZoneView(
    int Id, string Code, string Name, string TierLabel,
    double NormalMinC, double NormalMaxC, double WarningOffsetC, double CriticalOffsetC,
    int MaxCapacityVials, int OccupiedVials, int BatchCount, int SensorCount,
    DateTime? SilenceStartUtc, DateTime? SilenceEndUtc, string? SilenceReason,
    int ActiveAlertCount, int CriticalAlertCount);

public sealed record SilenceWindowInput(DateTime? SilenceStartUtc, DateTime? SilenceEndUtc, string? Reason, string? OperatorId = null);

public sealed record BatchSummaryView(
    int Id, string BatchCode, string VaccineName, string Manufacturer,
    int ZoneId, string ZoneCode, string ZoneName, int VialCount, string Status, int RowVersion,
    DateTime ExpiryDateUtc, DateTime CreatedAtUtc, double? LatestTemperatureC, DateTime? LatestReadingAtUtc);

public sealed record ReadingView(
    int Id, int BatchId, string BatchCode, int SensorId, string SensorCode,
    double TemperatureC, double HumidityPct, string Inspector, string Notes,
    DateTime RecordedAtUtc, bool IsOutOfRange, string Severity, bool RecordedWhileFrozen,
    bool IsAcknowledged, string? AcknowledgedBy, DateTime? AcknowledgedAtUtc);

public sealed record AlertView(
    int Id, int BatchId, string BatchCode, int ZoneId, string ZoneCode, int ReadingId,
    string Severity, double TemperatureC, bool EscalatedFromConsecutiveWarning,
    bool SuppressedBySilence, bool SilenceBypassed, bool IsActive, string Message, DateTime TriggeredAtUtc);

public sealed record TransferView(
    int Id, int BatchId, string BatchCode, int FromZoneId, string FromZoneCode,
    int ToZoneId, string ToZoneCode, int VialCount, string OperatorId, string Reason,
    int ResultingRowVersion, DateTime TransferredAtUtc);

public sealed record BatchDetailView(
    int Id, string BatchCode, string VaccineName, string Manufacturer,
    int ZoneId, string ZoneCode, string ZoneName, int VialCount, string Status, int RowVersion,
    string? FreezeRequestedBy, string? FreezeReason, DateTime? FreezeRequestedAtUtc,
    string? FreezeApprovedBy, DateTime? FreezeApprovedAtUtc,
    string? UnfreezeRequestedBy, string? UnfreezeReason, DateTime? UnfreezeRequestedAtUtc,
    string? UnfreezeApprovedBy, DateTime? UnfreezeApprovedAtUtc,
    DateTime ExpiryDateUtc, DateTime CreatedAtUtc,
    List<ReadingView> Readings, List<TransferView> Transfers);

public sealed record CreateBatchInput(string BatchCode, string VaccineName, string Manufacturer, int ZoneId, int VialCount, DateTime ExpiryDateUtc, string OperatorId);
public sealed record CreateReadingInput(int SensorId, double TemperatureC, double HumidityPct, string Inspector, string? Notes, DateTime? RecordedAtUtc);
public sealed record AckInput(string OperatorId, string? Notes);
public sealed record FreezeReqInput(string RequestedBy, string Reason, int ExpectedRowVersion);
public sealed record FreezeRevInput(string ReviewerId, bool Approve, string? Notes, int ExpectedRowVersion);
public sealed record TransferInput(int TargetZoneId, string OperatorId, string Reason, int ExpectedRowVersion);
public sealed record CsvReqInput(string CsvContent, string? OperatorId);
public sealed record CsvErrView(int RowNumber, string Error);
public sealed record CsvImportView(int ImportJobId, string IdempotencyKey, string ContentHash, bool IdempotentReplay, int TotalRows, int ImportedRows, int FailedRows, int AlertsGenerated, int SuppressedAlerts, List<CsvErrView> Errors);
public sealed record SensorView(int Id, string SensorCode, string Model, int ZoneId, string ZoneCode, string Status, DateTime LastCalibratedUtc, int CalibrationCount);
public sealed record CalibrationInput(double OffsetC, string Technician, string? Notes);
public sealed record CalibrationView(int Id, int SensorId, double OffsetC, string Technician, string Notes, DateTime CalibratedAtUtc);
public sealed record AuditView(int Id, string EntityType, string EntityId, string Action, string Actor, string Summary, DateTime CreatedAtUtc);
public sealed record PagedReadingsView(int Page, int PageSize, int TotalCount, List<ReadingView> Items);
public sealed record DashboardView(int TotalZones, int TotalBatches, int ActiveBatches, int FrozenBatches, int PendingFreezeBatches, int TotalSensors, int TotalReadings, int UnacknowledgedOutOfRangeReadings, int ActiveAlerts, int CriticalAlerts, List<ZoneView> Zones);
public sealed record ReportView(string BatchCode, string VaccineName, string Manufacturer, string ZoneCode, string Status, int RowVersion, int VialCount, int TotalReadings, int OutOfRangeReadings, double? MinTemperatureC, double? MaxTemperatureC, double? AvgTemperatureC, DateTime GeneratedAtUtc);
