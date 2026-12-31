using ColdChainPulse.Web.Data;
using ColdChainPulse.Web.Domain;
using Microsoft.EntityFrameworkCore;

namespace ColdChainPulse.Web.Services;

public sealed class InspectionService
{
    private readonly ColdChainDbContext _db;

    public InspectionService(ColdChainDbContext db)
    {
        _db = db;
    }

    public async Task<List<ZoneDto>> GetZonesAsync(CancellationToken ct = default)
    {
        var zones = await _db.StorageZones
            .Include(z => z.Batches)
            .Include(z => z.Sensors)
            .OrderBy(z => z.Id)
            .ToListAsync(ct);

        return zones.Select(z => new ZoneDto(
            z.Id,
            z.Code,
            z.Name,
            z.TierLabel,
            z.NormalMinC,
            z.NormalMaxC,
            z.MaxCapacityVials,
            z.Batches.Sum(b => b.VialCount),
            z.Batches.Count,
            z.Sensors.Count
        )).ToList();
    }

    public async Task<ZoneDto?> GetZoneByIdAsync(int id, CancellationToken ct = default)
    {
        var z = await _db.StorageZones
            .Include(x => x.Batches)
            .Include(x => x.Sensors)
            .FirstOrDefaultAsync(x => x.Id == id, ct);

        if (z is null) return null;

        return new ZoneDto(
            z.Id, z.Code, z.Name, z.TierLabel,
            z.NormalMinC, z.NormalMaxC, z.MaxCapacityVials,
            z.Batches.Sum(b => b.VialCount), z.Batches.Count, z.Sensors.Count);
    }

    public async Task<List<BatchSummaryDto>> GetBatchesAsync(int? zoneId, string? status, string? search, CancellationToken ct = default)
    {
        var query = _db.VaccineBatches
            .Include(b => b.Zone)
            .Include(b => b.Readings)
            .AsQueryable();

        if (zoneId.HasValue)
            query = query.Where(b => b.ZoneId == zoneId.Value);

        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(b => b.Status == status);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLower();
            query = query.Where(b =>
                b.BatchCode.ToLower().Contains(term) ||
                b.VaccineName.ToLower().Contains(term) ||
                b.Manufacturer.ToLower().Contains(term));
        }

        var list = await query.OrderBy(b => b.Id).ToListAsync(ct);
        return list.Select(b =>
        {
            var latest = b.Readings.OrderByDescending(r => r.RecordedAtUtc).FirstOrDefault();
            return new BatchSummaryDto(
                b.Id, b.BatchCode, b.VaccineName, b.Manufacturer,
                b.ZoneId, b.Zone?.Code ?? "", b.Zone?.Name ?? "",
                b.VialCount, b.Status, b.ExpiryDateUtc, b.CreatedAtUtc,
                latest?.TemperatureC, latest?.RecordedAtUtc);
        }).ToList();
    }

    public async Task<BatchDetailDto?> GetBatchDetailAsync(int id, CancellationToken ct = default)
    {
        var b = await _db.VaccineBatches
            .Include(x => x.Zone)
            .Include(x => x.Readings).ThenInclude(r => r.Sensor)
            .FirstOrDefaultAsync(x => x.Id == id, ct);

        if (b is null) return null;

        var readings = b.Readings
            .OrderByDescending(r => r.RecordedAtUtc)
            .Select(r => new ReadingDto(
                r.Id, r.BatchId, b.BatchCode, r.SensorId, r.Sensor?.SensorCode ?? "",
                r.TemperatureC, r.HumidityPct, r.Inspector, r.Notes, r.RecordedAtUtc,
                r.IsOutOfRange, r.IsAcknowledged, r.AcknowledgedBy, r.AcknowledgedAtUtc))
            .ToList();

        return new BatchDetailDto(
            b.Id, b.BatchCode, b.VaccineName, b.Manufacturer,
            b.ZoneId, b.Zone?.Code ?? "", b.Zone?.Name ?? "",
            b.VialCount, b.Status, b.ExpiryDateUtc, b.CreatedAtUtc, readings);
    }

    public async Task<(bool Ok, int StatusCode, string? Error, BatchSummaryDto? Data)> CreateBatchAsync(CreateBatchRequest req, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req.BatchCode) || string.IsNullOrWhiteSpace(req.VaccineName))
            return (false, 400, "BatchCode and VaccineName are required.", null);
        if (req.VialCount <= 0)
            return (false, 400, "VialCount must be positive.", null);

        var zone = await _db.StorageZones.Include(z => z.Batches).FirstOrDefaultAsync(z => z.Id == req.ZoneId, ct);
        if (zone is null)
            return (false, 404, "Storage zone not found.", null);

        var code = req.BatchCode.Trim();
        if (await _db.VaccineBatches.AnyAsync(b => b.BatchCode == code, ct))
            return (false, 409, $"BatchCode '{code}' already exists.", null);

        var occupied = zone.Batches.Sum(b => b.VialCount);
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
            ExpiryDateUtc = req.ExpiryDateUtc == default ? DateTime.UtcNow.AddDays(180) : DateTime.SpecifyKind(req.ExpiryDateUtc, DateTimeKind.Utc),
            CreatedAtUtc = DateTime.UtcNow
        };
        _db.VaccineBatches.Add(batch);
        await _db.SaveChangesAsync(ct);

        _db.AuditLogs.Add(new AuditLog
        {
            EntityType = "VaccineBatch",
            EntityId = batch.Id.ToString(),
            Action = "BatchCreated",
            Actor = string.IsNullOrWhiteSpace(req.OperatorId) ? "system" : req.OperatorId.Trim(),
            Summary = $"Created batch {batch.BatchCode} ({batch.VialCount} vials) in zone {zone.Code}.",
            CreatedAtUtc = DateTime.UtcNow
        });
        await _db.SaveChangesAsync(ct);

        var dto = new BatchSummaryDto(
            batch.Id, batch.BatchCode, batch.VaccineName, batch.Manufacturer,
            zone.Id, zone.Code, zone.Name, batch.VialCount, batch.Status,
            batch.ExpiryDateUtc, batch.CreatedAtUtc, null, null);
        return (true, 201, null, dto);
    }

    public async Task<(bool Ok, int StatusCode, string? Error, ReadingDto? Data)> AddReadingAsync(int batchId, CreateReadingRequest req, CancellationToken ct = default)
    {
        if (req.TemperatureC < -100 || req.TemperatureC > 60)
            return (false, 400, "TemperatureC must be between -100 and 60.", null);
        if (req.HumidityPct < 0 || req.HumidityPct > 100)
            return (false, 400, "HumidityPct must be between 0 and 100.", null);

        var batch = await _db.VaccineBatches.Include(b => b.Zone).FirstOrDefaultAsync(b => b.Id == batchId, ct);
        if (batch is null) return (false, 404, "Batch not found.", null);

        var sensor = await _db.SensorDevices.FirstOrDefaultAsync(s => s.Id == req.SensorId, ct);
        if (sensor is null) return (false, 404, "Sensor not found.", null);

        var zone = batch.Zone!;
        bool outOfRange = req.TemperatureC < zone.NormalMinC || req.TemperatureC > zone.NormalMaxC;
        var recordedAt = req.RecordedAtUtc.HasValue
            ? DateTime.SpecifyKind(req.RecordedAtUtc.Value, DateTimeKind.Utc)
            : DateTime.UtcNow;

        var reading = new TemperatureReading
        {
            BatchId = batch.Id,
            SensorId = sensor.Id,
            TemperatureC = Math.Round(req.TemperatureC, 2),
            HumidityPct = Math.Round(req.HumidityPct, 1),
            Inspector = string.IsNullOrWhiteSpace(req.Inspector) ? "op-default" : req.Inspector.Trim(),
            Notes = req.Notes?.Trim() ?? string.Empty,
            RecordedAtUtc = recordedAt,
            IsOutOfRange = outOfRange,
            IsAcknowledged = false
        };
        _db.TemperatureReadings.Add(reading);
        await _db.SaveChangesAsync(ct);

        _db.AuditLogs.Add(new AuditLog
        {
            EntityType = "TemperatureReading",
            EntityId = reading.Id.ToString(),
            Action = "ReadingRecorded",
            Actor = reading.Inspector,
            Summary = $"Batch {batch.BatchCode} recorded {reading.TemperatureC:F2}C via {sensor.SensorCode}.",
            CreatedAtUtc = DateTime.UtcNow
        });
        await _db.SaveChangesAsync(ct);

        var dto = new ReadingDto(
            reading.Id, batch.Id, batch.BatchCode, sensor.Id, sensor.SensorCode,
            reading.TemperatureC, reading.HumidityPct, reading.Inspector, reading.Notes,
            reading.RecordedAtUtc, reading.IsOutOfRange, reading.IsAcknowledged,
            reading.AcknowledgedBy, reading.AcknowledgedAtUtc);
        return (true, 201, null, dto);
    }

    public async Task<(bool Ok, int StatusCode, string? Error, ReadingDto? Data)> AcknowledgeReadingAsync(int readingId, AckReadingRequest req, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req.OperatorId))
            return (false, 400, "OperatorId is required.", null);

        var reading = await _db.TemperatureReadings
            .Include(r => r.Batch)
            .Include(r => r.Sensor)
            .FirstOrDefaultAsync(r => r.Id == readingId, ct);

        if (reading is null) return (false, 404, "Reading not found.", null);

        reading.IsAcknowledged = true;
        reading.AcknowledgedBy = req.OperatorId.Trim();
        reading.AcknowledgedAtUtc = DateTime.UtcNow;
        if (!string.IsNullOrWhiteSpace(req.Notes))
        {
            reading.Notes = string.IsNullOrEmpty(reading.Notes)
                ? req.Notes.Trim()
                : $"{reading.Notes} | Ack: {req.Notes.Trim()}";
        }

        _db.AuditLogs.Add(new AuditLog
        {
            EntityType = "TemperatureReading",
            EntityId = reading.Id.ToString(),
            Action = "ReadingAcknowledged",
            Actor = reading.AcknowledgedBy,
            Summary = $"Acknowledged reading #{reading.Id} for batch {reading.Batch?.BatchCode}.",
            CreatedAtUtc = DateTime.UtcNow
        });
        await _db.SaveChangesAsync(ct);

        var dto = new ReadingDto(
            reading.Id, reading.BatchId, reading.Batch?.BatchCode ?? "", reading.SensorId, reading.Sensor?.SensorCode ?? "",
            reading.TemperatureC, reading.HumidityPct, reading.Inspector, reading.Notes,
            reading.RecordedAtUtc, reading.IsOutOfRange, reading.IsAcknowledged,
            reading.AcknowledgedBy, reading.AcknowledgedAtUtc);
        return (true, 200, null, dto);
    }

    public async Task<DashboardSummaryDto> GetDashboardSummaryAsync(CancellationToken ct = default)
    {
        var zones = await GetZonesAsync(ct);
        var totalBatches = await _db.VaccineBatches.CountAsync(ct);
        var activeBatches = await _db.VaccineBatches.CountAsync(b => b.Status == "Active", ct);
        var totalSensors = await _db.SensorDevices.CountAsync(ct);
        var totalReadings = await _db.TemperatureReadings.CountAsync(ct);
        var unacked = await _db.TemperatureReadings.CountAsync(r => r.IsOutOfRange && !r.IsAcknowledged, ct);

        return new DashboardSummaryDto(zones.Count, totalBatches, activeBatches, totalSensors, totalReadings, unacked, zones);
    }

    public async Task<PagedResult<ReadingDto>> GetInspectionsAsync(int page, int pageSize, bool? outOfRangeOnly, CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = _db.TemperatureReadings
            .Include(r => r.Batch)
            .Include(r => r.Sensor)
            .AsQueryable();

        if (outOfRangeOnly == true)
            query = query.Where(r => r.IsOutOfRange);

        var total = await query.CountAsync(ct);
        var items = await query
            .OrderByDescending(r => r.RecordedAtUtc)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(r => new ReadingDto(
                r.Id, r.BatchId, r.Batch != null ? r.Batch.BatchCode : "",
                r.SensorId, r.Sensor != null ? r.Sensor.SensorCode : "",
                r.TemperatureC, r.HumidityPct, r.Inspector, r.Notes,
                r.RecordedAtUtc, r.IsOutOfRange, r.IsAcknowledged,
                r.AcknowledgedBy, r.AcknowledgedAtUtc))
            .ToListAsync(ct);

        return new PagedResult<ReadingDto>(page, pageSize, total, items);
    }

    public async Task<List<SensorDto>> GetSensorsAsync(CancellationToken ct = default)
    {
        var sensors = await _db.SensorDevices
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
        if (string.IsNullOrWhiteSpace(req.Technician))
            return (false, 400, "Technician is required.", null);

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
            Summary = $"Calibrated sensor {sensor.SensorCode} with offset {cal.OffsetC:+0.000;-0.000;0.000}C.",
            CreatedAtUtc = DateTime.UtcNow
        });
        await _db.SaveChangesAsync(ct);
        return (true, 201, null, cal);
    }

    public async Task<List<AuditLog>> GetAuditLogsAsync(int limit = 100, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 500);
        return await _db.AuditLogs
            .OrderByDescending(a => a.CreatedAtUtc)
            .ThenByDescending(a => a.Id)
            .Take(limit)
            .ToListAsync(ct);
    }

    public async Task<BatchQualityReportDto?> GetBatchReportAsync(int batchId, CancellationToken ct = default)
    {
        var batch = await _db.VaccineBatches
            .Include(b => b.Zone)
            .Include(b => b.Readings)
            .FirstOrDefaultAsync(b => b.Id == batchId, ct);
        if (batch is null) return null;

        var temps = batch.Readings.Select(r => r.TemperatureC).ToList();
        return new BatchQualityReportDto(
            batch.BatchCode,
            batch.VaccineName,
            batch.Manufacturer,
            batch.Zone?.Code ?? "",
            batch.Status,
            batch.VialCount,
            batch.Readings.Count,
            batch.Readings.Count(r => r.IsOutOfRange),
            temps.Count > 0 ? temps.Min() : null,
            temps.Count > 0 ? temps.Max() : null,
            temps.Count > 0 ? Math.Round(temps.Average(), 2) : null,
            DateTime.UtcNow);
    }
}
