using System.Globalization;
using Microsoft.Data.Sqlite;

namespace ColdChainPulse.Alt.Infrastructure;

public static class SqliteSchemaAndSeed
{
    public static async Task EnsureReadyAsync(string connectionString, int seed = 42)
    {
        await using var conn = new SqliteConnection(connectionString);
        await conn.OpenAsync();

        await using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;";
            await pragma.ExecuteNonQueryAsync();
        }

        const string ddl = """
        CREATE TABLE IF NOT EXISTS StorageZones (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            Code TEXT NOT NULL UNIQUE,
            Name TEXT NOT NULL,
            TierLabel TEXT NOT NULL,
            NormalMinC REAL NOT NULL,
            NormalMaxC REAL NOT NULL,
            WarningOffsetC REAL NOT NULL DEFAULT 2.0,
            CriticalOffsetC REAL NOT NULL DEFAULT 5.0,
            MaxCapacityVials INTEGER NOT NULL,
            SilenceStartUtc TEXT NULL,
            SilenceEndUtc TEXT NULL,
            SilenceReason TEXT NULL
        );
        CREATE TABLE IF NOT EXISTS SensorDevices (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            SensorCode TEXT NOT NULL UNIQUE,
            Model TEXT NOT NULL,
            ZoneId INTEGER NOT NULL REFERENCES StorageZones(Id),
            Status TEXT NOT NULL,
            LastCalibratedUtc TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS SensorCalibrations (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            SensorId INTEGER NOT NULL REFERENCES SensorDevices(Id) ON DELETE CASCADE,
            OffsetC REAL NOT NULL,
            Technician TEXT NOT NULL,
            Notes TEXT NOT NULL,
            CalibratedAtUtc TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS VaccineBatches (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            BatchCode TEXT NOT NULL UNIQUE,
            VaccineName TEXT NOT NULL,
            Manufacturer TEXT NOT NULL,
            ZoneId INTEGER NOT NULL REFERENCES StorageZones(Id),
            VialCount INTEGER NOT NULL,
            Status TEXT NOT NULL,
            RowVersion INTEGER NOT NULL DEFAULT 1,
            FreezeRequestedBy TEXT NULL,
            FreezeReason TEXT NULL,
            FreezeRequestedAtUtc TEXT NULL,
            FreezeApprovedBy TEXT NULL,
            FreezeApprovedAtUtc TEXT NULL,
            UnfreezeRequestedBy TEXT NULL,
            UnfreezeReason TEXT NULL,
            UnfreezeRequestedAtUtc TEXT NULL,
            UnfreezeApprovedBy TEXT NULL,
            UnfreezeApprovedAtUtc TEXT NULL,
            ExpiryDateUtc TEXT NOT NULL,
            CreatedAtUtc TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS TemperatureReadings (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            BatchId INTEGER NOT NULL REFERENCES VaccineBatches(Id) ON DELETE CASCADE,
            SensorId INTEGER NOT NULL REFERENCES SensorDevices(Id),
            TemperatureC REAL NOT NULL,
            HumidityPct REAL NOT NULL,
            Inspector TEXT NOT NULL,
            Notes TEXT NOT NULL,
            RecordedAtUtc TEXT NOT NULL,
            IsOutOfRange INTEGER NOT NULL,
            Severity TEXT NOT NULL,
            RecordedWhileFrozen INTEGER NOT NULL DEFAULT 0,
            IsAcknowledged INTEGER NOT NULL DEFAULT 0,
            AcknowledgedBy TEXT NULL,
            AcknowledgedAtUtc TEXT NULL
        );
        CREATE TABLE IF NOT EXISTS AlertRecords (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            BatchId INTEGER NOT NULL REFERENCES VaccineBatches(Id) ON DELETE CASCADE,
            ZoneId INTEGER NOT NULL REFERENCES StorageZones(Id),
            ReadingId INTEGER NOT NULL REFERENCES TemperatureReadings(Id) ON DELETE CASCADE,
            Severity TEXT NOT NULL,
            TemperatureC REAL NOT NULL,
            EscalatedFromConsecutiveWarning INTEGER NOT NULL,
            SuppressedBySilence INTEGER NOT NULL,
            SilenceBypassed INTEGER NOT NULL,
            IsActive INTEGER NOT NULL,
            Message TEXT NOT NULL,
            TriggeredAtUtc TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS BatchTransferRecords (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            BatchId INTEGER NOT NULL REFERENCES VaccineBatches(Id) ON DELETE CASCADE,
            FromZoneId INTEGER NOT NULL,
            FromZoneCode TEXT NOT NULL,
            ToZoneId INTEGER NOT NULL,
            ToZoneCode TEXT NOT NULL,
            VialCount INTEGER NOT NULL,
            OperatorId TEXT NOT NULL,
            Reason TEXT NOT NULL,
            ResultingRowVersion INTEGER NOT NULL,
            TransferredAtUtc TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS ImportJobs (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            IdempotencyKey TEXT NOT NULL UNIQUE,
            ContentHash TEXT NOT NULL,
            OperatorId TEXT NOT NULL,
            TotalRows INTEGER NOT NULL,
            ImportedRows INTEGER NOT NULL,
            FailedRows INTEGER NOT NULL,
            AlertsGenerated INTEGER NOT NULL,
            SuppressedAlerts INTEGER NOT NULL,
            ErrorsJson TEXT NOT NULL,
            CreatedAtUtc TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS AuditLogs (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            EntityType TEXT NOT NULL,
            EntityId TEXT NOT NULL,
            Action TEXT NOT NULL,
            Actor TEXT NOT NULL,
            Summary TEXT NOT NULL,
            CreatedAtUtc TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS IX_TemperatureReadings_BatchId_RecordedAtUtc ON TemperatureReadings(BatchId, RecordedAtUtc);
        CREATE INDEX IF NOT EXISTS IX_AlertRecords_ZoneId_IsActive_Severity ON AlertRecords(ZoneId, IsActive, Severity);
        CREATE INDEX IF NOT EXISTS IX_BatchTransferRecords_BatchId_TransferredAtUtc ON BatchTransferRecords(BatchId, TransferredAtUtc);
        CREATE INDEX IF NOT EXISTS IX_AuditLogs_CreatedAtUtc ON AuditLogs(CreatedAtUtc);
        """;

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = ddl;
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var check = conn.CreateCommand())
        {
            check.CommandText = "SELECT COUNT(*) FROM StorageZones;";
            var cnt = Convert.ToInt32(await check.ExecuteScalarAsync());
            if (cnt > 0) return;
        }

        await using var tx = await conn.BeginTransactionAsync();
        var rng = new Random(seed);
        var baseUtc = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

        var zoneSpecs = new[]
        {
            ("Z-ULTRA", "Ultra-Low Vault A", "UltraLow", -80.0, -60.0, 5000),
            ("Z-FROZEN", "Deep Freezer Bay B", "Frozen", -25.0, -15.0, 8000),
            ("Z-CHILL", "Refrigerated Hall C", "Chilled", 2.0, 8.0, 10000)
        };
        var zoneIds = new List<int>();
        foreach (var z in zoneSpecs)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = (SqliteTransaction)tx;
            cmd.CommandText = "INSERT INTO StorageZones(Code,Name,TierLabel,NormalMinC,NormalMaxC,WarningOffsetC,CriticalOffsetC,MaxCapacityVials) VALUES(@c,@n,@t,@min,@max,2.0,5.0,@cap); SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("@c", z.Item1);
            cmd.Parameters.AddWithValue("@n", z.Item2);
            cmd.Parameters.AddWithValue("@t", z.Item3);
            cmd.Parameters.AddWithValue("@min", z.Item4);
            cmd.Parameters.AddWithValue("@max", z.Item5);
            cmd.Parameters.AddWithValue("@cap", z.Item6);
            zoneIds.Add(Convert.ToInt32(await cmd.ExecuteScalarAsync()));
        }

        var sensorSpecs = new[]
        {
            ("SEN-UL-01", "CryoProbe-X80", 0, -10), ("SEN-UL-02", "CryoProbe-X80", 0, -12),
            ("SEN-FR-01", "FrostGuard-F20", 1, -8), ("SEN-FR-02", "FrostGuard-F20", 1, -15), ("SEN-FR-03", "FrostGuard-F20", 1, -5),
            ("SEN-CH-01", "ThermoSense-C4", 2, -6), ("SEN-CH-02", "ThermoSense-C4", 2, -9), ("SEN-CH-03", "ThermoSense-C4", 2, -3)
        };
        var sensorIdsByZone = new Dictionary<int, List<int>> { [zoneIds[0]] = new(), [zoneIds[1]] = new(), [zoneIds[2]] = new() };
        foreach (var s in sensorSpecs)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = (SqliteTransaction)tx;
            cmd.CommandText = "INSERT INTO SensorDevices(SensorCode,Model,ZoneId,Status,LastCalibratedUtc) VALUES(@c,@m,@z,'Online',@lc); SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("@c", s.Item1);
            cmd.Parameters.AddWithValue("@m", s.Item2);
            cmd.Parameters.AddWithValue("@z", zoneIds[s.Item3]);
            cmd.Parameters.AddWithValue("@lc", baseUtc.AddDays(s.Item4).ToString("O"));
            sensorIdsByZone[zoneIds[s.Item3]].Add(Convert.ToInt32(await cmd.ExecuteScalarAsync()));
        }

        var manufacturers = new[] { "NordicBio Labs", "Helios Vax", "Veridian Pharma" };
        var vaccineNames = new[]
        {
            "mRNA-RespVax", "mRNA-FluShield", "mRNA-NeuroGuard", "mRNA-CardioImm",
            "ViralVec-A1", "ViralVec-B2", "FrozenImm-X", "FrozenImm-Y",
            "Subunit-C4", "Subunit-D8", "InactVax-K2", "InactVax-M5"
        };
        var vialCounts = new[] { 600, 800, 500, 700, 1200, 900, 1100, 850, 1500, 1200, 1000, 950 };
        var inspectors = new[] { "op-lin", "op-chen", "op-park", "op-sato" };

        for (int i = 0; i < 12; i++)
        {
            int zIdx = i / 4;
            int zId = zoneIds[zIdx];
            string bCode = $"VAC-2026-{i + 1:D3}";
            await using var bcmd = conn.CreateCommand();
            bcmd.Transaction = (SqliteTransaction)tx;
            bcmd.CommandText = "INSERT INTO VaccineBatches(BatchCode,VaccineName,Manufacturer,ZoneId,VialCount,Status,RowVersion,ExpiryDateUtc,CreatedAtUtc) VALUES(@bc,@vn,@mf,@z,@vc,'Active',1,@exp,@cr); SELECT last_insert_rowid();";
            bcmd.Parameters.AddWithValue("@bc", bCode);
            bcmd.Parameters.AddWithValue("@vn", vaccineNames[i]);
            bcmd.Parameters.AddWithValue("@mf", manufacturers[i % manufacturers.Length]);
            bcmd.Parameters.AddWithValue("@z", zId);
            bcmd.Parameters.AddWithValue("@vc", vialCounts[i]);
            bcmd.Parameters.AddWithValue("@exp", baseUtc.AddDays(180 + i * 15).ToString("O"));
            bcmd.Parameters.AddWithValue("@cr", baseUtc.AddHours(i * 2).ToString("O"));
            int bId = Convert.ToInt32(await bcmd.ExecuteScalarAsync());

            var zSensors = sensorIdsByZone[zId];
            var zSpec = zoneSpecs[zIdx];
            for (int r = 0; r < 3; r++)
            {
                int sId = zSensors[(i + r) % zSensors.Count];
                double mid = (zSpec.Item4 + zSpec.Item5) / 2.0;
                double temp = Math.Round(mid + (rng.NextDouble() - 0.5) * 2.0, 2);
                bool oor = false;
                string sev = "Normal";
                if (i == 2 && r == 2) { temp = Math.Round(zSpec.Item5 + 3.5, 2); oor = true; sev = "Warning"; }
                else if (i == 9 && r == 2) { temp = Math.Round(zSpec.Item5 + 2.2, 2); oor = true; sev = "Warning"; }

                var recUtc = baseUtc.AddHours(24 + i * 3 + r * 4).ToString("O");
                await using var rcmd = conn.CreateCommand();
                rcmd.Transaction = (SqliteTransaction)tx;
                rcmd.CommandText = "INSERT INTO TemperatureReadings(BatchId,SensorId,TemperatureC,HumidityPct,Inspector,Notes,RecordedAtUtc,IsOutOfRange,Severity,RecordedWhileFrozen,IsAcknowledged) VALUES(@b,@s,@t,@h,@ins,@nt,@dt,@oor,@sev,0,0); SELECT last_insert_rowid();";
                rcmd.Parameters.AddWithValue("@b", bId);
                rcmd.Parameters.AddWithValue("@s", sId);
                rcmd.Parameters.AddWithValue("@t", temp);
                rcmd.Parameters.AddWithValue("@h", Math.Round(35.0 + rng.NextDouble() * 15.0, 1));
                rcmd.Parameters.AddWithValue("@ins", inspectors[(i + r) % inspectors.Length]);
                rcmd.Parameters.AddWithValue("@nt", oor ? "Door seal check scheduled" : "Routine shift check");
                rcmd.Parameters.AddWithValue("@dt", recUtc);
                rcmd.Parameters.AddWithValue("@oor", oor ? 1 : 0);
                rcmd.Parameters.AddWithValue("@sev", sev);
                int rId = Convert.ToInt32(await rcmd.ExecuteScalarAsync());

                if (oor)
                {
                    await using var acmd = conn.CreateCommand();
                    acmd.Transaction = (SqliteTransaction)tx;
                    acmd.CommandText = "INSERT INTO AlertRecords(BatchId,ZoneId,ReadingId,Severity,TemperatureC,EscalatedFromConsecutiveWarning,SuppressedBySilence,SilenceBypassed,IsActive,Message,TriggeredAtUtc) VALUES(@b,@z,@r,@sev,@t,0,0,0,1,@msg,@dt);";
                    acmd.Parameters.AddWithValue("@b", bId);
                    acmd.Parameters.AddWithValue("@z", zId);
                    acmd.Parameters.AddWithValue("@r", rId);
                    acmd.Parameters.AddWithValue("@sev", sev);
                    acmd.Parameters.AddWithValue("@t", temp);
                    acmd.Parameters.AddWithValue("@msg", string.Create(CultureInfo.InvariantCulture, $"Seeded {sev} excursion on {bCode}: {temp:F2}C"));
                    acmd.Parameters.AddWithValue("@dt", recUtc);
                    await acmd.ExecuteNonQueryAsync();
                }
            }
        }

        await using (var ac = conn.CreateCommand())
        {
            ac.Transaction = (SqliteTransaction)tx;
            ac.CommandText = "INSERT INTO AuditLogs(EntityType,EntityId,Action,Actor,Summary,CreatedAtUtc) VALUES('System','SEED','SeedInitialized','system',@sum,@dt);";
            ac.Parameters.AddWithValue("@sum", $"Initialized alt ADO.NET cold-chain dataset (SEED={seed}).");
            ac.Parameters.AddWithValue("@dt", baseUtc.ToString("O"));
            await ac.ExecuteNonQueryAsync();
        }

        await tx.CommitAsync();
    }
}
