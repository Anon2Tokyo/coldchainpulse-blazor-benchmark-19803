using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ColdChainPulse.Alt.Infrastructure;

public sealed class AltColdChainRepository
{
    private readonly string _connStr;
    private readonly EventBusChannel _bus;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public AltColdChainRepository(string connStr, EventBusChannel bus)
    {
        _connStr = connStr;
        _bus = bus;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connStr);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;";
        await cmd.ExecuteNonQueryAsync(ct);
        return conn;
    }

    private static SqliteTransaction BeginImmediate(SqliteConnection conn)
        => conn.BeginTransaction(IsolationLevel.Serializable, deferred: false);

    private static DateTime NormalizeUtc(DateTime dt) => dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : DateTime.SpecifyKind(dt, DateTimeKind.Utc);
    private static DateTime ParseUtc(string s) => DateTime.SpecifyKind(DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal), DateTimeKind.Utc);
    private static DateTime? ParseNullableUtc(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : ParseUtc(r.GetString(i));
    private static string? GetNullableString(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    public async Task<List<ZoneView>> GetZonesAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT z.Id, z.Code, z.Name, z.TierLabel, z.NormalMinC, z.NormalMaxC, z.WarningOffsetC, z.CriticalOffsetC,
                   z.MaxCapacityVials,
                   COALESCE((SELECT SUM(VialCount) FROM VaccineBatches b WHERE b.ZoneId = z.Id), 0),
                   (SELECT COUNT(*) FROM VaccineBatches b WHERE b.ZoneId = z.Id),
                   (SELECT COUNT(*) FROM SensorDevices s WHERE s.ZoneId = z.Id),
                   z.SilenceStartUtc, z.SilenceEndUtc, z.SilenceReason,
                   (SELECT COUNT(*) FROM AlertRecords a WHERE a.ZoneId = z.Id AND a.IsActive = 1),
                   (SELECT COUNT(*) FROM AlertRecords a WHERE a.ZoneId = z.Id AND a.IsActive = 1 AND a.Severity = 'Critical')
            FROM StorageZones z ORDER BY z.Id;
            """;
        var list = new List<ZoneView>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new ZoneView(
                r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetDouble(4), r.GetDouble(5), r.GetDouble(6), r.GetDouble(7),
                r.GetInt32(8), r.GetInt32(9), r.GetInt32(10), r.GetInt32(11),
                ParseNullableUtc(r, 12), ParseNullableUtc(r, 13), GetNullableString(r, 14),
                r.GetInt32(15), r.GetInt32(16)));
        }
        return list;
    }

    public async Task<ZoneView?> GetZoneByIdAsync(int id, CancellationToken ct = default)
        => (await GetZonesAsync(ct)).FirstOrDefault(z => z.Id == id);

    public async Task<(bool Ok, int Code, string? Err, ZoneView? Data)> UpdateSilenceWindowAsync(int zoneId, SilenceWindowInput req, CancellationToken ct = default)
    {
        var actor = string.IsNullOrWhiteSpace(req.OperatorId) ? "system" : req.OperatorId.Trim();
        if (req.SilenceStartUtc.HasValue != req.SilenceEndUtc.HasValue) return (false, 400, "Both SilenceStartUtc and SilenceEndUtc must be set or both null.", null);
        DateTime? normStart = req.SilenceStartUtc.HasValue ? NormalizeUtc(req.SilenceStartUtc.Value) : null;
        DateTime? normEnd = req.SilenceEndUtc.HasValue ? NormalizeUtc(req.SilenceEndUtc.Value) : null;
        if (normStart.HasValue && normEnd.HasValue && normEnd.Value <= normStart.Value) return (false, 400, "SilenceEndUtc must be strictly after SilenceStartUtc.", null);

        string zoneCode;
        string summary;
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var tx = BeginImmediate(conn);
            await using var sel = conn.CreateCommand();
            sel.Transaction = tx;
            sel.CommandText = "SELECT Code FROM StorageZones WHERE Id=@id;";
            sel.Parameters.AddWithValue("@id", zoneId);
            var codeObj = await sel.ExecuteScalarAsync(ct);
            if (codeObj is null) return (false, 404, "Storage zone not found.", null);
            zoneCode = codeObj.ToString()!;

            var start = normStart.HasValue ? normStart.Value.ToString("O") : null;
            var end = normEnd.HasValue ? normEnd.Value.ToString("O") : null;
            var reason = start is not null ? (string.IsNullOrWhiteSpace(req.Reason) ? "Scheduled maintenance" : req.Reason.Trim()) : null;

            await using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = "UPDATE StorageZones SET SilenceStartUtc=@s, SilenceEndUtc=@e, SilenceReason=@r WHERE Id=@id;";
            upd.Parameters.AddWithValue("@s", (object?)start ?? DBNull.Value);
            upd.Parameters.AddWithValue("@e", (object?)end ?? DBNull.Value);
            upd.Parameters.AddWithValue("@r", (object?)reason ?? DBNull.Value);
            upd.Parameters.AddWithValue("@id", zoneId);
            await upd.ExecuteNonQueryAsync(ct);

            summary = start is not null ? $"Configured silence window on {zoneCode}: {reason}" : $"Cleared silence window on {zoneCode}";
            await InsertAuditAsync(conn, tx, "StorageZone", zoneId.ToString(), "SilenceWindowUpdated", actor, summary, ct);
            await tx.CommitAsync(ct);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 19 or 5)
        {
            return (false, 409, "Conflict while updating silence window due to a concurrent write.", null);
        }
        finally { _writeLock.Release(); }

        await _bus.PublishAsync(new EventEnvelope("SilenceWindowUpdated", null, null, zoneId, zoneCode, null, "Info", summary, DateTime.UtcNow), CancellationToken.None);
        return (true, 200, null, await GetZoneByIdAsync(zoneId, ct));
    }

    public async Task<List<AlertView>> GetAlertsAsync(int? zoneId, string? severity, bool? activeOnly, bool includeSuppressed = true, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        var sb = new StringBuilder("""
            SELECT a.Id, a.BatchId, b.BatchCode, a.ZoneId, z.Code, a.ReadingId, a.Severity, a.TemperatureC,
                   a.EscalatedFromConsecutiveWarning, a.SuppressedBySilence, a.SilenceBypassed, a.IsActive, a.Message, a.TriggeredAtUtc
            FROM AlertRecords a
            JOIN VaccineBatches b ON b.Id = a.BatchId
            JOIN StorageZones z ON z.Id = a.ZoneId
            WHERE 1=1
            """);
        if (zoneId.HasValue) { sb.Append(" AND a.ZoneId=@z"); cmd.Parameters.AddWithValue("@z", zoneId.Value); }
        if (!string.IsNullOrWhiteSpace(severity)) { sb.Append(" AND LOWER(a.Severity)=LOWER(@sev)"); cmd.Parameters.AddWithValue("@sev", severity.Trim()); }
        if (activeOnly == true) sb.Append(" AND a.IsActive=1");
        if (!includeSuppressed) sb.Append(" AND a.SuppressedBySilence=0");
        sb.Append(" ORDER BY a.TriggeredAtUtc DESC, a.Id DESC;");
        cmd.CommandText = sb.ToString();

        var list = new List<AlertView>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new AlertView(
                r.GetInt32(0), r.GetInt32(1), r.GetString(2), r.GetInt32(3), r.GetString(4), r.GetInt32(5),
                r.GetString(6), r.GetDouble(7), r.GetInt32(8) != 0, r.GetInt32(9) != 0, r.GetInt32(10) != 0,
                r.GetInt32(11) != 0, r.GetString(12), ParseUtc(r.GetString(13))));
        }
        return list;
    }

    public async Task<List<BatchSummaryView>> GetBatchesAsync(int? zoneId, string? status, string? search, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        var sb = new StringBuilder("""
            SELECT b.Id, b.BatchCode, b.VaccineName, b.Manufacturer, b.ZoneId, z.Code, z.Name,
                   b.VialCount, b.Status, b.RowVersion, b.ExpiryDateUtc, b.CreatedAtUtc,
                   (SELECT TemperatureC FROM TemperatureReadings r WHERE r.BatchId = b.Id ORDER BY r.RecordedAtUtc DESC, r.Id DESC LIMIT 1),
                   (SELECT RecordedAtUtc FROM TemperatureReadings r WHERE r.BatchId = b.Id ORDER BY r.RecordedAtUtc DESC, r.Id DESC LIMIT 1)
            FROM VaccineBatches b JOIN StorageZones z ON z.Id = b.ZoneId WHERE 1=1
            """);
        if (zoneId.HasValue) { sb.Append(" AND b.ZoneId=@z"); cmd.Parameters.AddWithValue("@z", zoneId.Value); }
        if (!string.IsNullOrWhiteSpace(status)) { sb.Append(" AND LOWER(b.Status)=LOWER(@st)"); cmd.Parameters.AddWithValue("@st", status.Trim()); }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var escaped = search.Trim().ToLowerInvariant().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            sb.Append(" AND (LOWER(b.BatchCode) LIKE @q ESCAPE '\\' OR LOWER(b.VaccineName) LIKE @q ESCAPE '\\' OR LOWER(b.Manufacturer) LIKE @q ESCAPE '\\')");
            cmd.Parameters.AddWithValue("@q", $"%{escaped}%");
        }
        sb.Append(" ORDER BY b.Id;");
        cmd.CommandText = sb.ToString();

        var list = new List<BatchSummaryView>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new BatchSummaryView(
                r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4), r.GetString(5), r.GetString(6),
                r.GetInt32(7), r.GetString(8), r.GetInt32(9), ParseUtc(r.GetString(10)), ParseUtc(r.GetString(11)),
                r.IsDBNull(12) ? null : r.GetDouble(12), ParseNullableUtc(r, 13)));
        }
        return list;
    }

    public async Task<BatchDetailView?> GetBatchDetailAsync(int id, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT b.Id, b.BatchCode, b.VaccineName, b.Manufacturer, b.ZoneId, z.Code, z.Name, b.VialCount, b.Status, b.RowVersion,
                   b.FreezeRequestedBy, b.FreezeReason, b.FreezeRequestedAtUtc, b.FreezeApprovedBy, b.FreezeApprovedAtUtc,
                   b.UnfreezeRequestedBy, b.UnfreezeReason, b.UnfreezeRequestedAtUtc, b.UnfreezeApprovedBy, b.UnfreezeApprovedAtUtc,
                   b.ExpiryDateUtc, b.CreatedAtUtc
            FROM VaccineBatches b JOIN StorageZones z ON z.Id = b.ZoneId WHERE b.Id=@id;
            """;
        cmd.Parameters.AddWithValue("@id", id);
        int bId, bZoneId, bVials, bRv;
        string bCode, bVaccine, bMfg, bZoneCode, bZoneName, bStatus;
        string? bFReqBy, bFReason, bFAppBy, bUReqBy, bUReason, bUAppBy;
        DateTime? bFReqAt, bFAppAt, bUReqAt, bUAppAt;
        DateTime bExp, bCreated;
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct)) return null;
            bId = r.GetInt32(0); bCode = r.GetString(1); bVaccine = r.GetString(2); bMfg = r.GetString(3);
            bZoneId = r.GetInt32(4); bZoneCode = r.GetString(5); bZoneName = r.GetString(6);
            bVials = r.GetInt32(7); bStatus = r.GetString(8); bRv = r.GetInt32(9);
            bFReqBy = GetNullableString(r, 10); bFReason = GetNullableString(r, 11); bFReqAt = ParseNullableUtc(r, 12);
            bFAppBy = GetNullableString(r, 13); bFAppAt = ParseNullableUtc(r, 14);
            bUReqBy = GetNullableString(r, 15); bUReason = GetNullableString(r, 16); bUReqAt = ParseNullableUtc(r, 17);
            bUAppBy = GetNullableString(r, 18); bUAppAt = ParseNullableUtc(r, 19);
            bExp = ParseUtc(r.GetString(20)); bCreated = ParseUtc(r.GetString(21));
        }

        var readings = new List<ReadingView>();
        await using (var rcmd = conn.CreateCommand())
        {
            rcmd.CommandText = """
                SELECT tr.Id, tr.BatchId, tr.SensorId, s.SensorCode, tr.TemperatureC, tr.HumidityPct, tr.Inspector, tr.Notes,
                       tr.RecordedAtUtc, tr.IsOutOfRange, tr.Severity, tr.RecordedWhileFrozen, tr.IsAcknowledged, tr.AcknowledgedBy, tr.AcknowledgedAtUtc
                FROM TemperatureReadings tr JOIN SensorDevices s ON s.Id = tr.SensorId
                WHERE tr.BatchId=@id ORDER BY tr.RecordedAtUtc DESC, tr.Id DESC;
                """;
            rcmd.Parameters.AddWithValue("@id", id);
            await using var rr = await rcmd.ExecuteReaderAsync(ct);
            while (await rr.ReadAsync(ct))
            {
                readings.Add(new ReadingView(
                    rr.GetInt32(0), rr.GetInt32(1), bCode, rr.GetInt32(2), rr.GetString(3),
                    rr.GetDouble(4), rr.GetDouble(5), rr.GetString(6), rr.GetString(7),
                    ParseUtc(rr.GetString(8)), rr.GetInt32(9) != 0, rr.GetString(10), rr.GetInt32(11) != 0,
                    rr.GetInt32(12) != 0, GetNullableString(rr, 13), ParseNullableUtc(rr, 14)));
            }
        }

        var transfers = await GetTransfersInternalAsync(conn, id, bCode, ct);

        return new BatchDetailView(
            bId, bCode, bVaccine, bMfg, bZoneId, bZoneCode, bZoneName,
            bVials, bStatus, bRv,
            bFReqBy, bFReason, bFReqAt,
            bFAppBy, bFAppAt,
            bUReqBy, bUReason, bUReqAt,
            bUAppBy, bUAppAt,
            bExp, bCreated, readings, transfers);
    }

    private static async Task<List<TransferView>> GetTransfersInternalAsync(SqliteConnection conn, int batchId, string batchCode, CancellationToken ct)
    {
        var list = new List<TransferView>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, BatchId, FromZoneId, FromZoneCode, ToZoneId, ToZoneCode, VialCount, OperatorId, Reason, ResultingRowVersion, TransferredAtUtc FROM BatchTransferRecords WHERE BatchId=@id ORDER BY TransferredAtUtc DESC, Id DESC;";
        cmd.Parameters.AddWithValue("@id", batchId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new TransferView(
                r.GetInt32(0), r.GetInt32(1), batchCode, r.GetInt32(2), r.GetString(3),
                r.GetInt32(4), r.GetString(5), r.GetInt32(6), r.GetString(7), r.GetString(8),
                r.GetInt32(9), ParseUtc(r.GetString(10))));
        }
        return list;
    }

    public async Task<List<TransferView>?> GetBatchTransfersAsync(int batchId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT BatchCode FROM VaccineBatches WHERE Id=@id;";
        cmd.Parameters.AddWithValue("@id", batchId);
        var codeObj = await cmd.ExecuteScalarAsync(ct);
        if (codeObj is null) return null;
        return await GetTransfersInternalAsync(conn, batchId, codeObj.ToString()!, ct);
    }

    public async Task<(bool Ok, int Code, string? Err, BatchSummaryView? Data)> CreateBatchAsync(CreateBatchInput req, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req.BatchCode) || string.IsNullOrWhiteSpace(req.VaccineName)) return (false, 400, "BatchCode and VaccineName are required.", null);
        if (req.VialCount <= 0) return (false, 400, "VialCount must be positive.", null);

        BatchSummaryView dto;
        EventEnvelope evt;
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var tx = BeginImmediate(conn);

            await using var zcmd = conn.CreateCommand();
            zcmd.Transaction = tx;
            zcmd.CommandText = "SELECT Code, Name, MaxCapacityVials, COALESCE((SELECT SUM(VialCount) FROM VaccineBatches WHERE ZoneId=StorageZones.Id), 0) FROM StorageZones WHERE Id=@id;";
            zcmd.Parameters.AddWithValue("@id", req.ZoneId);
            string zCode, zName;
            int maxCap;
            long occ;
            await using (var zr = await zcmd.ExecuteReaderAsync(ct))
            {
                if (!await zr.ReadAsync(ct)) return (false, 404, "Storage zone not found.", null);
                zCode = zr.GetString(0); zName = zr.GetString(1); maxCap = zr.GetInt32(2); occ = zr.GetInt64(3);
            }

            var code = req.BatchCode.Trim();
            await using (var dup = conn.CreateCommand())
            {
                dup.Transaction = tx;
                dup.CommandText = "SELECT COUNT(*) FROM VaccineBatches WHERE LOWER(BatchCode)=LOWER(@c);";
                dup.Parameters.AddWithValue("@c", code);
                if (Convert.ToInt32(await dup.ExecuteScalarAsync(ct)) > 0) return (false, 409, $"BatchCode '{code}' already exists.", null);
            }
            if ((long)occ + req.VialCount > maxCap) return (false, 409, $"Zone '{zCode}' capacity exceeded.", null);

            var exp = req.ExpiryDateUtc == default ? DateTime.UtcNow.AddDays(180) : NormalizeUtc(req.ExpiryDateUtc);
            var now = DateTime.UtcNow;
            var mfg = string.IsNullOrWhiteSpace(req.Manufacturer) ? "InternalSynth" : req.Manufacturer.Trim();
            await using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO VaccineBatches(BatchCode,VaccineName,Manufacturer,ZoneId,VialCount,Status,RowVersion,ExpiryDateUtc,CreatedAtUtc) VALUES(@bc,@vn,@mf,@z,@vc,'Active',1,@exp,@cr); SELECT last_insert_rowid();";
            ins.Parameters.AddWithValue("@bc", code);
            ins.Parameters.AddWithValue("@vn", req.VaccineName.Trim());
            ins.Parameters.AddWithValue("@mf", mfg);
            ins.Parameters.AddWithValue("@z", req.ZoneId);
            ins.Parameters.AddWithValue("@vc", req.VialCount);
            ins.Parameters.AddWithValue("@exp", exp.ToString("O"));
            ins.Parameters.AddWithValue("@cr", now.ToString("O"));
            int id = Convert.ToInt32(await ins.ExecuteScalarAsync(ct));

            var summary = $"Created batch {code} ({req.VialCount} vials) in zone {zCode}.";
            await InsertAuditAsync(conn, tx, "VaccineBatch", id.ToString(), "BatchCreated", string.IsNullOrWhiteSpace(req.OperatorId) ? "system" : req.OperatorId.Trim(), summary, ct);
            await tx.CommitAsync(ct);

            dto = new BatchSummaryView(id, code, req.VaccineName.Trim(), mfg, req.ZoneId, zCode, zName, req.VialCount, "Active", 1, exp, now, null, null);
            evt = new EventEnvelope("BatchCreated", id, code, req.ZoneId, zCode, 1, "Info", summary, now);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 19 or 5)
        {
            return (false, 409, "Conflict while creating batch due to a concurrent update or uniqueness constraint.", null);
        }
        finally { _writeLock.Release(); }

        await _bus.PublishAsync(evt, CancellationToken.None);
        return (true, 201, null, dto);
    }

    private static (bool OutOfRange, string Severity, bool Escalated, bool Suppressed, bool Bypassed, bool IsActive, string Msg) EvaluateThreshold(
        string batchCode, string zoneCode, double minC, double maxC, double critOffset, DateTime? silStart, DateTime? silEnd,
        double tempC, DateTime recUtc, string? prevSev)
    {
        if (!double.IsFinite(tempC)) throw new ArgumentOutOfRangeException(nameof(tempC), "Temperature must be finite.");
        if (tempC >= minC && tempC <= maxC)
            return (false, "Normal", false, false, false, false, string.Create(CultureInfo.InvariantCulture, $"Normal reading {tempC:F2}C for {batchCode}."));

        bool directCrit = tempC < (minC - critOffset) || tempC > (maxC + critOffset);
        string sev = directCrit ? "Critical" : "Warning";
        bool escalated = false;
        if (!directCrit && (string.Equals(prevSev, "Warning", StringComparison.OrdinalIgnoreCase) || string.Equals(prevSev, "Critical", StringComparison.OrdinalIgnoreCase)))
        {
            sev = "Critical";
            escalated = true;
        }

        bool inSilence = silStart.HasValue && silEnd.HasValue && recUtc >= silStart.Value && recUtc <= silEnd.Value;
        bool suppressed = inSilence && sev == "Warning";
        bool bypassed = inSilence && sev == "Critical";
        bool active = !suppressed;
        string msg = escalated
            ? string.Create(CultureInfo.InvariantCulture, $"CRITICAL (escalated from consecutive Warning): {batchCode} at {tempC:F2}C in {zoneCode}")
            : string.Create(CultureInfo.InvariantCulture, $"{sev.ToUpperInvariant()}: {batchCode} at {tempC:F2}C in {zoneCode}");
        if (suppressed) msg += " [Suppressed by silence window]";
        if (bypassed) msg += " [Bypassed silence window - safety floor]";
        return (true, sev, escalated, suppressed, bypassed, active, msg);
    }

    public async Task<(bool Ok, int Code, string? Err, ReadingView? Data)> AddReadingAsync(int batchId, CreateReadingInput req, CancellationToken ct = default)
    {
        if (!double.IsFinite(req.TemperatureC) || req.TemperatureC < -100 || req.TemperatureC > 60) return (false, 400, "TemperatureC must be between -100 and 60.", null);
        if (!double.IsFinite(req.HumidityPct) || req.HumidityPct < 0 || req.HumidityPct > 100) return (false, 400, "HumidityPct must be between 0 and 100.", null);

        ReadingView dto;
        EventEnvelope evt;
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var tx = BeginImmediate(conn);

            string bCode, bStatus, zCode;
            int zId, rv;
            double zMin, zMax, zCrit;
            DateTime? silS, silE;
            await using (var bcmd = conn.CreateCommand())
            {
                bcmd.Transaction = tx;
                bcmd.CommandText = "SELECT b.BatchCode, b.Status, b.ZoneId, b.RowVersion, z.Code, z.NormalMinC, z.NormalMaxC, z.CriticalOffsetC, z.SilenceStartUtc, z.SilenceEndUtc FROM VaccineBatches b JOIN StorageZones z ON z.Id=b.ZoneId WHERE b.Id=@id;";
                bcmd.Parameters.AddWithValue("@id", batchId);
                await using var br = await bcmd.ExecuteReaderAsync(ct);
                if (!await br.ReadAsync(ct)) return (false, 404, "Batch not found.", null);
                bCode = br.GetString(0); bStatus = br.GetString(1); zId = br.GetInt32(2); rv = br.GetInt32(3);
                zCode = br.GetString(4); zMin = br.GetDouble(5); zMax = br.GetDouble(6); zCrit = br.GetDouble(7);
                silS = ParseNullableUtc(br, 8); silE = ParseNullableUtc(br, 9);
            }

            string sCode;
            int sZoneId;
            await using (var scmd = conn.CreateCommand())
            {
                scmd.Transaction = tx;
                scmd.CommandText = "SELECT SensorCode, ZoneId FROM SensorDevices WHERE Id=@id;";
                scmd.Parameters.AddWithValue("@id", req.SensorId);
                await using var sr = await scmd.ExecuteReaderAsync(ct);
                if (!await sr.ReadAsync(ct)) return (false, 404, "Sensor not found.", null);
                sCode = sr.GetString(0);
                sZoneId = sr.GetInt32(1);
            }
            if (sZoneId != zId) return (false, 400, $"Sensor '{sCode}' belongs to a different zone than batch '{bCode}'.", null);

            string? lastTransferUtc = null;
            await using (var ltcmd = conn.CreateCommand())
            {
                ltcmd.Transaction = tx;
                ltcmd.CommandText = "SELECT MAX(TransferredAtUtc) FROM BatchTransferRecords WHERE BatchId=@b;";
                ltcmd.Parameters.AddWithValue("@b", batchId);
                var lto = await ltcmd.ExecuteScalarAsync(ct);
                if (lto is not null && lto != DBNull.Value) lastTransferUtc = lto.ToString();
            }

            var recUtc = req.RecordedAtUtc.HasValue ? NormalizeUtc(req.RecordedAtUtc.Value) : DateTime.UtcNow;
            string? prevSev = null;
            await using (var pcmd = conn.CreateCommand())
            {
                pcmd.Transaction = tx;
                pcmd.CommandText = lastTransferUtc is not null
                    ? "SELECT Severity FROM TemperatureReadings WHERE BatchId=@b AND RecordedAtUtc <= @dt AND RecordedAtUtc >= @lt ORDER BY RecordedAtUtc DESC, Id DESC LIMIT 1;"
                    : "SELECT Severity FROM TemperatureReadings WHERE BatchId=@b AND RecordedAtUtc <= @dt ORDER BY RecordedAtUtc DESC, Id DESC LIMIT 1;";
                pcmd.Parameters.AddWithValue("@b", batchId);
                pcmd.Parameters.AddWithValue("@dt", recUtc.ToString("O"));
                if (lastTransferUtc is not null) pcmd.Parameters.AddWithValue("@lt", lastTransferUtc);
                var o = await pcmd.ExecuteScalarAsync(ct);
                if (o is not null && o != DBNull.Value) prevSev = o.ToString();
            }

            var temp = Math.Round(req.TemperatureC, 2);
            var hum = Math.Round(req.HumidityPct, 1);
            var insp = string.IsNullOrWhiteSpace(req.Inspector) ? "op-default" : req.Inspector.Trim();
            var notes = req.Notes?.Trim() ?? "";
            var eval = EvaluateThreshold(bCode, zCode, zMin, zMax, zCrit, silS, silE, req.TemperatureC, recUtc, prevSev);
            bool whileFrozen = bStatus == "Frozen";

            int rId;
            await using (var ins = conn.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = "INSERT INTO TemperatureReadings(BatchId,SensorId,TemperatureC,HumidityPct,Inspector,Notes,RecordedAtUtc,IsOutOfRange,Severity,RecordedWhileFrozen,IsAcknowledged) VALUES(@b,@s,@t,@h,@ins,@nt,@dt,@oor,@sev,@frz,0); SELECT last_insert_rowid();";
                ins.Parameters.AddWithValue("@b", batchId); ins.Parameters.AddWithValue("@s", req.SensorId);
                ins.Parameters.AddWithValue("@t", temp); ins.Parameters.AddWithValue("@h", hum);
                ins.Parameters.AddWithValue("@ins", insp); ins.Parameters.AddWithValue("@nt", notes);
                ins.Parameters.AddWithValue("@dt", recUtc.ToString("O"));
                ins.Parameters.AddWithValue("@oor", eval.OutOfRange ? 1 : 0);
                ins.Parameters.AddWithValue("@sev", eval.Severity);
                ins.Parameters.AddWithValue("@frz", whileFrozen ? 1 : 0);
                rId = Convert.ToInt32(await ins.ExecuteScalarAsync(ct));
            }

            if (eval.OutOfRange)
            {
                await using var ains = conn.CreateCommand();
                ains.Transaction = tx;
                ains.CommandText = "INSERT INTO AlertRecords(BatchId,ZoneId,ReadingId,Severity,TemperatureC,EscalatedFromConsecutiveWarning,SuppressedBySilence,SilenceBypassed,IsActive,Message,TriggeredAtUtc) VALUES(@b,@z,@r,@sev,@t,@esc,@sup,@byp,@act,@msg,@dt);";
                ains.Parameters.AddWithValue("@b", batchId); ains.Parameters.AddWithValue("@z", zId);
                ains.Parameters.AddWithValue("@r", rId); ains.Parameters.AddWithValue("@sev", eval.Severity);
                ains.Parameters.AddWithValue("@t", temp); ains.Parameters.AddWithValue("@esc", eval.Escalated ? 1 : 0);
                ains.Parameters.AddWithValue("@sup", eval.Suppressed ? 1 : 0); ains.Parameters.AddWithValue("@byp", eval.Bypassed ? 1 : 0);
                ains.Parameters.AddWithValue("@act", eval.IsActive ? 1 : 0); ains.Parameters.AddWithValue("@msg", eval.Msg);
                ains.Parameters.AddWithValue("@dt", recUtc.ToString("O"));
                await ains.ExecuteNonQueryAsync(ct);
            }

            await InsertAuditAsync(conn, tx, "TemperatureReading", rId.ToString(), "ReadingRecorded", insp, eval.Msg, ct);
            await tx.CommitAsync(ct);

            dto = new ReadingView(rId, batchId, bCode, req.SensorId, sCode, temp, hum, insp, notes, recUtc, eval.OutOfRange, eval.Severity, whileFrozen, false, null, null);
            evt = new EventEnvelope(eval.OutOfRange ? "AlertTriggered" : "ReadingRecorded", batchId, bCode, zId, zCode, rv, eval.Severity, eval.Msg, DateTime.UtcNow);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 19 or 5)
        {
            return (false, 409, "Conflict while recording reading due to a concurrent write.", null);
        }
        finally { _writeLock.Release(); }

        await _bus.PublishAsync(evt, CancellationToken.None);
        return (true, 201, null, dto);
    }

    public async Task<(bool Ok, int Code, string? Err, ReadingView? Data)> AcknowledgeReadingAsync(int readingId, AckInput req, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req.OperatorId)) return (false, 400, "OperatorId is required.", null);
        ReadingView dto;
        EventEnvelope evt;
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var tx = BeginImmediate(conn);

            await using var sel = conn.CreateCommand();
            sel.Transaction = tx;
            sel.CommandText = """
                SELECT tr.Id, tr.BatchId, b.BatchCode, b.ZoneId, z.Code, b.RowVersion, tr.SensorId, s.SensorCode,
                       tr.TemperatureC, tr.HumidityPct, tr.Inspector, tr.Notes, tr.RecordedAtUtc, tr.IsOutOfRange, tr.Severity, tr.RecordedWhileFrozen, tr.IsAcknowledged
                FROM TemperatureReadings tr
                JOIN VaccineBatches b ON b.Id = tr.BatchId
                JOIN StorageZones z ON z.Id = b.ZoneId
                JOIN SensorDevices s ON s.Id = tr.SensorId
                WHERE tr.Id=@id;
                """;
            sel.Parameters.AddWithValue("@id", readingId);
            int bId, zId, rv, sId;
            string bCode, zCode, sCode, insp, notes, sev;
            double temp, hum;
            DateTime recUtc;
            bool oor, frz, alreadyAck;
            await using (var r = await sel.ExecuteReaderAsync(ct))
            {
                if (!await r.ReadAsync(ct)) return (false, 404, "Reading not found.", null);
                bId = r.GetInt32(1); bCode = r.GetString(2); zId = r.GetInt32(3); zCode = r.GetString(4); rv = r.GetInt32(5);
                sId = r.GetInt32(6); sCode = r.GetString(7); temp = r.GetDouble(8); hum = r.GetDouble(9);
                insp = r.GetString(10); notes = r.GetString(11); recUtc = ParseUtc(r.GetString(12));
                oor = r.GetInt32(13) != 0; sev = r.GetString(14); frz = r.GetInt32(15) != 0; alreadyAck = r.GetInt32(16) != 0;
            }
            if (alreadyAck) return (false, 409, "Reading is already acknowledged.", null);

            var ackBy = req.OperatorId.Trim();
            var ackAt = DateTime.UtcNow;
            var newNotes = string.IsNullOrWhiteSpace(req.Notes) ? notes : (string.IsNullOrEmpty(notes) ? req.Notes.Trim() : $"{notes} | Ack: {req.Notes.Trim()}");

            await using (var u = conn.CreateCommand())
            {
                u.Transaction = tx;
                u.CommandText = "UPDATE TemperatureReadings SET IsAcknowledged=1, AcknowledgedBy=@by, AcknowledgedAtUtc=@at, Notes=@n WHERE Id=@id;";
                u.Parameters.AddWithValue("@by", ackBy); u.Parameters.AddWithValue("@at", ackAt.ToString("O"));
                u.Parameters.AddWithValue("@n", newNotes); u.Parameters.AddWithValue("@id", readingId);
                await u.ExecuteNonQueryAsync(ct);
            }
            await using (var au = conn.CreateCommand())
            {
                au.Transaction = tx;
                au.CommandText = "UPDATE AlertRecords SET IsActive=0 WHERE ReadingId=@id AND IsActive=1;";
                au.Parameters.AddWithValue("@id", readingId);
                await au.ExecuteNonQueryAsync(ct);
            }
            var summary = $"Acknowledged reading #{readingId} for {bCode}.";
            await InsertAuditAsync(conn, tx, "TemperatureReading", readingId.ToString(), "ReadingAcknowledged", ackBy, summary, ct);
            await tx.CommitAsync(ct);

            dto = new ReadingView(readingId, bId, bCode, sId, sCode, temp, hum, insp, newNotes, recUtc, oor, sev, frz, true, ackBy, ackAt);
            evt = new EventEnvelope("ReadingAcknowledged", bId, bCode, zId, zCode, rv, "Info", summary, ackAt);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 19 or 5)
        {
            return (false, 409, "Conflict while acknowledging reading due to a concurrent write.", null);
        }
        finally { _writeLock.Release(); }

        await _bus.PublishAsync(evt, CancellationToken.None);
        return (true, 200, null, dto);
    }

    public async Task<(bool Ok, int Code, string? Err, BatchDetailView? Data)> TransitionFreezeStateAsync(
        int batchId, string mode, string actor, string? reasonOrNotes, bool approve, int expectedRowVersion, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(actor)) return (false, 400, "Operator/Reviewer ID is required.", null);
        if (expectedRowVersion <= 0) return (false, 400, "ExpectedRowVersion must be positive.", null);
        if ((mode == "freeze-request" || mode == "unfreeze-request") && string.IsNullOrWhiteSpace(reasonOrNotes))
            return (false, 400, "Reason is required.", null);

        EventEnvelope evt;
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var tx = BeginImmediate(conn);

            string bCode, status, zCode;
            int zId, rv;
            string? fReqBy, uReqBy;
            await using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT b.BatchCode, b.Status, b.ZoneId, z.Code, b.RowVersion, b.FreezeRequestedBy, b.UnfreezeRequestedBy FROM VaccineBatches b JOIN StorageZones z ON z.Id=b.ZoneId WHERE b.Id=@id;";
                sel.Parameters.AddWithValue("@id", batchId);
                await using var r = await sel.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) return (false, 404, "Batch not found.", null);
                bCode = r.GetString(0); status = r.GetString(1); zId = r.GetInt32(2); zCode = r.GetString(3);
                rv = r.GetInt32(4); fReqBy = GetNullableString(r, 5); uReqBy = GetNullableString(r, 6);
            }

            if (rv != expectedRowVersion)
                return (false, 409, $"Optimistic concurrency conflict: expected RowVersion {expectedRowVersion}, actual {rv}.", null);

            var cleanActor = actor.Trim();
            var now = DateTime.UtcNow;
            string sql;
            string action;
            string summary;
            string sev = "Info";

            await using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.Parameters.AddWithValue("@id", batchId);
            upd.Parameters.AddWithValue("@exp", expectedRowVersion);
            upd.Parameters.AddWithValue("@actor", cleanActor);
            upd.Parameters.AddWithValue("@now", now.ToString("O"));

            switch (mode)
            {
                case "freeze-request":
                    if (status != "Active") return (false, 409, $"Cannot request freeze from '{status}'.", null);
                    sql = "UPDATE VaccineBatches SET Status='FreezeRequested', FreezeRequestedBy=@actor, FreezeReason=@rsn, FreezeRequestedAtUtc=@now, FreezeApprovedBy=NULL, FreezeApprovedAtUtc=NULL, RowVersion=RowVersion+1 WHERE Id=@id AND RowVersion=@exp;";
                    upd.Parameters.AddWithValue("@rsn", reasonOrNotes!.Trim());
                    action = "FreezeRequested"; sev = "Warning";
                    summary = $"Freeze requested for {bCode} by {cleanActor} (v{rv + 1}).";
                    break;
                case "freeze-review":
                    if (status != "FreezeRequested") return (false, 409, $"Cannot review freeze from '{status}'.", null);
                    if (string.Equals(cleanActor, fReqBy, StringComparison.OrdinalIgnoreCase))
                        return (false, 409, "Dual-control violation (SoD): reviewer cannot equal requester.", null);
                    if (approve)
                    {
                        sql = "UPDATE VaccineBatches SET Status='Frozen', FreezeApprovedBy=@actor, FreezeApprovedAtUtc=@now, RowVersion=RowVersion+1 WHERE Id=@id AND RowVersion=@exp;";
                        action = "FreezeApproved"; sev = "Critical";
                        summary = $"Freeze APPROVED for {bCode} by {cleanActor} (v{rv + 1}).";
                    }
                    else
                    {
                        sql = "UPDATE VaccineBatches SET Status='Active', FreezeRequestedBy=NULL, FreezeReason=NULL, FreezeRequestedAtUtc=NULL, RowVersion=RowVersion+1 WHERE Id=@id AND RowVersion=@exp;";
                        action = "FreezeRejected";
                        summary = $"Freeze REJECTED for {bCode} by {cleanActor} (v{rv + 1}).";
                    }
                    break;
                case "unfreeze-request":
                    if (status != "Frozen") return (false, 409, $"Cannot request unfreeze from '{status}'.", null);
                    sql = "UPDATE VaccineBatches SET Status='UnfreezeRequested', UnfreezeRequestedBy=@actor, UnfreezeReason=@rsn, UnfreezeRequestedAtUtc=@now, UnfreezeApprovedBy=NULL, UnfreezeApprovedAtUtc=NULL, RowVersion=RowVersion+1 WHERE Id=@id AND RowVersion=@exp;";
                    upd.Parameters.AddWithValue("@rsn", reasonOrNotes!.Trim());
                    action = "UnfreezeRequested";
                    summary = $"Unfreeze requested for {bCode} by {cleanActor} (v{rv + 1}).";
                    break;
                case "unfreeze-review":
                    if (status != "UnfreezeRequested") return (false, 409, $"Cannot review unfreeze from '{status}'.", null);
                    if (string.Equals(cleanActor, uReqBy, StringComparison.OrdinalIgnoreCase))
                        return (false, 409, "Dual-control violation (SoD): reviewer cannot equal requester.", null);
                    if (approve)
                    {
                        sql = "UPDATE VaccineBatches SET Status='Active', UnfreezeApprovedBy=@actor, UnfreezeApprovedAtUtc=@now, RowVersion=RowVersion+1 WHERE Id=@id AND RowVersion=@exp;";
                        action = "UnfreezeApproved";
                        summary = $"Unfreeze APPROVED for {bCode} by {cleanActor} (v{rv + 1}).";
                    }
                    else
                    {
                        sql = "UPDATE VaccineBatches SET Status='Frozen', UnfreezeRequestedBy=NULL, UnfreezeReason=NULL, UnfreezeRequestedAtUtc=NULL, RowVersion=RowVersion+1 WHERE Id=@id AND RowVersion=@exp;";
                        action = "UnfreezeRejected";
                        summary = $"Unfreeze REJECTED for {bCode} by {cleanActor} (v{rv + 1}).";
                    }
                    break;
                default:
                    return (false, 400, "Unsupported transition mode.", null);
            }

            upd.CommandText = sql;
            int affected = await upd.ExecuteNonQueryAsync(ct);
            if (affected == 0) return (false, 409, "Optimistic concurrency conflict during update.", null);

            var auditSummary = (mode == "freeze-review" || mode == "unfreeze-review") && !string.IsNullOrWhiteSpace(reasonOrNotes)
                ? $"{summary} Notes: {reasonOrNotes.Trim()}"
                : summary;
            await InsertAuditAsync(conn, tx, "VaccineBatch", batchId.ToString(), action, cleanActor, auditSummary, ct);
            await tx.CommitAsync(ct);

            evt = new EventEnvelope(action, batchId, bCode, zId, zCode, rv + 1, sev, summary, now);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 19 or 5)
        {
            return (false, 409, "Conflict while transitioning freeze state due to a concurrent update.", null);
        }
        finally { _writeLock.Release(); }

        await _bus.PublishAsync(evt, CancellationToken.None);
        return (true, 200, null, await GetBatchDetailAsync(batchId, ct));
    }

    public async Task<(bool Ok, int Code, string? Err, TransferView? Data)> TransferBatchAsync(int batchId, TransferInput req, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req.OperatorId) || string.IsNullOrWhiteSpace(req.Reason)) return (false, 400, "OperatorId and Reason are required.", null);
        if (req.ExpectedRowVersion <= 0) return (false, 400, "ExpectedRowVersion must be positive.", null);

        TransferView dto;
        EventEnvelope evt;
        int originZoneId = 0;
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var tx = BeginImmediate(conn);

            string bCode, status, fromCode;
            int fromZoneId, vials, rv;
            await using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT b.BatchCode, b.Status, b.ZoneId, z.Code, b.VialCount, b.RowVersion FROM VaccineBatches b JOIN StorageZones z ON z.Id=b.ZoneId WHERE b.Id=@id;";
                sel.Parameters.AddWithValue("@id", batchId);
                await using var r = await sel.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) return (false, 404, "Batch not found.", null);
                bCode = r.GetString(0); status = r.GetString(1); fromZoneId = r.GetInt32(2); fromCode = r.GetString(3);
                originZoneId = fromZoneId;
                vials = r.GetInt32(4); rv = r.GetInt32(5);
            }

            if (rv != req.ExpectedRowVersion) return (false, 409, $"Optimistic concurrency conflict: expected {req.ExpectedRowVersion}, actual {rv}.", null);
            if (status != "Active") return (false, 409, $"Cannot transfer batch while status is '{status}'.", null);
            if (fromZoneId == req.TargetZoneId) return (false, 400, "TargetZoneId must differ from current ZoneId.", null);

            string toCode;
            int maxCap;
            long occ;
            await using (var tz = conn.CreateCommand())
            {
                tz.Transaction = tx;
                tz.CommandText = "SELECT Code, MaxCapacityVials, COALESCE((SELECT SUM(VialCount) FROM VaccineBatches WHERE ZoneId=StorageZones.Id), 0) FROM StorageZones WHERE Id=@id;";
                tz.Parameters.AddWithValue("@id", req.TargetZoneId);
                await using var r = await tz.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) return (false, 404, "Target storage zone not found.", null);
                toCode = r.GetString(0); maxCap = r.GetInt32(1); occ = r.GetInt64(2);
            }

            if (occ + vials > maxCap) return (false, 409, $"Target zone '{toCode}' capacity exceeded.", null);

            await using (var u = conn.CreateCommand())
            {
                u.Transaction = tx;
                u.CommandText = "UPDATE VaccineBatches SET ZoneId=@to, RowVersion=RowVersion+1 WHERE Id=@id AND RowVersion=@exp;";
                u.Parameters.AddWithValue("@to", req.TargetZoneId); u.Parameters.AddWithValue("@id", batchId); u.Parameters.AddWithValue("@exp", req.ExpectedRowVersion);
                if (await u.ExecuteNonQueryAsync(ct) == 0) return (false, 409, "Optimistic concurrency conflict.", null);
            }

            await using (var au = conn.CreateCommand())
            {
                au.Transaction = tx;
                au.CommandText = "UPDATE AlertRecords SET ZoneId = @to WHERE BatchId = @b AND IsActive = 1;";
                au.Parameters.AddWithValue("@to", req.TargetZoneId);
                au.Parameters.AddWithValue("@b", batchId);
                await au.ExecuteNonQueryAsync(ct);
            }

            var now = DateTime.UtcNow;
            var op = req.OperatorId.Trim();
            var rsn = req.Reason.Trim();
            int tId;
            await using (var tins = conn.CreateCommand())
            {
                tins.Transaction = tx;
                tins.CommandText = "INSERT INTO BatchTransferRecords(BatchId,FromZoneId,FromZoneCode,ToZoneId,ToZoneCode,VialCount,OperatorId,Reason,ResultingRowVersion,TransferredAtUtc) VALUES(@b,@fz,@fc,@tz,@tc,@v,@op,@rsn,@rv,@dt); SELECT last_insert_rowid();";
                tins.Parameters.AddWithValue("@b", batchId); tins.Parameters.AddWithValue("@fz", fromZoneId);
                tins.Parameters.AddWithValue("@fc", fromCode); tins.Parameters.AddWithValue("@tz", req.TargetZoneId);
                tins.Parameters.AddWithValue("@tc", toCode); tins.Parameters.AddWithValue("@v", vials);
                tins.Parameters.AddWithValue("@op", op); tins.Parameters.AddWithValue("@rsn", rsn);
                tins.Parameters.AddWithValue("@rv", rv + 1); tins.Parameters.AddWithValue("@dt", now.ToString("O"));
                tId = Convert.ToInt32(await tins.ExecuteScalarAsync(ct));
            }

            var summary = $"Transferred {bCode} ({vials} vials) from {fromCode} to {toCode} (v{rv + 1}).";
            await InsertAuditAsync(conn, tx, "VaccineBatch", batchId.ToString(), "BatchTransferred", op, summary, ct);
            await tx.CommitAsync(ct);

            dto = new TransferView(tId, batchId, bCode, fromZoneId, fromCode, req.TargetZoneId, toCode, vials, op, rsn, rv + 1, now);
            evt = new EventEnvelope("BatchTransferred", batchId, bCode, req.TargetZoneId, toCode, rv + 1, "Info", summary, now);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 19 or 5)
        {
            return (false, 409, "Conflict while transferring batch due to a concurrent update or constraint.", null);
        }
        finally { _writeLock.Release(); }

        await _bus.PublishAsync(evt, CancellationToken.None, originZoneId);
        return (true, 200, null, dto);
    }

    public async Task<(bool Ok, int Code, string? Err, CsvImportView? Data)> ImportReadingsCsvAsync(string key, string csvContent, string operatorId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(key)) return (false, 400, "Idempotency-Key is required.", null);
        if (key.Any(ch => ch < 0x20 || ch > 0x7E))
            return (false, 400, "Invalid Idempotency-Key (max 128 printable ASCII characters).", null);
        var cleanKey = key.Trim();
        if (cleanKey.Length > 128)
            return (false, 400, "Invalid Idempotency-Key (max 128 printable ASCII characters).", null);
        if (string.IsNullOrWhiteSpace(csvContent)) return (false, 400, "CSV content cannot be empty.", null);
        var norm = csvContent.Replace("\r\n", "\n").Replace("\r", "\n").TrimStart('\uFEFF').TrimEnd('\n');
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(norm))).ToLowerInvariant();
        var actor = string.IsNullOrWhiteSpace(operatorId) ? "csv-importer" : operatorId.Trim();

        CsvImportView res;
        EventEnvelope? evt = null;
        int[] affectedZoneIds = Array.Empty<int>();
        int code = 201;

        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var tx = BeginImmediate(conn);

            await using (var chk = conn.CreateCommand())
            {
                chk.Transaction = tx;
                chk.CommandText = "SELECT Id, ContentHash, TotalRows, ImportedRows, FailedRows, AlertsGenerated, SuppressedAlerts, ErrorsJson FROM ImportJobs WHERE IdempotencyKey=@k;";
                chk.Parameters.AddWithValue("@k", cleanKey);
                await using var r = await chk.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct))
                {
                    var oldHash = r.GetString(1);
                    if (!string.Equals(oldHash, hash, StringComparison.OrdinalIgnoreCase))
                        return (false, 409, $"Idempotency-Key '{cleanKey}' conflict: payload hash mismatch.", null);
                    var errs = JsonSerializer.Deserialize<List<CsvErrView>>(r.GetString(7)) ?? new();
                    res = new CsvImportView(r.GetInt32(0), cleanKey, oldHash, true, r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetInt32(6), errs);
                    return (true, 200, null, res);
                }
            }

            var lines = norm.Split('\n', StringSplitOptions.None);
            int headerIdx = Array.FindIndex(lines, l => !string.IsNullOrWhiteSpace(l));
            if (headerIdx < 0 || headerIdx + 1 >= lines.Length) return (false, 400, "CSV must include header and at least one row.", null);
            var (hdrOk, hdrCols, _) = ParseCsvLine(lines[headerIdx].TrimStart('\uFEFF'));
            var expectedCols = new[] { "batch_code", "sensor_code", "temperature_c", "humidity_pct", "recorded_at_utc", "inspector" };
            if (!hdrOk || hdrCols.Count < 6 || expectedCols.Where((c, idx) => string.Equals(hdrCols[idx].Trim(), c, StringComparison.OrdinalIgnoreCase)).Count() != 6)
                return (false, 400, "Invalid CSV header.", null);

            var errors = new List<CsvErrView>();
            var touchedZones = new HashSet<int>();
            bool hasCriticalAlert = false;
            int total = lines.Skip(headerIdx + 1).Count(l => !string.IsNullOrWhiteSpace(l));
            if (total == 0) return (false, 400, "CSV must include header and at least one row.", null);
            int imported = 0, alerts = 0, suppressed = 0;

            for (int i = headerIdx + 1; i < lines.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i])) continue;
                int rowNum = i + 1;
                var (parsedOk, cols, parseError) = ParseCsvLine(lines[i]);
                if (!parsedOk) { errors.Add(new CsvErrView(rowNum, parseError ?? "Malformed CSV row.")); continue; }
                if (cols.Count < 6) { errors.Add(new CsvErrView(rowNum, "Expected 6 comma-separated columns.")); continue; }
                var bCode = cols[0].Trim(); var sCode = cols[1].Trim();

                int bId = 0, zId = 0;
                string canonicalBatchCode = "", bStatus = "", zCode = "";
                double zMin = 0, zMax = 0, zCrit = 5;
                DateTime? silS = null, silE = null;
                await using (var bc = conn.CreateCommand())
                {
                    bc.Transaction = tx;
                    bc.CommandText = "SELECT b.Id, b.BatchCode, b.Status, b.ZoneId, z.Code, z.NormalMinC, z.NormalMaxC, z.CriticalOffsetC, z.SilenceStartUtc, z.SilenceEndUtc FROM VaccineBatches b JOIN StorageZones z ON z.Id=b.ZoneId WHERE LOWER(b.BatchCode)=LOWER(@c);";
                    bc.Parameters.AddWithValue("@c", bCode);
                    await using var br = await bc.ExecuteReaderAsync(ct);
                    if (!await br.ReadAsync(ct)) { errors.Add(new CsvErrView(rowNum, $"Unknown batch_code '{bCode}'.")); continue; }
                    bId = br.GetInt32(0); canonicalBatchCode = br.GetString(1); bStatus = br.GetString(2); zId = br.GetInt32(3); zCode = br.GetString(4);
                    zMin = br.GetDouble(5); zMax = br.GetDouble(6); zCrit = br.GetDouble(7);
                    silS = ParseNullableUtc(br, 8); silE = ParseNullableUtc(br, 9);
                }

                int sId, sZoneId;
                await using (var sc = conn.CreateCommand())
                {
                    sc.Transaction = tx;
                    sc.CommandText = "SELECT Id, ZoneId FROM SensorDevices WHERE LOWER(SensorCode)=LOWER(@c);";
                    sc.Parameters.AddWithValue("@c", sCode);
                    await using var sr = await sc.ExecuteReaderAsync(ct);
                    if (!await sr.ReadAsync(ct)) { errors.Add(new CsvErrView(rowNum, $"Unknown sensor_code '{sCode}'.")); continue; }
                    sId = sr.GetInt32(0); sZoneId = sr.GetInt32(1);
                }
                if (sZoneId != zId) { errors.Add(new CsvErrView(rowNum, $"Sensor '{sCode}' belongs to a different zone than batch '{canonicalBatchCode}'.")); continue; }

                if (!double.TryParse(cols[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var tempC) || !double.IsFinite(tempC) || tempC < -100 || tempC > 60)
                { errors.Add(new CsvErrView(rowNum, "Invalid temperature_c.")); continue; }
                if (!double.TryParse(cols[3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var humPct) || !double.IsFinite(humPct) || humPct < 0 || humPct > 100)
                { errors.Add(new CsvErrView(rowNum, "Invalid humidity_pct.")); continue; }
                if (!DateTime.TryParse(cols[4].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var recUtc))
                { errors.Add(new CsvErrView(rowNum, "Invalid recorded_at_utc.")); continue; }
                recUtc = DateTime.SpecifyKind(recUtc, DateTimeKind.Utc);
                var insp = cols[5].Trim();
                if (string.IsNullOrWhiteSpace(insp)) { errors.Add(new CsvErrView(rowNum, "Inspector required.")); continue; }

                string? lastTransferUtc = null;
                await using (var ltc = conn.CreateCommand())
                {
                    ltc.Transaction = tx;
                    ltc.CommandText = "SELECT MAX(TransferredAtUtc) FROM BatchTransferRecords WHERE BatchId=@b;";
                    ltc.Parameters.AddWithValue("@b", bId);
                    var lto = await ltc.ExecuteScalarAsync(ct);
                    if (lto is not null && lto != DBNull.Value) lastTransferUtc = lto.ToString();
                }

                string? prevSev = null;
                await using (var pc = conn.CreateCommand())
                {
                    pc.Transaction = tx;
                    pc.CommandText = lastTransferUtc is not null
                        ? "SELECT Severity FROM TemperatureReadings WHERE BatchId=@b AND RecordedAtUtc<=@dt AND RecordedAtUtc>=@lt ORDER BY RecordedAtUtc DESC, Id DESC LIMIT 1;"
                        : "SELECT Severity FROM TemperatureReadings WHERE BatchId=@b AND RecordedAtUtc<=@dt ORDER BY RecordedAtUtc DESC, Id DESC LIMIT 1;";
                    pc.Parameters.AddWithValue("@b", bId); pc.Parameters.AddWithValue("@dt", recUtc.ToString("O"));
                    if (lastTransferUtc is not null) pc.Parameters.AddWithValue("@lt", lastTransferUtc);
                    var o = await pc.ExecuteScalarAsync(ct);
                    if (o is not null && o != DBNull.Value) prevSev = o.ToString();
                }

                var rTemp = Math.Round(tempC, 2);
                var eval = EvaluateThreshold(canonicalBatchCode, zCode, zMin, zMax, zCrit, silS, silE, tempC, recUtc, prevSev);

                int rId;
                await using (var rins = conn.CreateCommand())
                {
                    rins.Transaction = tx;
                    rins.CommandText = "INSERT INTO TemperatureReadings(BatchId,SensorId,TemperatureC,HumidityPct,Inspector,Notes,RecordedAtUtc,IsOutOfRange,Severity,RecordedWhileFrozen,IsAcknowledged) VALUES(@b,@s,@t,@h,@ins,@nt,@dt,@oor,@sev,@frz,0); SELECT last_insert_rowid();";
                    rins.Parameters.AddWithValue("@b", bId); rins.Parameters.AddWithValue("@s", sId);
                    rins.Parameters.AddWithValue("@t", rTemp); rins.Parameters.AddWithValue("@h", Math.Round(humPct, 1));
                    rins.Parameters.AddWithValue("@ins", insp); rins.Parameters.AddWithValue("@nt", $"CSV import ({cleanKey})");
                    rins.Parameters.AddWithValue("@dt", recUtc.ToString("O"));
                    rins.Parameters.AddWithValue("@oor", eval.OutOfRange ? 1 : 0);
                    rins.Parameters.AddWithValue("@sev", eval.Severity);
                    rins.Parameters.AddWithValue("@frz", bStatus == "Frozen" ? 1 : 0);
                    rId = Convert.ToInt32(await rins.ExecuteScalarAsync(ct));
                }

                if (eval.OutOfRange)
                {
                    alerts++;
                    if (eval.Suppressed) suppressed++;
                    if (eval.IsActive && string.Equals(eval.Severity, "Critical", StringComparison.OrdinalIgnoreCase))
                        hasCriticalAlert = true;
                    await using var ains = conn.CreateCommand();
                    ains.Transaction = tx;
                    ains.CommandText = "INSERT INTO AlertRecords(BatchId,ZoneId,ReadingId,Severity,TemperatureC,EscalatedFromConsecutiveWarning,SuppressedBySilence,SilenceBypassed,IsActive,Message,TriggeredAtUtc) VALUES(@b,@z,@r,@sev,@t,@esc,@sup,@byp,@act,@msg,@dt);";
                    ains.Parameters.AddWithValue("@b", bId); ains.Parameters.AddWithValue("@z", zId);
                    ains.Parameters.AddWithValue("@r", rId); ains.Parameters.AddWithValue("@sev", eval.Severity);
                    ains.Parameters.AddWithValue("@t", rTemp); ains.Parameters.AddWithValue("@esc", eval.Escalated ? 1 : 0);
                    ains.Parameters.AddWithValue("@sup", eval.Suppressed ? 1 : 0); ains.Parameters.AddWithValue("@byp", eval.Bypassed ? 1 : 0);
                    ains.Parameters.AddWithValue("@act", eval.IsActive ? 1 : 0); ains.Parameters.AddWithValue("@msg", eval.Msg);
                    ains.Parameters.AddWithValue("@dt", recUtc.ToString("O"));
                    await ains.ExecuteNonQueryAsync(ct);
                }
                touchedZones.Add(zId);
                imported++;
            }

            int jobId;
            await using (var jins = conn.CreateCommand())
            {
                jins.Transaction = tx;
                jins.CommandText = "INSERT INTO ImportJobs(IdempotencyKey,ContentHash,OperatorId,TotalRows,ImportedRows,FailedRows,AlertsGenerated,SuppressedAlerts,ErrorsJson,CreatedAtUtc) VALUES(@k,@h,@op,@tot,@imp,@f,@al,@sup,@err,@dt); SELECT last_insert_rowid();";
                jins.Parameters.AddWithValue("@k", cleanKey); jins.Parameters.AddWithValue("@h", hash);
                jins.Parameters.AddWithValue("@op", actor); jins.Parameters.AddWithValue("@tot", total);
                jins.Parameters.AddWithValue("@imp", imported); jins.Parameters.AddWithValue("@f", errors.Count);
                jins.Parameters.AddWithValue("@al", alerts); jins.Parameters.AddWithValue("@sup", suppressed);
                jins.Parameters.AddWithValue("@err", JsonSerializer.Serialize(errors));
                jins.Parameters.AddWithValue("@dt", DateTime.UtcNow.ToString("O"));
                jobId = Convert.ToInt32(await jins.ExecuteScalarAsync(ct));
            }

            var summary = $"CSV import '{cleanKey}' completed: {imported}/{total} imported, {errors.Count} failed, {alerts} alerts.";
            await InsertAuditAsync(conn, tx, "ImportJob", cleanKey, "CsvReadingsImported", actor, summary, ct);
            await tx.CommitAsync(ct);

            res = new CsvImportView(jobId, cleanKey, hash, false, total, imported, errors.Count, alerts, suppressed, errors);
            var evtSev = hasCriticalAlert ? "Critical" : (alerts > 0 ? "Warning" : "Info");
            evt = new EventEnvelope("CsvImportCompleted", null, null, null, null, null, evtSev, summary, DateTime.UtcNow);
            affectedZoneIds = touchedZones.ToArray();
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 19 or 5)
        {
            return (false, 409, "Conflict while importing CSV due to a concurrent update or idempotency constraint.", null);
        }
        finally { _writeLock.Release(); }

        if (evt is not null) await _bus.PublishAsync(evt, CancellationToken.None, affectedZoneIds);
        return (true, code, null, res);
    }

    public async Task<DashboardView> GetDashboardAsync(CancellationToken ct = default)
    {
        var zones = await GetZonesAsync(ct);
        await using var conn = await OpenAsync(ct);
        async Task<int> Scalar(string sql)
        {
            await using var c = conn.CreateCommand();
            c.CommandText = sql;
            return Convert.ToInt32(await c.ExecuteScalarAsync(ct));
        }
        return new DashboardView(
            zones.Count,
            await Scalar("SELECT COUNT(*) FROM VaccineBatches;"),
            await Scalar("SELECT COUNT(*) FROM VaccineBatches WHERE Status='Active';"),
            await Scalar("SELECT COUNT(*) FROM VaccineBatches WHERE Status='Frozen';"),
            await Scalar("SELECT COUNT(*) FROM VaccineBatches WHERE Status IN ('FreezeRequested','UnfreezeRequested');"),
            await Scalar("SELECT COUNT(*) FROM SensorDevices;"),
            await Scalar("SELECT COUNT(*) FROM TemperatureReadings;"),
            await Scalar("SELECT COUNT(*) FROM TemperatureReadings WHERE IsOutOfRange=1 AND IsAcknowledged=0;"),
            await Scalar("SELECT COUNT(*) FROM AlertRecords WHERE IsActive=1;"),
            await Scalar("SELECT COUNT(*) FROM AlertRecords WHERE IsActive=1 AND Severity='Critical';"),
            zones);
    }

    public async Task<PagedReadingsView> GetInspectionsAsync(int page, int pageSize, bool? outOfRangeOnly, CancellationToken ct = default)
    {
        page = Math.Max(1, page); pageSize = Math.Clamp(pageSize, 1, 100);
        await using var conn = await OpenAsync(ct);
        string where = outOfRangeOnly == true ? "WHERE tr.IsOutOfRange=1" : "";
        await using var cntCmd = conn.CreateCommand();
        cntCmd.CommandText = $"SELECT COUNT(*) FROM TemperatureReadings tr {where};";
        int total = Convert.ToInt32(await cntCmd.ExecuteScalarAsync(ct));

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT tr.Id, tr.BatchId, b.BatchCode, tr.SensorId, s.SensorCode, tr.TemperatureC, tr.HumidityPct, tr.Inspector, tr.Notes,
                   tr.RecordedAtUtc, tr.IsOutOfRange, tr.Severity, tr.RecordedWhileFrozen, tr.IsAcknowledged, tr.AcknowledgedBy, tr.AcknowledgedAtUtc
            FROM TemperatureReadings tr
            JOIN VaccineBatches b ON b.Id = tr.BatchId
            JOIN SensorDevices s ON s.Id = tr.SensorId
            {where} ORDER BY tr.RecordedAtUtc DESC, tr.Id DESC LIMIT @lim OFFSET @off;
            """;
        long offset = (long)(page - 1) * pageSize;
        if (offset >= total) return new PagedReadingsView(page, pageSize, total, new List<ReadingView>());
        cmd.Parameters.AddWithValue("@lim", pageSize);
        cmd.Parameters.AddWithValue("@off", offset);

        var items = new List<ReadingView>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            items.Add(new ReadingView(
                r.GetInt32(0), r.GetInt32(1), r.GetString(2), r.GetInt32(3), r.GetString(4),
                r.GetDouble(5), r.GetDouble(6), r.GetString(7), r.GetString(8),
                ParseUtc(r.GetString(9)), r.GetInt32(10) != 0, r.GetString(11), r.GetInt32(12) != 0,
                r.GetInt32(13) != 0, GetNullableString(r, 14), ParseNullableUtc(r, 15)));
        }
        return new PagedReadingsView(page, pageSize, total, items);
    }

    public async Task<List<SensorView>> GetSensorsAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT s.Id, s.SensorCode, s.Model, s.ZoneId, z.Code, s.Status, s.LastCalibratedUtc,
                   (SELECT COUNT(*) FROM SensorCalibrations c WHERE c.SensorId = s.Id)
            FROM SensorDevices s JOIN StorageZones z ON z.Id = s.ZoneId ORDER BY s.Id;
            """;
        var list = new List<SensorView>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new SensorView(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetString(4), r.GetString(5), ParseUtc(r.GetString(6)), r.GetInt32(7)));
        }
        return list;
    }

    public async Task<(bool Ok, int Code, string? Err, CalibrationView? Data)> AddCalibrationAsync(int sensorId, CalibrationInput req, CancellationToken ct = default)
    {
        if (!double.IsFinite(req.OffsetC) || req.OffsetC < -10.0 || req.OffsetC > 10.0) return (false, 400, "OffsetC must be between -10 and 10.", null);
        if (string.IsNullOrWhiteSpace(req.Technician)) return (false, 400, "Technician is required.", null);
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var tx = BeginImmediate(conn);
            await using var sc = conn.CreateCommand();
            sc.Transaction = tx;
            sc.CommandText = "SELECT SensorCode FROM SensorDevices WHERE Id=@id;";
            sc.Parameters.AddWithValue("@id", sensorId);
            var codeObj = await sc.ExecuteScalarAsync(ct);
            if (codeObj is null) return (false, 404, "Sensor not found.", null);

            var now = DateTime.UtcNow;
            var offset = Math.Round(req.OffsetC, 3);
            var tech = req.Technician.Trim();
            var notes = req.Notes?.Trim() ?? "";
            await using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO SensorCalibrations(SensorId,OffsetC,Technician,Notes,CalibratedAtUtc) VALUES(@s,@o,@t,@n,@dt); SELECT last_insert_rowid();";
            ins.Parameters.AddWithValue("@s", sensorId); ins.Parameters.AddWithValue("@o", offset);
            ins.Parameters.AddWithValue("@t", tech); ins.Parameters.AddWithValue("@n", notes); ins.Parameters.AddWithValue("@dt", now.ToString("O"));
            int id = Convert.ToInt32(await ins.ExecuteScalarAsync(ct));

            await using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = "UPDATE SensorDevices SET LastCalibratedUtc=@dt WHERE Id=@id;";
            upd.Parameters.AddWithValue("@dt", now.ToString("O")); upd.Parameters.AddWithValue("@id", sensorId);
            await upd.ExecuteNonQueryAsync(ct);

            await InsertAuditAsync(conn, tx, "SensorDevice", sensorId.ToString(), "SensorCalibrated", tech, string.Create(CultureInfo.InvariantCulture, $"Calibrated sensor {codeObj} with offset {offset:+0.000;-0.000;0.000}C."), ct);
            await tx.CommitAsync(ct);
            return (true, 201, null, new CalibrationView(id, sensorId, offset, tech, notes, now));
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 19 or 5)
        {
            return (false, 409, "Conflict while recording calibration due to a concurrent write.", null);
        }
        finally { _writeLock.Release(); }
    }

    public async Task<List<AuditView>> GetAuditLogsAsync(int limit = 100, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 500);
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, EntityType, EntityId, Action, Actor, Summary, CreatedAtUtc FROM AuditLogs ORDER BY CreatedAtUtc DESC, Id DESC LIMIT @l;";
        cmd.Parameters.AddWithValue("@l", limit);
        var list = new List<AuditView>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new AuditView(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), ParseUtc(r.GetString(6))));
        }
        return list;
    }

    public async Task<ReportView?> GetBatchReportAsync(int batchId, CancellationToken ct = default)
    {
        var d = await GetBatchDetailAsync(batchId, ct);
        if (d is null) return null;
        var temps = d.Readings.Select(x => x.TemperatureC).ToList();
        return new ReportView(
            d.BatchCode, d.VaccineName, d.Manufacturer, d.ZoneCode, d.Status, d.RowVersion, d.VialCount,
            d.Readings.Count, d.Readings.Count(x => x.IsOutOfRange),
            temps.Count > 0 ? temps.Min() : null, temps.Count > 0 ? temps.Max() : null,
            temps.Count > 0 ? Math.Round(temps.Average(), 2) : null, DateTime.UtcNow);
    }

    private static async Task InsertAuditAsync(SqliteConnection conn, SqliteTransaction tx, string type, string entityId, string action, string actor, string summary, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO AuditLogs(EntityType,EntityId,Action,Actor,Summary,CreatedAtUtc) VALUES(@t,@e,@a,@ac,@s,@dt);";
        cmd.Parameters.AddWithValue("@t", type); cmd.Parameters.AddWithValue("@e", entityId);
        cmd.Parameters.AddWithValue("@a", action); cmd.Parameters.AddWithValue("@ac", actor);
        cmd.Parameters.AddWithValue("@s", summary); cmd.Parameters.AddWithValue("@dt", DateTime.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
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

}
