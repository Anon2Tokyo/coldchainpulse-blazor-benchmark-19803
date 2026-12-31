using System.Globalization;
using ColdChainPulse.Web.Domain;
using Microsoft.EntityFrameworkCore;

namespace ColdChainPulse.Web.Data;

public static class SeedData
{
    public static async Task InitializeAsync(ColdChainDbContext db, int seed = 42)
    {
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;");

        if (await db.StorageZones.AnyAsync())
        {
            return;
        }

        var rng = new Random(seed);
        var baseUtc = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

        var zones = new List<StorageZone>
        {
            new() { Code = "Z-ULTRA", Name = "Ultra-Low Vault A", TierLabel = "UltraLow", NormalMinC = -80.0, NormalMaxC = -60.0, WarningOffsetC = 2.0, CriticalOffsetC = 5.0, MaxCapacityVials = 5000 },
            new() { Code = "Z-FROZEN", Name = "Deep Freezer Bay B", TierLabel = "Frozen", NormalMinC = -25.0, NormalMaxC = -15.0, WarningOffsetC = 2.0, CriticalOffsetC = 5.0, MaxCapacityVials = 8000 },
            new() { Code = "Z-CHILL", Name = "Refrigerated Hall C", TierLabel = "Chilled", NormalMinC = 2.0, NormalMaxC = 8.0, WarningOffsetC = 2.0, CriticalOffsetC = 5.0, MaxCapacityVials = 10000 }
        };
        db.StorageZones.AddRange(zones);
        await db.SaveChangesAsync();

        var sensors = new List<SensorDevice>
        {
            new() { SensorCode = "SEN-UL-01", Model = "CryoProbe-X80", ZoneId = zones[0].Id, Status = "Online", LastCalibratedUtc = baseUtc.AddDays(-10) },
            new() { SensorCode = "SEN-UL-02", Model = "CryoProbe-X80", ZoneId = zones[0].Id, Status = "Online", LastCalibratedUtc = baseUtc.AddDays(-12) },
            new() { SensorCode = "SEN-FR-01", Model = "FrostGuard-F20", ZoneId = zones[1].Id, Status = "Online", LastCalibratedUtc = baseUtc.AddDays(-8) },
            new() { SensorCode = "SEN-FR-02", Model = "FrostGuard-F20", ZoneId = zones[1].Id, Status = "Online", LastCalibratedUtc = baseUtc.AddDays(-15) },
            new() { SensorCode = "SEN-FR-03", Model = "FrostGuard-F20", ZoneId = zones[1].Id, Status = "Online", LastCalibratedUtc = baseUtc.AddDays(-5) },
            new() { SensorCode = "SEN-CH-01", Model = "ThermoSense-C4", ZoneId = zones[2].Id, Status = "Online", LastCalibratedUtc = baseUtc.AddDays(-6) },
            new() { SensorCode = "SEN-CH-02", Model = "ThermoSense-C4", ZoneId = zones[2].Id, Status = "Online", LastCalibratedUtc = baseUtc.AddDays(-9) },
            new() { SensorCode = "SEN-CH-03", Model = "ThermoSense-C4", ZoneId = zones[2].Id, Status = "Online", LastCalibratedUtc = baseUtc.AddDays(-3) }
        };
        db.SensorDevices.AddRange(sensors);
        await db.SaveChangesAsync();

        var manufacturers = new[] { "NordicBio Labs", "Helios Vax", "Veridian Pharma" };
        var vaccineNames = new[]
        {
            "mRNA-RespVax", "mRNA-FluShield", "mRNA-NeuroGuard", "mRNA-CardioImm",
            "ViralVec-A1", "ViralVec-B2", "FrozenImm-X", "FrozenImm-Y",
            "Subunit-C4", "Subunit-D8", "InactVax-K2", "InactVax-M5"
        };
        var vialCounts = new[] { 600, 800, 500, 700, 1200, 900, 1100, 850, 1500, 1200, 1000, 950 };

        var batches = new List<VaccineBatch>();
        for (int i = 0; i < 12; i++)
        {
            var zoneIdx = i / 4;
            batches.Add(new VaccineBatch
            {
                BatchCode = $"VAC-2026-{i + 1:D3}",
                VaccineName = vaccineNames[i],
                Manufacturer = manufacturers[i % manufacturers.Length],
                ZoneId = zones[zoneIdx].Id,
                VialCount = vialCounts[i],
                Status = "Active",
                RowVersion = 1,
                ExpiryDateUtc = baseUtc.AddDays(180 + i * 15),
                CreatedAtUtc = baseUtc.AddHours(i * 2)
            });
        }
        db.VaccineBatches.AddRange(batches);
        await db.SaveChangesAsync();

        var inspectors = new[] { "op-lin", "op-chen", "op-park", "op-sato" };
        var readings = new List<TemperatureReading>();
        for (int i = 0; i < batches.Count; i++)
        {
            var batch = batches[i];
            var zone = zones.First(z => z.Id == batch.ZoneId);
            var zoneSensors = sensors.Where(s => s.ZoneId == zone.Id).ToList();
            for (int r = 0; r < 3; r++)
            {
                var sensor = zoneSensors[(i + r) % zoneSensors.Count];
                double mid = (zone.NormalMinC + zone.NormalMaxC) / 2.0;
                double temp = Math.Round(mid + (rng.NextDouble() - 0.5) * 2.0, 2);
                bool outOfRange = false;
                string severity = "Normal";
                if (i == 2 && r == 2)
                {
                    temp = Math.Round(zone.NormalMaxC + 3.5, 2);
                    outOfRange = true;
                    severity = "Warning";
                }
                else if (i == 9 && r == 2)
                {
                    temp = Math.Round(zone.NormalMaxC + 2.2, 2);
                    outOfRange = true;
                    severity = "Warning";
                }

                readings.Add(new TemperatureReading
                {
                    BatchId = batch.Id,
                    SensorId = sensor.Id,
                    TemperatureC = temp,
                    HumidityPct = Math.Round(35.0 + rng.NextDouble() * 15.0, 1),
                    Inspector = inspectors[(i + r) % inspectors.Length],
                    Notes = outOfRange ? "Door seal check scheduled" : "Routine shift check",
                    RecordedAtUtc = baseUtc.AddHours(24 + i * 3 + r * 4),
                    IsOutOfRange = outOfRange,
                    Severity = severity,
                    IsAcknowledged = false
                });
            }
        }
        db.TemperatureReadings.AddRange(readings);
        await db.SaveChangesAsync();

        foreach (var r in readings.Where(x => x.IsOutOfRange))
        {
            var batch = batches.First(b => b.Id == r.BatchId);
            db.AlertRecords.Add(new AlertRecord
            {
                BatchId = batch.Id,
                ZoneId = batch.ZoneId,
                ReadingId = r.Id,
                Severity = r.Severity,
                TemperatureC = r.TemperatureC,
                EscalatedFromConsecutiveWarning = false,
                SuppressedBySilence = false,
                SilenceBypassed = false,
                IsActive = true,
                Message = string.Create(CultureInfo.InvariantCulture, $"Seeded {r.Severity} excursion on {batch.BatchCode}: {r.TemperatureC:F2}C"),
                TriggeredAtUtc = r.RecordedAtUtc
            });
        }

        db.AuditLogs.Add(new AuditLog
        {
            EntityType = "System",
            EntityId = "SEED",
            Action = "SeedInitialized",
            Actor = "system",
            Summary = $"Initialized deterministic cold-chain dataset (SEED={seed}, 3 zones, 8 sensors, 12 batches, 36 readings).",
            CreatedAtUtc = baseUtc
        });

        await db.SaveChangesAsync();
    }
}
