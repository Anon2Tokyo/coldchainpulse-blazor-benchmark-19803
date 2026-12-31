using Microsoft.EntityFrameworkCore.Storage;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ColdChainPulse.Web.Data;
using ColdChainPulse.Web.Domain;
using ColdChainPulse.Web.Hubs;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ColdChainPulse.Web.Services;

public sealed class SqliteWriteGate
{
    public SemaphoreSlim Gate { get; } = new(1, 1);
}

public sealed class ColdChainOperationsService
{
    private readonly IDbContextFactory<ColdChainDbContext> _dbFactory;
    private readonly IColdChainEventBroadcaster _broadcaster;
    private readonly SqliteWriteGate _writeGate;

    public ColdChainOperationsService(
        IDbContextFactory<ColdChainDbContext> dbFactory,
        IColdChainEventBroadcaster broadcaster,
        SqliteWriteGate writeGate)
    {
        _dbFactory = dbFactory;
        _broadcaster = broadcaster;
        _writeGate = writeGate;
    }

    private static DateTime NormalizeUtc(DateTime dt) =>
        dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : DateTime.SpecifyKind(dt, DateTimeKind.Utc);

    public async Task<List<ZoneDto>> GetZonesAsync(CancellationToken ct = default)
    {
        await using var _db = await _dbFactory.CreateDbContextAsync(ct);
        var zones = await _db.StorageZones
            .AsNoTracking()
            .Include(z => z.Batches)
            .Include(z => z.Sensors)
            .OrderBy(z => z.Id)
            .ToListAsync(ct);

        var activeAlerts = await _db.AlertRecords
            .AsNoTracking()
            .Where(a => a.IsActive)
            .GroupBy(a => a.ZoneId)
            .Select(g => new
            {
                ZoneId = g.Key,
                Active = g.Count(),
                Critical = g.Count(x => x.Severity == "Critical")
            })
            .ToDictionaryAsync(x => x.ZoneId, ct);

        return zones.Select(z =>
        {
            activeAlerts.TryGetValue(z.Id, out var counts);
            return new ZoneDto(
                z.Id, z.Code, z.Name, z.TierLabel,
                z.NormalMinC, z.NormalMaxC, z.WarningOffsetC, z.CriticalOffsetC,
                z.MaxCapacityVials, z.Batches.Sum(b => b.VialCount),
                z.Batches.Count, z.Sensors.Count,
                z.SilenceStartUtc, z.SilenceEndUtc, z.SilenceReason,
                counts?.Active ?? 0, counts?.Critical ?? 0);
        }).ToList();
    }

    public async Task<ZoneDto?> GetZoneByIdAsync(int id, CancellationToken ct = default)
    {
        var zones = await GetZonesAsync(ct);
        return zones.FirstOrDefault(z => z.Id == id);
    }

    public async Task<(bool Ok, int StatusCode, string? Error, ZoneDto? Data)> UpdateSilenceWindowAsync(
        int zoneId, UpdateSilenceWindowRequest req, CancellationToken ct = default)
    {
        await using var _db = await _dbFactory.CreateDbContextAsync(ct);
        var actor = string.IsNullOrWhiteSpace(req.OperatorId) ? "system" : req.OperatorId.Trim();

        if ((req.SilenceStartUtc.HasValue && !req.SilenceEndUtc.HasValue) ||
            (!req.SilenceStartUtc.HasValue && req.SilenceEndUtc.HasValue))
            return (false, 400, "Both SilenceStartUtc and SilenceEndUtc must be provided together, or both null to clear.", null);

        DateTime? normStart = req.SilenceStartUtc.HasValue ? NormalizeUtc(req.SilenceStartUtc.Value) : null;
        DateTime? normEnd = req.SilenceEndUtc.HasValue ? NormalizeUtc(req.SilenceEndUtc.Value) : null;
        if (normStart.HasValue && normEnd.HasValue && normEnd.Value <= normStart.Value)
            return (false, 400, "SilenceEndUtc must be strictly after SilenceStartUtc.", null);

        ColdChainEventDto? evt = null;
        await _writeGate.Gate.WaitAsync(ct);
        try
        {
            await using var tx = await BeginImmediateTransactionAsync(_db, ct);

            var zone = await _db.StorageZones.FirstOrDefaultAsync(z => z.Id == zoneId, ct);
            if (zone is null) return (false, 404, "Storage zone not found.", null);

            zone.SilenceStartUtc = normStart;
            zone.SilenceEndUtc = normEnd;
            zone.SilenceReason = zone.SilenceStartUtc.HasValue
                ? (string.IsNullOrWhiteSpace(req.Reason) ? "Scheduled maintenance" : req.Reason.Trim())
                : null;

            var summary = zone.SilenceStartUtc.HasValue
                ? $"Configured silence window on {zone.Code} ({zone.SilenceStartUtc:O} to {zone.SilenceEndUtc:O}): {zone.SilenceReason}"
                : $"Cleared silence window on {zone.Code}";

            _db.AuditLogs.Add(new AuditLog
            {
                EntityType = "StorageZone",
                EntityId = zone.Id.ToString(),
                Action = "SilenceWindowUpdated",
                Actor = actor,
                Summary = summary,
                CreatedAtUtc = DateTime.UtcNow
            });
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            evt = new ColdChainEventDto(
                "SilenceWindowUpdated", null, null, zone.Id, zone.Code, null,
                "Info", summary, DateTime.UtcNow);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException sqlEx && (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5))
        {
            return (false, 409, $"Silence window update conflicted with a concurrent write ({sqlEx.SqliteErrorCode}).", null);
        }
        catch (SqliteException sqlEx) when (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5)
        {
            return (false, 409, $"Silence window update conflicted with a concurrent write ({sqlEx.SqliteErrorCode}).", null);
        }
        finally
        {
            _writeGate.Gate.Release();
        }

        if (evt is not null) await _broadcaster.BroadcastAsync(evt, CancellationToken.None);
        return (true, 200, null, await GetZoneByIdAsync(zoneId, ct));
    }

    public async Task<List<AlertDto>> GetAlertsAsync(int? zoneId, string? severity, bool? activeOnly, bool includeSuppressed = true, CancellationToken ct = default)
    {
        await using var _db = await _dbFactory.CreateDbContextAsync(ct);
        var query = _db.AlertRecords
            .AsNoTracking()
            .Include(a => a.Batch)
            .Include(a => a.Zone)
            .AsQueryable();

        if (zoneId.HasValue) query = query.Where(a => a.ZoneId == zoneId.Value);
        if (!string.IsNullOrWhiteSpace(severity))
        {
            var severityLower = severity.Trim().ToLowerInvariant();
            query = query.Where(a => a.Severity.ToLower() == severityLower);
        }
        if (activeOnly == true) query = query.Where(a => a.IsActive);
        if (!includeSuppressed) query = query.Where(a => !a.SuppressedBySilence);

        var items = await query
            .OrderByDescending(a => a.TriggeredAtUtc)
            .ThenByDescending(a => a.Id)
            .ToListAsync(ct);

        return items.Select(a => new AlertDto(
            a.Id, a.BatchId, a.Batch?.BatchCode ?? "", a.ZoneId, a.Zone?.Code ?? "",
            a.ReadingId, a.Severity, a.TemperatureC,
            a.EscalatedFromConsecutiveWarning, a.SuppressedBySilence, a.SilenceBypassed,
            a.IsActive, a.Message, a.TriggeredAtUtc)).ToList();
    }

    public async Task<List<BatchSummaryDto>> GetBatchesAsync(int? zoneId, string? status, string? search, CancellationToken ct = default)
    {
        await using var _db = await _dbFactory.CreateDbContextAsync(ct);
        var query = _db.VaccineBatches
            .AsNoTracking()
            .Include(b => b.Zone)
            .Include(b => b.Readings)
            .AsQueryable();

        if (zoneId.HasValue) query = query.Where(b => b.ZoneId == zoneId.Value);
        if (!string.IsNullOrWhiteSpace(status))
        {
            var statusLower = status.Trim().ToLowerInvariant();
            query = query.Where(b => b.Status.ToLower() == statusLower);
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLowerInvariant();
            query = query.Where(b =>
                b.BatchCode.ToLower().Contains(term) ||
                b.VaccineName.ToLower().Contains(term) ||
                b.Manufacturer.ToLower().Contains(term));
        }

        var list = await query.OrderBy(b => b.Id).ToListAsync(ct);
        return list.Select(b =>
        {
            var latest = b.Readings.OrderByDescending(r => r.RecordedAtUtc).ThenByDescending(r => r.Id).FirstOrDefault();
            return new BatchSummaryDto(
                b.Id, b.BatchCode, b.VaccineName, b.Manufacturer,
                b.ZoneId, b.Zone?.Code ?? "", b.Zone?.Name ?? "",
                b.VialCount, b.Status, b.RowVersion, b.ExpiryDateUtc, b.CreatedAtUtc,
                latest?.TemperatureC, latest?.RecordedAtUtc);
        }).ToList();
    }

    public async Task<BatchDetailDto?> GetBatchDetailAsync(int id, CancellationToken ct = default)
    {
        await using var _db = await _dbFactory.CreateDbContextAsync(ct);
        var b = await _db.VaccineBatches
            .AsNoTracking()
            .Include(x => x.Zone)
            .Include(x => x.Readings).ThenInclude(r => r.Sensor)
            .Include(x => x.Transfers)
            .FirstOrDefaultAsync(x => x.Id == id, ct);

        if (b is null) return null;

        var readings = b.Readings
            .OrderByDescending(r => r.RecordedAtUtc)
            .ThenByDescending(r => r.Id)
            .Select(r => new ReadingDto(
                r.Id, r.BatchId, b.BatchCode, r.SensorId, r.Sensor?.SensorCode ?? "",
                r.TemperatureC, r.HumidityPct, r.Inspector, r.Notes, r.RecordedAtUtc,
                r.IsOutOfRange, r.Severity, r.RecordedWhileFrozen,
                r.IsAcknowledged, r.AcknowledgedBy, r.AcknowledgedAtUtc))
            .ToList();

        var transfers = b.Transfers
            .OrderByDescending(t => t.TransferredAtUtc)
            .ThenByDescending(t => t.Id)
            .Select(t => new BatchTransferDto(
                t.Id, t.BatchId, b.BatchCode, t.FromZoneId, t.FromZoneCode,
                t.ToZoneId, t.ToZoneCode, t.VialCount, t.OperatorId, t.Reason,
                t.ResultingRowVersion, t.TransferredAtUtc))
            .ToList();

        return new BatchDetailDto(
            b.Id, b.BatchCode, b.VaccineName, b.Manufacturer,
            b.ZoneId, b.Zone?.Code ?? "", b.Zone?.Name ?? "",
            b.VialCount, b.Status, b.RowVersion,
            b.FreezeRequestedBy, b.FreezeReason, b.FreezeRequestedAtUtc,
            b.FreezeApprovedBy, b.FreezeApprovedAtUtc,
            b.UnfreezeRequestedBy, b.UnfreezeReason, b.UnfreezeRequestedAtUtc,
            b.UnfreezeApprovedBy, b.UnfreezeApprovedAtUtc,
            b.ExpiryDateUtc, b.CreatedAtUtc, readings, transfers);
    }

    public async Task<(bool Ok, int StatusCode, string? Error, BatchSummaryDto? Data)> CreateBatchAsync(CreateBatchRequest req, CancellationToken ct = default)
    {
        await using var _db = await _dbFactory.CreateDbContextAsync(ct);
        if (string.IsNullOrWhiteSpace(req.BatchCode) || string.IsNullOrWhiteSpace(req.VaccineName))
            return (false, 400, "BatchCode and VaccineName are required.", null);
        if (req.VialCount <= 0)
            return (false, 400, "VialCount must be positive.", null);

        BatchSummaryDto? dto;
        ColdChainEventDto? evt;
        await _writeGate.Gate.WaitAsync(ct);
        try
        {
            await using var tx = await BeginImmediateTransactionAsync(_db, ct);

            var zone = await _db.StorageZones.Include(z => z.Batches).FirstOrDefaultAsync(z => z.Id == req.ZoneId, ct);
            if (zone is null) return (false, 404, "Storage zone not found.", null);

            var code = req.BatchCode.Trim();
            var codeLower = code.ToLowerInvariant();
            if (await _db.VaccineBatches.AnyAsync(b => b.BatchCode.ToLower() == codeLower, ct))
                return (false, 409, $"BatchCode '{code}' already exists.", null);

            long occupied = zone.Batches.Sum(b => (long)b.VialCount);
            if (occupied + req.VialCount > zone.MaxCapacityVials)
                return (false, 409, $"Zone '{zone.Code}' capacity exceeded.", null);

            var batch = new VaccineBatch
            {
                BatchCode = code,
                VaccineName = req.VaccineName.Trim(),
                Manufacturer = string.IsNullOrWhiteSpace(req.Manufacturer) ? "InternalSynth" : req.Manufacturer.Trim(),
                ZoneId = zone.Id,
                VialCount = req.VialCount,
                Status = "Active",
                RowVersion = 1,
                ExpiryDateUtc = req.ExpiryDateUtc == default ? DateTime.UtcNow.AddDays(180) : NormalizeUtc(req.ExpiryDateUtc),
                CreatedAtUtc = DateTime.UtcNow
            };
            _db.VaccineBatches.Add(batch);
            await _db.SaveChangesAsync(ct);

            var summary = $"Created batch {batch.BatchCode} ({batch.VialCount} vials) in zone {zone.Code}.";
            _db.AuditLogs.Add(new AuditLog
            {
                EntityType = "VaccineBatch",
                EntityId = batch.Id.ToString(),
                Action = "BatchCreated",
                Actor = string.IsNullOrWhiteSpace(req.OperatorId) ? "system" : req.OperatorId.Trim(),
                Summary = summary,
                CreatedAtUtc = DateTime.UtcNow
            });
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            dto = new BatchSummaryDto(
                batch.Id, batch.BatchCode, batch.VaccineName, batch.Manufacturer,
                zone.Id, zone.Code, zone.Name, batch.VialCount, batch.Status, batch.RowVersion,
                batch.ExpiryDateUtc, batch.CreatedAtUtc, null, null);
            evt = new ColdChainEventDto("BatchCreated", batch.Id, batch.BatchCode, zone.Id, zone.Code, batch.RowVersion, "Info", summary, DateTime.UtcNow);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException sqlEx && (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5))
        {
            return (false, 409, $"Batch creation conflicted with existing data or concurrent write ({sqlEx.SqliteErrorCode}).", null);
        }
        catch (SqliteException sqlEx) when (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5)
        {
            return (false, 409, $"Batch creation conflicted with existing data or concurrent write ({sqlEx.SqliteErrorCode}).", null);
        }
        finally
        {
            _writeGate.Gate.Release();
        }

        await _broadcaster.BroadcastAsync(evt, CancellationToken.None);
        return (true, 201, null, dto);
    }

    public async Task<(bool Ok, int StatusCode, string? Error, ReadingDto? Data)> AddReadingAsync(int batchId, CreateReadingRequest req, CancellationToken ct = default)
    {
        await using var _db = await _dbFactory.CreateDbContextAsync(ct);
        if (!double.IsFinite(req.TemperatureC) || req.TemperatureC < -100 || req.TemperatureC > 60)
            return (false, 400, "TemperatureC must be between -100 and 60.", null);
        if (!double.IsFinite(req.HumidityPct) || req.HumidityPct < 0 || req.HumidityPct > 100)
            return (false, 400, "HumidityPct must be between 0 and 100.", null);

        ReadingDto? dto;
        ColdChainEventDto? evt;
        await _writeGate.Gate.WaitAsync(ct);
        try
        {
            await using var tx = await BeginImmediateTransactionAsync(_db, ct);

            var batch = await _db.VaccineBatches.Include(b => b.Zone).FirstOrDefaultAsync(b => b.Id == batchId, ct);
            if (batch is null) return (false, 404, "Batch not found.", null);

            var sensor = await _db.SensorDevices.FirstOrDefaultAsync(s => s.Id == req.SensorId, ct);
            if (sensor is null) return (false, 404, "Sensor not found.", null);
            if (sensor.ZoneId != batch.ZoneId)
                return (false, 400, $"Sensor '{sensor.SensorCode}' belongs to a different zone than batch '{batch.BatchCode}'.", null);

            var zone = batch.Zone!;
            var recordedAt = req.RecordedAtUtc.HasValue
                ? NormalizeUtc(req.RecordedAtUtc.Value)
                : DateTime.UtcNow;

            var lastTransferUtc = await _db.BatchTransferRecords
                .Where(t => t.BatchId == batch.Id)
                .MaxAsync(t => (DateTime?)t.TransferredAtUtc, ct);

            var prevReadingQuery = _db.TemperatureReadings
                .Where(r => r.BatchId == batch.Id && r.RecordedAtUtc <= recordedAt);
            if (lastTransferUtc.HasValue)
                prevReadingQuery = prevReadingQuery.Where(r => r.RecordedAtUtc >= lastTransferUtc.Value);

            var prevReading = await prevReadingQuery
                .OrderByDescending(r => r.RecordedAtUtc)
                .ThenByDescending(r => r.Id)
                .FirstOrDefaultAsync(ct);

            var temp = Math.Round(req.TemperatureC, 2);
            var eval = TieredAlertEngine.Evaluate(zone, batch, req.TemperatureC, recordedAt, prevReading?.Severity);

            var reading = new TemperatureReading
            {
                BatchId = batch.Id,
                SensorId = sensor.Id,
                TemperatureC = temp,
                HumidityPct = Math.Round(req.HumidityPct, 1),
                Inspector = string.IsNullOrWhiteSpace(req.Inspector) ? "op-default" : req.Inspector.Trim(),
                Notes = req.Notes?.Trim() ?? string.Empty,
                RecordedAtUtc = recordedAt,
                IsOutOfRange = eval.IsOutOfRange,
                Severity = eval.Severity,
                RecordedWhileFrozen = batch.Status == "Frozen",
                IsAcknowledged = false
            };
            _db.TemperatureReadings.Add(reading);
            await _db.SaveChangesAsync(ct);

            if (eval.ShouldCreateAlert)
            {
                _db.AlertRecords.Add(new AlertRecord
                {
                    BatchId = batch.Id,
                    ZoneId = zone.Id,
                    ReadingId = reading.Id,
                    Severity = eval.Severity,
                    TemperatureC = temp,
                    EscalatedFromConsecutiveWarning = eval.EscalatedFromConsecutiveWarning,
                    SuppressedBySilence = eval.SuppressedBySilence,
                    SilenceBypassed = eval.SilenceBypassed,
                    IsActive = eval.IsActiveAlert,
                    Message = eval.Message,
                    TriggeredAtUtc = recordedAt
                });
            }

            _db.AuditLogs.Add(new AuditLog
            {
                EntityType = "TemperatureReading",
                EntityId = reading.Id.ToString(),
                Action = "ReadingRecorded",
                Actor = reading.Inspector,
                Summary = eval.Message,
                CreatedAtUtc = DateTime.UtcNow
            });
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            dto = new ReadingDto(
                reading.Id, batch.Id, batch.BatchCode, sensor.Id, sensor.SensorCode,
                reading.TemperatureC, reading.HumidityPct, reading.Inspector, reading.Notes,
                reading.RecordedAtUtc, reading.IsOutOfRange, reading.Severity,
                reading.RecordedWhileFrozen, reading.IsAcknowledged,
                reading.AcknowledgedBy, reading.AcknowledgedAtUtc);

            evt = new ColdChainEventDto(
                eval.ShouldCreateAlert ? "AlertTriggered" : "ReadingRecorded",
                batch.Id, batch.BatchCode, zone.Id, zone.Code, batch.RowVersion,
                eval.Severity, eval.Message, DateTime.UtcNow);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException sqlEx && (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5))
        {
            return (false, 409, $"Reading conflicted with a concurrent write ({sqlEx.SqliteErrorCode}).", null);
        }
        catch (SqliteException sqlEx) when (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5)
        {
            return (false, 409, $"Reading conflicted with a concurrent write ({sqlEx.SqliteErrorCode}).", null);
        }
        finally
        {
            _writeGate.Gate.Release();
        }

        await _broadcaster.BroadcastAsync(evt, CancellationToken.None);
        return (true, 201, null, dto);
    }

    public async Task<(bool Ok, int StatusCode, string? Error, ReadingDto? Data)> AcknowledgeReadingAsync(int readingId, AckReadingRequest req, CancellationToken ct = default)
    {
        await using var _db = await _dbFactory.CreateDbContextAsync(ct);
        if (string.IsNullOrWhiteSpace(req.OperatorId))
            return (false, 400, "OperatorId is required.", null);

        ReadingDto? dto;
        ColdChainEventDto? evt;
        await _writeGate.Gate.WaitAsync(ct);
        try
        {
            await using var tx = await BeginImmediateTransactionAsync(_db, ct);

            var reading = await _db.TemperatureReadings
                .Include(r => r.Batch).ThenInclude(b => b!.Zone)
                .Include(r => r.Sensor)
                .FirstOrDefaultAsync(r => r.Id == readingId, ct);

            if (reading is null) return (false, 404, "Reading not found.", null);
            if (reading.IsAcknowledged) return (false, 409, "Reading is already acknowledged.", null);

            reading.IsAcknowledged = true;
            reading.AcknowledgedBy = req.OperatorId.Trim();
            reading.AcknowledgedAtUtc = DateTime.UtcNow;
            if (!string.IsNullOrWhiteSpace(req.Notes))
            {
                reading.Notes = string.IsNullOrEmpty(reading.Notes)
                    ? req.Notes.Trim()
                    : $"{reading.Notes} | Ack: {req.Notes.Trim()}";
            }

            var linkedAlerts = await _db.AlertRecords.Where(a => a.ReadingId == reading.Id && a.IsActive).ToListAsync(ct);
            foreach (var al in linkedAlerts)
            {
                al.IsActive = false;
            }

            var summary = $"Acknowledged reading #{reading.Id} for batch {reading.Batch?.BatchCode}.";
            _db.AuditLogs.Add(new AuditLog
            {
                EntityType = "TemperatureReading",
                EntityId = reading.Id.ToString(),
                Action = "ReadingAcknowledged",
                Actor = reading.AcknowledgedBy,
                Summary = summary,
                CreatedAtUtc = DateTime.UtcNow
            });
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            dto = new ReadingDto(
                reading.Id, reading.BatchId, reading.Batch?.BatchCode ?? "", reading.SensorId, reading.Sensor?.SensorCode ?? "",
                reading.TemperatureC, reading.HumidityPct, reading.Inspector, reading.Notes,
                reading.RecordedAtUtc, reading.IsOutOfRange, reading.Severity, reading.RecordedWhileFrozen,
                reading.IsAcknowledged, reading.AcknowledgedBy, reading.AcknowledgedAtUtc);

            evt = new ColdChainEventDto(
                "ReadingAcknowledged", reading.BatchId, reading.Batch?.BatchCode,
                reading.Batch?.ZoneId, reading.Batch?.Zone?.Code, reading.Batch?.RowVersion,
                "Info", summary, DateTime.UtcNow);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException sqlEx && (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5))
        {
            return (false, 409, $"Acknowledgement conflicted with a concurrent write ({sqlEx.SqliteErrorCode}).", null);
        }
        catch (SqliteException sqlEx) when (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5)
        {
            return (false, 409, $"Acknowledgement conflicted with a concurrent write ({sqlEx.SqliteErrorCode}).", null);
        }
        finally
        {
            _writeGate.Gate.Release();
        }

        await _broadcaster.BroadcastAsync(evt, CancellationToken.None);
        return (true, 200, null, dto);
    }

    // R2: Dual-Control Freeze / Unfreeze State Machine with RowVersion Optimistic Concurrency
    public async Task<(bool Ok, int StatusCode, string? Error, BatchDetailDto? Data)> RequestFreezeAsync(int batchId, FreezeRequestDto req, CancellationToken ct = default)
    {
        await using var _db = await _dbFactory.CreateDbContextAsync(ct);
        if (string.IsNullOrWhiteSpace(req.RequestedBy) || string.IsNullOrWhiteSpace(req.Reason))
            return (false, 400, "RequestedBy and Reason are required.", null);
        if (req.ExpectedRowVersion <= 0)
            return (false, 400, "ExpectedRowVersion must be a positive integer.", null);

        ColdChainEventDto? evt;
        await _writeGate.Gate.WaitAsync(ct);
        try
        {
            await using var tx = await BeginImmediateTransactionAsync(_db, ct);
            var batch = await _db.VaccineBatches.Include(b => b.Zone).FirstOrDefaultAsync(b => b.Id == batchId, ct);
            if (batch is null) return (false, 404, "Batch not found.", null);

            if (batch.RowVersion != req.ExpectedRowVersion)
                return (false, 409, $"Optimistic concurrency conflict: expected RowVersion {req.ExpectedRowVersion}, actual {batch.RowVersion}.", null);

            if (batch.Status != "Active")
                return (false, 409, $"Cannot request freeze from status '{batch.Status}'. Batch must be Active.", null);

            batch.Status = "FreezeRequested";
            batch.FreezeRequestedBy = req.RequestedBy.Trim();
            batch.FreezeReason = req.Reason.Trim();
            batch.FreezeRequestedAtUtc = DateTime.UtcNow;
            batch.FreezeApprovedBy = null;
            batch.FreezeApprovedAtUtc = null;
            batch.RowVersion += 1;

            var summary = $"Freeze requested for {batch.BatchCode} by {batch.FreezeRequestedBy}: {batch.FreezeReason} (v{batch.RowVersion})";
            _db.AuditLogs.Add(new AuditLog
            {
                EntityType = "VaccineBatch",
                EntityId = batch.Id.ToString(),
                Action = "FreezeRequested",
                Actor = batch.FreezeRequestedBy,
                Summary = summary,
                CreatedAtUtc = DateTime.UtcNow
            });

            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            evt = new ColdChainEventDto("FreezeRequested", batch.Id, batch.BatchCode, batch.ZoneId, batch.Zone?.Code, batch.RowVersion, "Warning", summary, DateTime.UtcNow);
        }
        catch (DbUpdateConcurrencyException)
        {
            return (false, 409, "Optimistic concurrency conflict while requesting freeze.", null);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException sqlEx && (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5))
        {
            return (false, 409, $"Freeze request conflicted with a concurrent write ({sqlEx.SqliteErrorCode}).", null);
        }
        catch (SqliteException sqlEx) when (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5)
        {
            return (false, 409, $"Freeze request conflicted with a concurrent write ({sqlEx.SqliteErrorCode}).", null);
        }
        finally
        {
            _writeGate.Gate.Release();
        }

        await _broadcaster.BroadcastAsync(evt, CancellationToken.None);
        return (true, 200, null, await GetBatchDetailAsync(batchId, ct));
    }

    public async Task<(bool Ok, int StatusCode, string? Error, BatchDetailDto? Data)> ReviewFreezeAsync(int batchId, FreezeReviewDto req, CancellationToken ct = default)
    {
        await using var _db = await _dbFactory.CreateDbContextAsync(ct);
        if (string.IsNullOrWhiteSpace(req.ReviewerId))
            return (false, 400, "ReviewerId is required.", null);
        if (req.ExpectedRowVersion <= 0)
            return (false, 400, "ExpectedRowVersion must be a positive integer.", null);

        ColdChainEventDto? evt;
        await _writeGate.Gate.WaitAsync(ct);
        try
        {
            await using var tx = await BeginImmediateTransactionAsync(_db, ct);
            var batch = await _db.VaccineBatches.Include(b => b.Zone).FirstOrDefaultAsync(b => b.Id == batchId, ct);
            if (batch is null) return (false, 404, "Batch not found.", null);

            if (batch.RowVersion != req.ExpectedRowVersion)
                return (false, 409, $"Optimistic concurrency conflict: expected RowVersion {req.ExpectedRowVersion}, actual {batch.RowVersion}.", null);

            if (batch.Status != "FreezeRequested")
                return (false, 409, $"Cannot review freeze from status '{batch.Status}'. Batch must be FreezeRequested.", null);

            var reviewer = req.ReviewerId.Trim();
            if (string.Equals(reviewer, batch.FreezeRequestedBy, StringComparison.OrdinalIgnoreCase))
                return (false, 409, "Dual-control violation (SoD): reviewer cannot be the same operator who requested the freeze.", null);

            string action;
            string summary;
            if (req.Approve)
            {
                batch.Status = "Frozen";
                batch.FreezeApprovedBy = reviewer;
                batch.FreezeApprovedAtUtc = DateTime.UtcNow;
                action = "FreezeApproved";
                summary = $"Freeze APPROVED for {batch.BatchCode} by {reviewer} (v{batch.RowVersion + 1}).";
            }
            else
            {
                batch.Status = "Active";
                batch.FreezeRequestedBy = null;
                batch.FreezeReason = null;
                batch.FreezeRequestedAtUtc = null;
                action = "FreezeRejected";
                summary = $"Freeze REJECTED for {batch.BatchCode} by {reviewer} (v{batch.RowVersion + 1}).";
            }
            batch.RowVersion += 1;

            _db.AuditLogs.Add(new AuditLog
            {
                EntityType = "VaccineBatch",
                EntityId = batch.Id.ToString(),
                Action = action,
                Actor = reviewer,
                Summary = string.IsNullOrWhiteSpace(req.Notes) ? summary : $"{summary} Notes: {req.Notes.Trim()}",
                CreatedAtUtc = DateTime.UtcNow
            });

            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            evt = new ColdChainEventDto(action, batch.Id, batch.BatchCode, batch.ZoneId, batch.Zone?.Code, batch.RowVersion, req.Approve ? "Critical" : "Info", summary, DateTime.UtcNow);
        }
        catch (DbUpdateConcurrencyException)
        {
            return (false, 409, "Optimistic concurrency conflict while reviewing freeze.", null);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException sqlEx && (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5))
        {
            return (false, 409, $"Freeze review conflicted with a concurrent write ({sqlEx.SqliteErrorCode}).", null);
        }
        catch (SqliteException sqlEx) when (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5)
        {
            return (false, 409, $"Freeze review conflicted with a concurrent write ({sqlEx.SqliteErrorCode}).", null);
        }
        finally
        {
            _writeGate.Gate.Release();
        }

        await _broadcaster.BroadcastAsync(evt, CancellationToken.None);
        return (true, 200, null, await GetBatchDetailAsync(batchId, ct));
    }

    public async Task<(bool Ok, int StatusCode, string? Error, BatchDetailDto? Data)> RequestUnfreezeAsync(int batchId, FreezeRequestDto req, CancellationToken ct = default)
    {
        await using var _db = await _dbFactory.CreateDbContextAsync(ct);
        if (string.IsNullOrWhiteSpace(req.RequestedBy) || string.IsNullOrWhiteSpace(req.Reason))
            return (false, 400, "RequestedBy and Reason are required.", null);
        if (req.ExpectedRowVersion <= 0)
            return (false, 400, "ExpectedRowVersion must be a positive integer.", null);

        ColdChainEventDto? evt;
        await _writeGate.Gate.WaitAsync(ct);
        try
        {
            await using var tx = await BeginImmediateTransactionAsync(_db, ct);
            var batch = await _db.VaccineBatches.Include(b => b.Zone).FirstOrDefaultAsync(b => b.Id == batchId, ct);
            if (batch is null) return (false, 404, "Batch not found.", null);

            if (batch.RowVersion != req.ExpectedRowVersion)
                return (false, 409, $"Optimistic concurrency conflict: expected RowVersion {req.ExpectedRowVersion}, actual {batch.RowVersion}.", null);

            if (batch.Status != "Frozen")
                return (false, 409, $"Cannot request unfreeze from status '{batch.Status}'. Batch must be Frozen.", null);

            batch.Status = "UnfreezeRequested";
            batch.UnfreezeRequestedBy = req.RequestedBy.Trim();
            batch.UnfreezeReason = req.Reason.Trim();
            batch.UnfreezeRequestedAtUtc = DateTime.UtcNow;
            batch.UnfreezeApprovedBy = null;
            batch.UnfreezeApprovedAtUtc = null;
            batch.RowVersion += 1;

            var summary = $"Unfreeze requested for {batch.BatchCode} by {batch.UnfreezeRequestedBy} (v{batch.RowVersion}).";
            _db.AuditLogs.Add(new AuditLog
            {
                EntityType = "VaccineBatch",
                EntityId = batch.Id.ToString(),
                Action = "UnfreezeRequested",
                Actor = batch.UnfreezeRequestedBy,
                Summary = summary,
                CreatedAtUtc = DateTime.UtcNow
            });

            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            evt = new ColdChainEventDto("UnfreezeRequested", batch.Id, batch.BatchCode, batch.ZoneId, batch.Zone?.Code, batch.RowVersion, "Info", summary, DateTime.UtcNow);
        }
        catch (DbUpdateConcurrencyException)
        {
            return (false, 409, "Optimistic concurrency conflict while requesting unfreeze.", null);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException sqlEx && (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5))
        {
            return (false, 409, $"Unfreeze request conflicted with a concurrent write ({sqlEx.SqliteErrorCode}).", null);
        }
        catch (SqliteException sqlEx) when (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5)
        {
            return (false, 409, $"Unfreeze request conflicted with a concurrent write ({sqlEx.SqliteErrorCode}).", null);
        }
        finally
        {
            _writeGate.Gate.Release();
        }

        await _broadcaster.BroadcastAsync(evt, CancellationToken.None);
        return (true, 200, null, await GetBatchDetailAsync(batchId, ct));
    }

    public async Task<(bool Ok, int StatusCode, string? Error, BatchDetailDto? Data)> ReviewUnfreezeAsync(int batchId, FreezeReviewDto req, CancellationToken ct = default)
    {
        await using var _db = await _dbFactory.CreateDbContextAsync(ct);
        if (string.IsNullOrWhiteSpace(req.ReviewerId))
            return (false, 400, "ReviewerId is required.", null);
        if (req.ExpectedRowVersion <= 0)
            return (false, 400, "ExpectedRowVersion must be a positive integer.", null);

        ColdChainEventDto? evt;
        await _writeGate.Gate.WaitAsync(ct);
        try
        {
            await using var tx = await BeginImmediateTransactionAsync(_db, ct);
            var batch = await _db.VaccineBatches.Include(b => b.Zone).FirstOrDefaultAsync(b => b.Id == batchId, ct);
            if (batch is null) return (false, 404, "Batch not found.", null);

            if (batch.RowVersion != req.ExpectedRowVersion)
                return (false, 409, $"Optimistic concurrency conflict: expected RowVersion {req.ExpectedRowVersion}, actual {batch.RowVersion}.", null);

            if (batch.Status != "UnfreezeRequested")
                return (false, 409, $"Cannot review unfreeze from status '{batch.Status}'. Batch must be UnfreezeRequested.", null);

            var reviewer = req.ReviewerId.Trim();
            if (string.Equals(reviewer, batch.UnfreezeRequestedBy, StringComparison.OrdinalIgnoreCase))
                return (false, 409, "Dual-control violation (SoD): reviewer cannot be the same operator who requested the unfreeze.", null);

            string action;
            string summary;
            if (req.Approve)
            {
                batch.Status = "Active";
                batch.UnfreezeApprovedBy = reviewer;
                batch.UnfreezeApprovedAtUtc = DateTime.UtcNow;
                action = "UnfreezeApproved";
                summary = $"Unfreeze APPROVED for {batch.BatchCode} by {reviewer} (v{batch.RowVersion + 1}).";
            }
            else
            {
                batch.Status = "Frozen";
                batch.UnfreezeRequestedBy = null;
                batch.UnfreezeReason = null;
                batch.UnfreezeRequestedAtUtc = null;
                action = "UnfreezeRejected";
                summary = $"Unfreeze REJECTED for {batch.BatchCode} by {reviewer} (v{batch.RowVersion + 1}).";
            }
            batch.RowVersion += 1;

            _db.AuditLogs.Add(new AuditLog
            {
                EntityType = "VaccineBatch",
                EntityId = batch.Id.ToString(),
                Action = action,
                Actor = reviewer,
                Summary = string.IsNullOrWhiteSpace(req.Notes) ? summary : $"{summary} Notes: {req.Notes.Trim()}",
                CreatedAtUtc = DateTime.UtcNow
            });

            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            evt = new ColdChainEventDto(action, batch.Id, batch.BatchCode, batch.ZoneId, batch.Zone?.Code, batch.RowVersion, "Info", summary, DateTime.UtcNow);
        }
        catch (DbUpdateConcurrencyException)
        {
            return (false, 409, "Optimistic concurrency conflict while reviewing unfreeze.", null);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException sqlEx && (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5))
        {
            return (false, 409, $"Unfreeze review conflicted with a concurrent write ({sqlEx.SqliteErrorCode}).", null);
        }
        catch (SqliteException sqlEx) when (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5)
        {
            return (false, 409, $"Unfreeze review conflicted with a concurrent write ({sqlEx.SqliteErrorCode}).", null);
        }
        finally
        {
            _writeGate.Gate.Release();
        }

        await _broadcaster.BroadcastAsync(evt, CancellationToken.None);
        return (true, 200, null, await GetBatchDetailAsync(batchId, ct));
    }

    // R3: Transactional Zone Transfer with Capacity & Status Guards
    public async Task<(bool Ok, int StatusCode, string? Error, BatchTransferDto? Data)> TransferBatchAsync(int batchId, TransferBatchRequest req, CancellationToken ct = default)
    {
        await using var _db = await _dbFactory.CreateDbContextAsync(ct);
        if (string.IsNullOrWhiteSpace(req.OperatorId) || string.IsNullOrWhiteSpace(req.Reason))
            return (false, 400, "OperatorId and Reason are required.", null);
        if (req.ExpectedRowVersion <= 0)
            return (false, 400, "ExpectedRowVersion must be a positive integer.", null);

        BatchTransferDto? dto;
        ColdChainEventDto? evt;
        int originZoneId = 0;
        await _writeGate.Gate.WaitAsync(ct);
        try
        {
            await using var tx = await BeginImmediateTransactionAsync(_db, ct);
            var batch = await _db.VaccineBatches.Include(b => b.Zone).FirstOrDefaultAsync(b => b.Id == batchId, ct);
            if (batch is null) return (false, 404, "Batch not found.", null);

            if (batch.RowVersion != req.ExpectedRowVersion)
                return (false, 409, $"Optimistic concurrency conflict: expected RowVersion {req.ExpectedRowVersion}, actual {batch.RowVersion}.", null);

            if (batch.Status != "Active")
                return (false, 409, $"Batch '{batch.BatchCode}' cannot be transferred while status is '{batch.Status}'. Only Active batches may be transferred.", null);

            if (batch.ZoneId == req.TargetZoneId)
                return (false, 400, "TargetZoneId must differ from current ZoneId.", null);

            var targetZone = await _db.StorageZones.Include(z => z.Batches).FirstOrDefaultAsync(z => z.Id == req.TargetZoneId, ct);
            if (targetZone is null) return (false, 404, "Target storage zone not found.", null);

            long targetOccupied = targetZone.Batches.Sum(b => (long)b.VialCount);
            if (targetOccupied + batch.VialCount > targetZone.MaxCapacityVials)
                return (false, 409, $"Target zone '{targetZone.Code}' capacity exceeded ({targetOccupied} + {batch.VialCount} > {targetZone.MaxCapacityVials}).", null);

            var fromZoneId = batch.ZoneId;
            originZoneId = fromZoneId;
            var fromZoneCode = batch.Zone?.Code ?? "";

            batch.ZoneId = targetZone.Id;
            batch.RowVersion += 1;

            var activeAlerts = await _db.AlertRecords
                .Where(a => a.BatchId == batch.Id && a.IsActive)
                .ToListAsync(ct);
            foreach (var alert in activeAlerts)
            {
                alert.ZoneId = targetZone.Id;
            }

            var transfer = new BatchTransferRecord
            {
                BatchId = batch.Id,
                FromZoneId = fromZoneId,
                FromZoneCode = fromZoneCode,
                ToZoneId = targetZone.Id,
                ToZoneCode = targetZone.Code,
                VialCount = batch.VialCount,
                OperatorId = req.OperatorId.Trim(),
                Reason = req.Reason.Trim(),
                ResultingRowVersion = batch.RowVersion,
                TransferredAtUtc = DateTime.UtcNow
            };
            _db.BatchTransferRecords.Add(transfer);

            var summary = $"Transferred {batch.BatchCode} ({batch.VialCount} vials) from {fromZoneCode} to {targetZone.Code} (v{batch.RowVersion}).";
            _db.AuditLogs.Add(new AuditLog
            {
                EntityType = "VaccineBatch",
                EntityId = batch.Id.ToString(),
                Action = "BatchTransferred",
                Actor = transfer.OperatorId,
                Summary = summary,
                CreatedAtUtc = transfer.TransferredAtUtc
            });

            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            dto = new BatchTransferDto(
                transfer.Id, batch.Id, batch.BatchCode, fromZoneId, fromZoneCode,
                targetZone.Id, targetZone.Code, batch.VialCount, transfer.OperatorId,
                transfer.Reason, transfer.ResultingRowVersion, transfer.TransferredAtUtc);

            evt = new ColdChainEventDto("BatchTransferred", batch.Id, batch.BatchCode, targetZone.Id, targetZone.Code, batch.RowVersion, "Info", summary, DateTime.UtcNow);
        }
        catch (DbUpdateConcurrencyException)
        {
            return (false, 409, "Optimistic concurrency conflict while transferring batch.", null);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException sqlEx && (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5))
        {
            return (false, 409, $"Batch transfer conflicted with a concurrent write ({sqlEx.SqliteErrorCode}).", null);
        }
        catch (SqliteException sqlEx) when (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5)
        {
            return (false, 409, $"Batch transfer conflicted with a concurrent write ({sqlEx.SqliteErrorCode}).", null);
        }
        finally
        {
            _writeGate.Gate.Release();
        }

        await _broadcaster.BroadcastAsync(evt, CancellationToken.None, originZoneId);
        return (true, 200, null, dto);
    }

    public async Task<List<BatchTransferDto>?> GetBatchTransfersAsync(int batchId, CancellationToken ct = default)
    {
        await using var _db = await _dbFactory.CreateDbContextAsync(ct);
        var batch = await _db.VaccineBatches.AsNoTracking().FirstOrDefaultAsync(b => b.Id == batchId, ct);
        if (batch is null) return null;

        return await _db.BatchTransferRecords
            .AsNoTracking()
            .Where(t => t.BatchId == batchId)
            .OrderByDescending(t => t.TransferredAtUtc)
            .ThenByDescending(t => t.Id)
            .Select(t => new BatchTransferDto(
                t.Id, t.BatchId, batch.BatchCode, t.FromZoneId, t.FromZoneCode,
                t.ToZoneId, t.ToZoneCode, t.VialCount, t.OperatorId, t.Reason,
                t.ResultingRowVersion, t.TransferredAtUtc))
            .ToListAsync(ct);
    }

    private static (bool Ok, List<string> Fields, string? Error) ParseCsvLine(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;
        bool fieldStarted = false;
        bool justClosedQuote = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                        justClosedQuote = true;
                    }
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (justClosedQuote)
            {
                if (c == ',')
                {
                    fields.Add(current.ToString());
                    current.Clear();
                    fieldStarted = false;
                    justClosedQuote = false;
                }
                else if (c is ' ' or '\t')
                {
                    // Ignore trailing whitespace after closing quote.
                }
                else
                {
                    return (false, fields, $"Unexpected character '{c}' after closing quote.");
                }
            }
            else
            {
                if (c == ',')
                {
                    fields.Add(current.ToString());
                    current.Clear();
                    fieldStarted = false;
                }
                else if (c == '"')
                {
                    if (fieldStarted && current.Length > 0 && current.ToString().Trim().Length > 0)
                        return (false, fields, "Unexpected quote inside unquoted field.");
                    current.Clear();
                    inQuotes = true;
                    fieldStarted = true;
                }
                else
                {
                    current.Append(c);
                    if (c is not (' ' or '\t'))
                        fieldStarted = true;
                }
            }
        }

        if (inQuotes)
            return (false, fields, "Unclosed quoted field.");

        fields.Add(current.ToString());
        return (true, fields, null);
    }

    // R4: Idempotent CSV Batch Reading Import (coupled with R1 alerts & R2 frozen tag)
    public async Task<(bool Ok, int StatusCode, string? Error, CsvImportResultDto? Data)> ImportReadingsCsvAsync(
        string idempotencyKey, string csvContent, string operatorId, CancellationToken ct = default)
    {
        await using var _db = await _dbFactory.CreateDbContextAsync(ct);
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            return (false, 400, "Idempotency-Key is required.", null);
        if (string.IsNullOrWhiteSpace(csvContent))
            return (false, 400, "CSV content cannot be empty.", null);

        if (idempotencyKey.Any(c => c < 0x20 || c > 0x7E))
            return (false, 400, "Idempotency-Key must contain printable ASCII characters only.", null);
        var key = idempotencyKey.Trim();
        if (key.Length > 128)
            return (false, 400, "Idempotency-Key must not exceed 128 characters.", null);
        var normalized = csvContent.Replace("\r\n", "\n").Replace("\r", "\n").TrimStart('\uFEFF').TrimEnd('\n');
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
        var actor = string.IsNullOrWhiteSpace(operatorId) ? "csv-importer" : operatorId.Trim();

        CsvImportResultDto? result;
        ColdChainEventDto? evt = null;
        int[] affectedZoneIds = Array.Empty<int>();
        int statusCode = 201;

        await _writeGate.Gate.WaitAsync(ct);
        try
        {
            await using var tx = await BeginImmediateTransactionAsync(_db, ct);

            var existing = await _db.ImportJobs.FirstOrDefaultAsync(j => j.IdempotencyKey == key, ct);
            if (existing is not null)
            {
                if (!string.Equals(existing.ContentHash, hash, StringComparison.OrdinalIgnoreCase))
                {
                    return (false, 409, $"Idempotency-Key '{key}' already used with a different payload hash.", null);
                }

                var replayErrors = JsonSerializer.Deserialize<List<CsvRowErrorDto>>(existing.ErrorsJson) ?? new();
                result = new CsvImportResultDto(
                    existing.Id, existing.IdempotencyKey, existing.ContentHash, true,
                    existing.TotalRows, existing.ImportedRows, existing.FailedRows,
                    existing.AlertsGenerated, existing.SuppressedAlerts, replayErrors);
                statusCode = 200;
                return (true, statusCode, null, result);
            }

            var lines = normalized.Split('\n', StringSplitOptions.None);
            int headerIdx = Array.FindIndex(lines, l => !string.IsNullOrWhiteSpace(l));
            if (headerIdx < 0)
                return (false, 400, "CSV must include header and at least one data row.", null);

            int nonEmptyDataRows = lines.Skip(headerIdx + 1).Count(l => !string.IsNullOrWhiteSpace(l));
            if (nonEmptyDataRows == 0)
                return (false, 400, "CSV must include header and at least one data row.", null);

            var (hdrOk, hdrCols, _) = ParseCsvLine(lines[headerIdx].TrimStart('\uFEFF'));
            var expectedCols = new[] { "batch_code", "sensor_code", "temperature_c", "humidity_pct", "recorded_at_utc", "inspector" };
            if (!hdrOk || hdrCols.Count < 6 || !expectedCols.Where((col, idx) => string.Equals(hdrCols[idx].Trim(), col, StringComparison.OrdinalIgnoreCase)).Count().Equals(6))
                return (false, 400, "Invalid CSV header. Expected: batch_code,sensor_code,temperature_c,humidity_pct,recorded_at_utc,inspector", null);

            var batchesByCode = new Dictionary<string, VaccineBatch>(StringComparer.OrdinalIgnoreCase);
            foreach (var b in await _db.VaccineBatches.Include(b => b.Zone).OrderBy(b => b.Id).ToListAsync(ct))
                batchesByCode.TryAdd(b.BatchCode, b);
            var sensorsByCode = new Dictionary<string, SensorDevice>(StringComparer.OrdinalIgnoreCase);
            foreach (var sd in await _db.SensorDevices.OrderBy(sd => sd.Id).ToListAsync(ct))
                sensorsByCode.TryAdd(sd.SensorCode, sd);

            var readingHistoryByBatch = new Dictionary<int, List<(DateTime RecordedAtUtc, bool IsPending, int Order, string Severity)>>();
            var lastTransferUtcByBatch = new Dictionary<int, DateTime?>();
            int pendingSeq = 0;

            var errors = new List<CsvRowErrorDto>();
            var touchedZones = new HashSet<int>();
            bool hasCriticalAlert = false;
            int totalRows = nonEmptyDataRows;
            int importedRows = 0;
            int alertsGenerated = 0;
            int suppressedAlerts = 0;

            for (int i = headerIdx + 1; i < lines.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i])) continue;
                int rowNum = i + 1;
                var (parsedOk, cols, parseError) = ParseCsvLine(lines[i]);
                if (!parsedOk)
                {
                    errors.Add(new CsvRowErrorDto(rowNum, parseError ?? "Malformed CSV row."));
                    continue;
                }
                if (cols.Count < 6)
                {
                    errors.Add(new CsvRowErrorDto(rowNum, "Expected 6 comma-separated columns."));
                    continue;
                }

                var batchCode = cols[0].Trim();
                var sensorCode = cols[1].Trim();
                if (!batchesByCode.TryGetValue(batchCode, out var batch))
                {
                    errors.Add(new CsvRowErrorDto(rowNum, $"Unknown batch_code '{batchCode}'."));
                    continue;
                }
                if (!sensorsByCode.TryGetValue(sensorCode, out var sensor))
                {
                    errors.Add(new CsvRowErrorDto(rowNum, $"Unknown sensor_code '{sensorCode}'."));
                    continue;
                }
                if (sensor.ZoneId != batch.ZoneId)
                {
                    errors.Add(new CsvRowErrorDto(rowNum, $"Sensor '{sensor.SensorCode}' belongs to a different zone than batch '{batch.BatchCode}'."));
                    continue;
                }
                if (!double.TryParse(cols[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var tempC) || !double.IsFinite(tempC) || tempC < -100 || tempC > 60)
                {
                    errors.Add(new CsvRowErrorDto(rowNum, $"Invalid temperature_c '{cols[2].Trim()}' (must be -100..60)."));
                    continue;
                }
                if (!double.TryParse(cols[3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var humPct) || !double.IsFinite(humPct) || humPct < 0 || humPct > 100)
                {
                    errors.Add(new CsvRowErrorDto(rowNum, $"Invalid humidity_pct '{cols[3].Trim()}' (must be 0..100)."));
                    continue;
                }
                if (!DateTime.TryParse(cols[4].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var recordedAtUtc))
                {
                    errors.Add(new CsvRowErrorDto(rowNum, $"Invalid recorded_at_utc '{cols[4].Trim()}'."));
                    continue;
                }
                var inspector = cols[5].Trim();
                if (string.IsNullOrWhiteSpace(inspector))
                {
                    errors.Add(new CsvRowErrorDto(rowNum, "Inspector is required."));
                    continue;
                }

                if (!lastTransferUtcByBatch.TryGetValue(batch.Id, out var lastTransferUtc))
                {
                    lastTransferUtc = await _db.BatchTransferRecords
                        .Where(t => t.BatchId == batch.Id)
                        .MaxAsync(t => (DateTime?)t.TransferredAtUtc, ct);
                    lastTransferUtcByBatch[batch.Id] = lastTransferUtc;
                }

                if (!readingHistoryByBatch.TryGetValue(batch.Id, out var history))
                {
                    var existingHistoryQuery = _db.TemperatureReadings
                        .AsNoTracking()
                        .Where(r => r.BatchId == batch.Id);
                    if (lastTransferUtc.HasValue)
                        existingHistoryQuery = existingHistoryQuery.Where(r => r.RecordedAtUtc >= lastTransferUtc.Value);

                    var existingHistory = await existingHistoryQuery
                        .Select(r => new { r.RecordedAtUtc, r.Id, r.Severity })
                        .ToListAsync(ct);
                    history = existingHistory
                        .Select(r => (r.RecordedAtUtc, IsPending: false, Order: r.Id, r.Severity))
                        .ToList();
                    readingHistoryByBatch[batch.Id] = history;
                }

                string? prevSeverity = null;
                DateTime bestTime = default;
                bool bestIsPending = false;
                int bestOrder = -1;
                foreach (var entry in history)
                {
                    if (entry.RecordedAtUtc > recordedAtUtc) continue;
                    if (lastTransferUtc.HasValue && entry.RecordedAtUtc < lastTransferUtc.Value) continue;
                    if (prevSeverity is null
                        || entry.RecordedAtUtc > bestTime
                        || (entry.RecordedAtUtc == bestTime && (
                            (entry.IsPending && !bestIsPending)
                            || (entry.IsPending == bestIsPending && entry.Order > bestOrder))))
                    {
                        bestTime = entry.RecordedAtUtc;
                        bestIsPending = entry.IsPending;
                        bestOrder = entry.Order;
                        prevSeverity = entry.Severity;
                    }
                }

                var roundedTemp = Math.Round(tempC, 2);
                var eval = TieredAlertEngine.Evaluate(batch.Zone!, batch, tempC, recordedAtUtc, prevSeverity);

                var reading = new TemperatureReading
                {
                    BatchId = batch.Id,
                    SensorId = sensor.Id,
                    TemperatureC = roundedTemp,
                    HumidityPct = Math.Round(humPct, 1),
                    Inspector = inspector,
                    Notes = $"CSV import ({key})",
                    RecordedAtUtc = recordedAtUtc,
                    IsOutOfRange = eval.IsOutOfRange,
                    Severity = eval.Severity,
                    RecordedWhileFrozen = batch.Status == "Frozen",
                    IsAcknowledged = false
                };
                _db.TemperatureReadings.Add(reading);
                history.Add((recordedAtUtc, IsPending: true, Order: ++pendingSeq, eval.Severity));

                if (eval.ShouldCreateAlert)
                {
                    alertsGenerated++;
                    if (eval.SuppressedBySilence) suppressedAlerts++;
                    if (eval.IsActiveAlert && string.Equals(eval.Severity, "Critical", StringComparison.OrdinalIgnoreCase))
                        hasCriticalAlert = true;
                    _db.AlertRecords.Add(new AlertRecord
                    {
                        BatchId = batch.Id,
                        ZoneId = batch.ZoneId,
                        Reading = reading,
                        Severity = eval.Severity,
                        TemperatureC = roundedTemp,
                        EscalatedFromConsecutiveWarning = eval.EscalatedFromConsecutiveWarning,
                        SuppressedBySilence = eval.SuppressedBySilence,
                        SilenceBypassed = eval.SilenceBypassed,
                        IsActive = eval.IsActiveAlert,
                        Message = eval.Message,
                        TriggeredAtUtc = recordedAtUtc
                    });
                }
                touchedZones.Add(batch.ZoneId);
                importedRows++;
            }

            var job = new ImportJob
            {
                IdempotencyKey = key,
                ContentHash = hash,
                OperatorId = actor,
                TotalRows = totalRows,
                ImportedRows = importedRows,
                FailedRows = errors.Count,
                AlertsGenerated = alertsGenerated,
                SuppressedAlerts = suppressedAlerts,
                ErrorsJson = JsonSerializer.Serialize(errors),
                CreatedAtUtc = DateTime.UtcNow
            };
            _db.ImportJobs.Add(job);

            var summary = $"CSV import '{key}' completed: {importedRows}/{totalRows} imported, {errors.Count} failed, {alertsGenerated} alerts ({suppressedAlerts} suppressed).";
            _db.AuditLogs.Add(new AuditLog
            {
                EntityType = "ImportJob",
                EntityId = key,
                Action = "CsvReadingsImported",
                Actor = actor,
                Summary = summary,
                CreatedAtUtc = DateTime.UtcNow
            });
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            result = new CsvImportResultDto(
                job.Id, job.IdempotencyKey, job.ContentHash, false,
                job.TotalRows, job.ImportedRows, job.FailedRows,
                job.AlertsGenerated, job.SuppressedAlerts, errors);

            var evtSeverity = hasCriticalAlert ? "Critical" : (alertsGenerated > 0 ? "Warning" : "Info");
            evt = new ColdChainEventDto("CsvImportCompleted", null, null, null, null, null, evtSeverity, summary, DateTime.UtcNow);
            affectedZoneIds = touchedZones.ToArray();
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException sqlEx && (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5))
        {
            return (false, 409, $"CSV import conflicted with a concurrent write or idempotency constraint ({sqlEx.SqliteErrorCode}).", null);
        }
        catch (SqliteException sqlEx) when (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5)
        {
            return (false, 409, $"CSV import conflicted with a concurrent write or idempotency constraint ({sqlEx.SqliteErrorCode}).", null);
        }
        finally
        {
            _writeGate.Gate.Release();
        }

        if (evt is not null) await _broadcaster.BroadcastAsync(evt, CancellationToken.None, affectedZoneIds);
        return (true, statusCode, null, result);
    }

    public async Task<DashboardSummaryDto> GetDashboardSummaryAsync(CancellationToken ct = default)
    {
        await using var _db = await _dbFactory.CreateDbContextAsync(ct);
        var zones = await GetZonesAsync(ct);
        var totalBatches = await _db.VaccineBatches.CountAsync(ct);
        var activeBatches = await _db.VaccineBatches.CountAsync(b => b.Status == "Active", ct);
        var frozenBatches = await _db.VaccineBatches.CountAsync(b => b.Status == "Frozen", ct);
        var pendingFreeze = await _db.VaccineBatches.CountAsync(b => b.Status == "FreezeRequested" || b.Status == "UnfreezeRequested", ct);
        var totalSensors = await _db.SensorDevices.CountAsync(ct);
        var totalReadings = await _db.TemperatureReadings.CountAsync(ct);
        var unacked = await _db.TemperatureReadings.CountAsync(r => r.IsOutOfRange && !r.IsAcknowledged, ct);
        var activeAlerts = await _db.AlertRecords.CountAsync(a => a.IsActive, ct);
        var criticalAlerts = await _db.AlertRecords.CountAsync(a => a.IsActive && a.Severity == "Critical", ct);

        return new DashboardSummaryDto(
            zones.Count, totalBatches, activeBatches, frozenBatches, pendingFreeze,
            totalSensors, totalReadings, unacked, activeAlerts, criticalAlerts, zones);
    }

    public async Task<PagedResult<ReadingDto>> GetInspectionsAsync(int page, int pageSize, bool? outOfRangeOnly, CancellationToken ct = default)
    {
        await using var _db = await _dbFactory.CreateDbContextAsync(ct);
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = _db.TemperatureReadings
            .AsNoTracking()
            .Include(r => r.Batch)
            .Include(r => r.Sensor)
            .AsQueryable();

        if (outOfRangeOnly == true) query = query.Where(r => r.IsOutOfRange);

        var total = await query.CountAsync(ct);
        long offset = (long)(page - 1) * pageSize;
        if (offset >= total)
            return new PagedResult<ReadingDto>(page, pageSize, total, new List<ReadingDto>());
        var items = await query
            .OrderByDescending(r => r.RecordedAtUtc)
            .ThenByDescending(r => r.Id)
            .Skip((int)offset)
            .Take(pageSize)
            .Select(r => new ReadingDto(
                r.Id, r.BatchId, r.Batch != null ? r.Batch.BatchCode : "",
                r.SensorId, r.Sensor != null ? r.Sensor.SensorCode : "",
                r.TemperatureC, r.HumidityPct, r.Inspector, r.Notes,
                r.RecordedAtUtc, r.IsOutOfRange, r.Severity, r.RecordedWhileFrozen,
                r.IsAcknowledged, r.AcknowledgedBy, r.AcknowledgedAtUtc))
            .ToListAsync(ct);

        return new PagedResult<ReadingDto>(page, pageSize, total, items);
    }

    public async Task<List<SensorDto>> GetSensorsAsync(CancellationToken ct = default)
    {
        await using var _db = await _dbFactory.CreateDbContextAsync(ct);
        var sensors = await _db.SensorDevices
            .AsNoTracking()
            .Include(s => s.Zone)
            .Include(s => s.Calibrations)
            .OrderBy(s => s.Id)
            .ToListAsync(ct);

        return sensors.Select(s => new SensorDto(
            s.Id, s.SensorCode, s.Model, s.ZoneId, s.Zone?.Code ?? "",
            s.Status, s.LastCalibratedUtc, s.Calibrations.Count)).ToList();
    }

    public async Task<(bool Ok, int StatusCode, string? Error, SensorCalibration? Data)> AddCalibrationAsync(int sensorId, CreateCalibrationRequest req, CancellationToken ct = default)
    {
        await using var _db = await _dbFactory.CreateDbContextAsync(ct);
        if (!double.IsFinite(req.OffsetC) || req.OffsetC < -10.0 || req.OffsetC > 10.0)
            return (false, 400, "OffsetC must be between -10 and 10.", null);
        if (string.IsNullOrWhiteSpace(req.Technician))
            return (false, 400, "Technician is required.", null);

        await _writeGate.Gate.WaitAsync(ct);
        try
        {
            await using var tx = await BeginImmediateTransactionAsync(_db, ct);

            var sensor = await _db.SensorDevices.FirstOrDefaultAsync(s => s.Id == sensorId, ct);
            if (sensor is null) return (false, 404, "Sensor not found.", null);

            var cal = new SensorCalibration
            {
                SensorId = sensor.Id,
                OffsetC = Math.Round(req.OffsetC, 3),
                Technician = req.Technician.Trim(),
                Notes = req.Notes?.Trim() ?? string.Empty,
                CalibratedAtUtc = DateTime.UtcNow
            };
            sensor.LastCalibratedUtc = cal.CalibratedAtUtc;
            _db.SensorCalibrations.Add(cal);
            _db.AuditLogs.Add(new AuditLog
            {
                EntityType = "SensorDevice",
                EntityId = sensor.Id.ToString(),
                Action = "SensorCalibrated",
                Actor = cal.Technician,
                Summary = string.Create(CultureInfo.InvariantCulture, $"Calibrated sensor {sensor.SensorCode} with offset {cal.OffsetC:+0.000;-0.000;0.000}C."),
                CreatedAtUtc = DateTime.UtcNow
            });
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return (true, 201, null, cal);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException sqlEx && (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5))
        {
            return (false, 409, $"Calibration conflicted with a concurrent write ({sqlEx.SqliteErrorCode}).", null);
        }
        catch (SqliteException sqlEx) when (sqlEx.SqliteErrorCode == 19 || sqlEx.SqliteErrorCode == 5)
        {
            return (false, 409, $"Calibration conflicted with a concurrent write ({sqlEx.SqliteErrorCode}).", null);
        }
        finally
        {
            _writeGate.Gate.Release();
        }
    }

    public async Task<List<AuditLog>> GetAuditLogsAsync(int limit = 100, CancellationToken ct = default)
    {
        await using var _db = await _dbFactory.CreateDbContextAsync(ct);
        limit = Math.Clamp(limit, 1, 500);
        return await _db.AuditLogs
            .AsNoTracking()
            .OrderByDescending(a => a.CreatedAtUtc)
            .ThenByDescending(a => a.Id)
            .Take(limit)
            .ToListAsync(ct);
    }

    public async Task<BatchQualityReportDto?> GetBatchReportAsync(int batchId, CancellationToken ct = default)
    {
        await using var _db = await _dbFactory.CreateDbContextAsync(ct);
        var batch = await _db.VaccineBatches
            .AsNoTracking()
            .Include(b => b.Zone)
            .Include(b => b.Readings)
            .FirstOrDefaultAsync(b => b.Id == batchId, ct);
        if (batch is null) return null;

        var temps = batch.Readings.Select(r => r.TemperatureC).ToList();
        return new BatchQualityReportDto(
            batch.BatchCode, batch.VaccineName, batch.Manufacturer,
            batch.Zone?.Code ?? "", batch.Status, batch.RowVersion, batch.VialCount,
            batch.Readings.Count, batch.Readings.Count(r => r.IsOutOfRange),
            temps.Count > 0 ? temps.Min() : null,
            temps.Count > 0 ? temps.Max() : null,
            temps.Count > 0 ? Math.Round(temps.Average(), 2) : null,
            DateTime.UtcNow);
    }

    private sealed class ImmediateTx(IDbContextTransaction efTx, SqliteTransaction rawTx) : IAsyncDisposable
    {
        public Task CommitAsync(CancellationToken ct) => efTx.CommitAsync(ct);
        public Task RollbackAsync(CancellationToken ct) => efTx.RollbackAsync(ct);
        public async ValueTask DisposeAsync()
        {
            await efTx.DisposeAsync();
            await rawTx.DisposeAsync();
        }
    }

    private static async Task<ImmediateTx> BeginImmediateTransactionAsync(ColdChainDbContext db, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        var conn = (SqliteConnection)db.Database.GetDbConnection();
        var rawTx = conn.BeginTransaction(IsolationLevel.Serializable, deferred: false);
        try
        {
            var efTx = await db.Database.UseTransactionAsync(rawTx, ct)
                ?? throw new InvalidOperationException("Failed to attach immediate SQLite transaction.");
            return new ImmediateTx(efTx, rawTx);
        }
        catch
        {
            await rawTx.DisposeAsync();
            throw;
        }
    }
}
