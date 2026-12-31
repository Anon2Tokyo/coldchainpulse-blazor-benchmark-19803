using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Xunit;

namespace ColdChainPulse.Verifier.Tests;

public sealed class BlackBoxVerificationTests : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public BlackBoxVerificationTests()
    {
        _baseUrl = (Environment.GetEnvironmentVariable("VERIFY_BASE_URL") ?? "http://127.0.0.1:5088").TrimEnd('/');
        _http = new HttpClient { BaseAddress = new Uri(_baseUrl), Timeout = TimeSpan.FromSeconds(15) };
    }

    public void Dispose() => _http.Dispose();

    private static string UniqueSuffix() => Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    private async Task<JsonElement> GetJsonAsync(string url)
    {
        var resp = await _http.GetAsync(url);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, $"GET {url} failed ({resp.StatusCode}): {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> PostJsonAsync(string url, object payload, Dictionary<string, string>? headers = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(payload)
        };
        if (headers is not null)
        {
            foreach (var kv in headers) req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        }
        var resp = await _http.SendAsync(req);
        var txt = await resp.Content.ReadAsStringAsync();
        JsonElement elem = string.IsNullOrWhiteSpace(txt)
            ? JsonDocument.Parse("{}").RootElement.Clone()
            : JsonDocument.Parse(txt).RootElement.Clone();
        return (resp.StatusCode, elem);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> PutJsonAsync(string url, object payload)
    {
        var resp = await _http.PutAsJsonAsync(url, payload);
        var txt = await resp.Content.ReadAsStringAsync();
        JsonElement elem = string.IsNullOrWhiteSpace(txt)
            ? JsonDocument.Parse("{}").RootElement.Clone()
            : JsonDocument.Parse(txt).RootElement.Clone();
        return (resp.StatusCode, elem);
    }

    private async Task<int> CreateFreshBatchAsync(int zoneId, int vials = 300)
    {
        var code = $"VAC-BB-{UniqueSuffix()}";
        var (status, body) = await PostJsonAsync("/api/batches", new
        {
            batchCode = code,
            vaccineName = $"TestVax-{UniqueSuffix()}",
            manufacturer = "Veridian Pharma",
            zoneId,
            vialCount = vials,
            expiryDateUtc = DateTime.UtcNow.AddDays(200),
            operatorId = "verifier-bot"
        });
        Assert.Equal(HttpStatusCode.Created, status);
        return body.GetProperty("id").GetInt32();
    }

    [Fact]
    public async Task T01_Legacy14Features_HealthSeedAndReadEndpoints_Preserved()
    {
        var health = await GetJsonAsync("/healthz");
        Assert.Equal("healthy", health.GetProperty("status").GetString());

        var zones = await GetJsonAsync("/api/zones");
        Assert.True(zones.GetArrayLength() >= 3);

        var zone1 = await GetJsonAsync("/api/zones/1");
        Assert.Equal("Z-ULTRA", zone1.GetProperty("code").GetString());

        var sensors = await GetJsonAsync("/api/sensors");
        Assert.True(sensors.GetArrayLength() >= 8);

        var batches = await GetJsonAsync("/api/batches");
        Assert.True(batches.GetArrayLength() >= 12);

        var inspections = await GetJsonAsync("/api/inspections?page=1&pageSize=10");
        Assert.True(inspections.GetProperty("totalCount").GetInt32() >= 36);
        Assert.Equal(10, inspections.GetProperty("items").GetArrayLength());

        var summary = await GetJsonAsync("/api/dashboard/summary");
        Assert.True(summary.GetProperty("totalZones").GetInt32() >= 3);
        Assert.True(summary.GetProperty("totalBatches").GetInt32() >= 12);

        var logs = await GetJsonAsync("/api/audit-logs?limit=20");
        Assert.True(logs.GetArrayLength() >= 1);
    }

    [Fact]
    public async Task T02_LegacyBatchCreateDuplicateGuardAndQualityReport_Preserved()
    {
        var code = $"VAC-DUP-{UniqueSuffix()}";
        var payload = new
        {
            batchCode = code,
            vaccineName = "LegacyCheckVax",
            manufacturer = "NordicBio Labs",
            zoneId = 3,
            vialCount = 150,
            expiryDateUtc = DateTime.UtcNow.AddDays(120),
            operatorId = "op-legacy"
        };

        var (s1, b1) = await PostJsonAsync("/api/batches", payload);
        Assert.Equal(HttpStatusCode.Created, s1);
        int id = b1.GetProperty("id").GetInt32();

        var (s2, _) = await PostJsonAsync("/api/batches", payload);
        Assert.Equal(HttpStatusCode.Conflict, s2);

        var report = await GetJsonAsync($"/api/batches/{id}/report");
        Assert.Equal(code, report.GetProperty("batchCode").GetString());
        Assert.Equal(150, report.GetProperty("vialCount").GetInt32());
    }

    [Fact]
    public async Task T03_LegacyReadingAckAndSensorCalibration_Preserved()
    {
        int batchId = await CreateFreshBatchAsync(3, 120);
        var (rs, rb) = await PostJsonAsync($"/api/batches/{batchId}/readings", new
        {
            sensorId = 6,
            temperatureC = 10.2,
            humidityPct = 44.5,
            inspector = "op-lin",
            notes = "Door opened briefly"
        });
        Assert.Equal(HttpStatusCode.Created, rs);
        int readingId = rb.GetProperty("id").GetInt32();
        Assert.True(rb.GetProperty("isOutOfRange").GetBoolean());

        var (acks, ackb) = await PostJsonAsync($"/api/readings/{readingId}/ack", new
        {
            operatorId = "op-qa",
            notes = "Verified recovery"
        });
        Assert.Equal(HttpStatusCode.OK, acks);
        Assert.True(ackb.GetProperty("isAcknowledged").GetBoolean());
        Assert.Equal("op-qa", ackb.GetProperty("acknowledgedBy").GetString());

        var (cs, cb) = await PostJsonAsync("/api/sensors/1/calibrations", new
        {
            offsetC = 0.08,
            technician = "tech-verify",
            notes = "Annual NIST traceable check"
        });
        Assert.Equal(HttpStatusCode.Created, cs);
        Assert.Equal("tech-verify", cb.GetProperty("technician").GetString());
    }

    [Fact]
    public async Task T04_R1_TieredAlertsAndConsecutiveWarningEscalation()
    {
        // Zone 3 (Z-CHILL): Normal 2..8 C, CriticalOffset 5 C (Critical > 13 or < -3)
        int batchId = await CreateFreshBatchAsync(3, 100);
        var t0 = DateTime.UtcNow.AddMinutes(-30);

        // 1) Normal reading -> Normal, no alert
        var (s1, r1) = await PostJsonAsync($"/api/batches/{batchId}/readings", new
        {
            sensorId = 6, temperatureC = 5.2, humidityPct = 42.0, inspector = "op-r1",
            notes = "Normal baseline", recordedAtUtc = t0
        });
        Assert.Equal(HttpStatusCode.Created, s1);
        Assert.Equal("Normal", r1.GetProperty("severity").GetString());

        // 2) First excursion within Warning band (9.8 C) -> Warning
        var (s2, r2) = await PostJsonAsync($"/api/batches/{batchId}/readings", new
        {
            sensorId = 6, temperatureC = 9.8, humidityPct = 45.0, inspector = "op-r1",
            notes = "First warning", recordedAtUtc = t0.AddMinutes(5)
        });
        Assert.Equal(HttpStatusCode.Created, s2);
        Assert.Equal("Warning", r2.GetProperty("severity").GetString());

        // 3) Second consecutive excursion in Warning band (10.1 C) -> Escalated to Critical!
        var (s3, r3) = await PostJsonAsync($"/api/batches/{batchId}/readings", new
        {
            sensorId = 6, temperatureC = 10.1, humidityPct = 46.0, inspector = "op-r1",
            notes = "Consecutive warning", recordedAtUtc = t0.AddMinutes(10)
        });
        Assert.Equal(HttpStatusCode.Created, s3);
        Assert.Equal("Critical", r3.GetProperty("severity").GetString());
        int escalatedReadingId = r3.GetProperty("id").GetInt32();

        var alerts = await GetJsonAsync("/api/alerts?zoneId=3&includeSuppressed=true");
        var matched = alerts.EnumerateArray().FirstOrDefault(a => a.GetProperty("readingId").GetInt32() == escalatedReadingId);
        Assert.NotEqual(JsonValueKind.Undefined, matched.ValueKind);
        Assert.Equal("Critical", matched.GetProperty("severity").GetString());
        Assert.True(matched.GetProperty("escalatedFromConsecutiveWarning").GetBoolean());
        Assert.True(matched.GetProperty("isActive").GetBoolean());
        var triggeredAt = matched.GetProperty("triggeredAtUtc").GetString();
        Assert.False(string.IsNullOrWhiteSpace(triggeredAt));
        Assert.EndsWith("Z", triggeredAt!, StringComparison.Ordinal);

        var inspCheck = await GetJsonAsync("/api/inspections?page=1&pageSize=5");
        foreach (var item in inspCheck.GetProperty("items").EnumerateArray())
        {
            var recordedAt = item.GetProperty("recordedAtUtc").GetString();
            Assert.False(string.IsNullOrWhiteSpace(recordedAt));
            Assert.EndsWith("Z", recordedAt!, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task T05_R1_SilenceWindowSuppressesWarningButBypassesCritical()
    {
        // Configure silence window on Zone 2 (Z-FROZEN: -25..-15 C, CriticalOffset 5 => Crit > -10 or < -30)
        var winStart = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        var winEnd = new DateTime(2026, 12, 20, 14, 0, 0, DateTimeKind.Utc);

        // Invalid window (end <= start) must be rejected 400
        var (badS, _) = await PutJsonAsync("/api/zones/2/silence-window", new
        {
            silenceStartUtc = winEnd, silenceEndUtc = winStart, reason = "Bad", operatorId = "op-maint"
        });
        Assert.Equal(HttpStatusCode.BadRequest, badS);

        var (okS, zoneDto) = await PutJsonAsync("/api/zones/2/silence-window", new
        {
            silenceStartUtc = winStart, silenceEndUtc = winEnd, reason = "Defrost maintenance", operatorId = "op-maint"
        });
        Assert.Equal(HttpStatusCode.OK, okS);
        Assert.Equal("Defrost maintenance", zoneDto.GetProperty("silenceReason").GetString());

        try
        {
            int batchId = await CreateFreshBatchAsync(2, 100);

            // Warning inside silence window (-13.0 C) using non-UTC +08:00 offset -> must normalize to UTC and suppress
            var nonUtcInside = new DateTimeOffset(winStart.AddHours(1), TimeSpan.Zero).ToOffset(TimeSpan.FromHours(8)).ToString("O");
            var (ws, wr) = await PostJsonAsync($"/api/batches/{batchId}/readings", new
            {
                sensorId = 3, temperatureC = -13.0, humidityPct = 40.0, inspector = "op-maint",
                notes = "Defrost warm blip (+08:00)", recordedAtUtc = nonUtcInside
            });
            Assert.Equal(HttpStatusCode.Created, ws);
            Assert.Equal("Warning", wr.GetProperty("severity").GetString());
            int warnReadingId = wr.GetProperty("id").GetInt32();

            // Direct Critical inside silence window (-5.0 C) -> MUST bypass silence window!
            var (cs, cr) = await PostJsonAsync($"/api/batches/{batchId}/readings", new
            {
                sensorId = 3, temperatureC = -5.0, humidityPct = 40.0, inspector = "op-maint",
                notes = "Compressor failure during defrost", recordedAtUtc = winStart.AddHours(2)
            });
            Assert.Equal(HttpStatusCode.Created, cs);
            Assert.Equal("Critical", cr.GetProperty("severity").GetString());
            int critReadingId = cr.GetProperty("id").GetInt32();

            var alerts = await GetJsonAsync("/api/alerts?zoneId=2&includeSuppressed=true");
            var warnAlert = alerts.EnumerateArray().First(a => a.GetProperty("readingId").GetInt32() == warnReadingId);
            Assert.True(warnAlert.GetProperty("suppressedBySilence").GetBoolean());
            Assert.False(warnAlert.GetProperty("isActive").GetBoolean());

            var critAlert = alerts.EnumerateArray().First(a => a.GetProperty("readingId").GetInt32() == critReadingId);
            Assert.False(critAlert.GetProperty("suppressedBySilence").GetBoolean());
            Assert.True(critAlert.GetProperty("silenceBypassed").GetBoolean());
            Assert.True(critAlert.GetProperty("isActive").GetBoolean());
        }
        finally
        {
            var (clrS, _) = await PutJsonAsync("/api/zones/2/silence-window", new
            {
                silenceStartUtc = (DateTime?)null, silenceEndUtc = (DateTime?)null, reason = (string?)null, operatorId = (string?)null
            });
            Assert.Equal(HttpStatusCode.OK, clrS);
        }
    }

    [Fact]
    public async Task T06_R2_DualControlFreezeUnfreezeAndSoDEnforcement()
    {
        int batchId = await CreateFreshBatchAsync(1, 150);

        // Illegal direct approve while Active -> 409
        var (illS, _) = await PostJsonAsync($"/api/batches/{batchId}/freeze-review", new
        {
            reviewerId = "op-bob", approve = true, notes = "Skip", expectedRowVersion = 1
        });
        Assert.Equal(HttpStatusCode.Conflict, illS);

        // Request freeze by op-alice -> FreezeRequested (v2)
        var (reqS, reqB) = await PostJsonAsync($"/api/batches/{batchId}/freeze-request", new
        {
            requestedBy = "op-alice", reason = "Excursion audit", expectedRowVersion = 1
        });
        Assert.Equal(HttpStatusCode.OK, reqS);
        Assert.Equal("FreezeRequested", reqB.GetProperty("status").GetString());
        Assert.Equal(2, reqB.GetProperty("rowVersion").GetInt32());

        // Same-operator self-approval AND self-rejection MUST fail with 409 Conflict (SoD)
        var (sodS, _) = await PostJsonAsync($"/api/batches/{batchId}/freeze-review", new
        {
            reviewerId = "OP-ALICE", approve = true, notes = "Self approve", expectedRowVersion = 2
        });
        Assert.Equal(HttpStatusCode.Conflict, sodS);
        var (sodRejS, _) = await PostJsonAsync($"/api/batches/{batchId}/freeze-review", new
        {
            reviewerId = " op-alice ", approve = false, notes = "Self reject", expectedRowVersion = 2
        });
        Assert.Equal(HttpStatusCode.Conflict, sodRejS);

        // Stale RowVersion MUST fail with 409 Conflict
        var (staleS, _) = await PostJsonAsync($"/api/batches/{batchId}/freeze-review", new
        {
            reviewerId = "op-bob", approve = true, notes = "Stale", expectedRowVersion = 1
        });
        Assert.Equal(HttpStatusCode.Conflict, staleS);

        // Second operator approves -> Frozen (v3)
        var (appS, appB) = await PostJsonAsync($"/api/batches/{batchId}/freeze-review", new
        {
            reviewerId = "op-bob", approve = true, notes = "Confirmed quarantine", expectedRowVersion = 2
        });
        Assert.Equal(HttpStatusCode.OK, appS);
        Assert.Equal("Frozen", appB.GetProperty("status").GetString());
        Assert.Equal(3, appB.GetProperty("rowVersion").GetInt32());

        // Request unfreeze by op-bob -> UnfreezeRequested (v4)
        var (urS, urB) = await PostJsonAsync($"/api/batches/{batchId}/unfreeze-request", new
        {
            requestedBy = "op-bob", reason = "QA lab potency passed", expectedRowVersion = 3
        });
        Assert.Equal(HttpStatusCode.OK, urS);
        Assert.Equal("UnfreezeRequested", urB.GetProperty("status").GetString());
        Assert.Equal(4, urB.GetProperty("rowVersion").GetInt32());

        // Same-operator unfreeze self-approval -> 409
        var (usodS, _) = await PostJsonAsync($"/api/batches/{batchId}/unfreeze-review", new
        {
            reviewerId = "op-bob", approve = true, notes = "Self unfreeze", expectedRowVersion = 4
        });
        Assert.Equal(HttpStatusCode.Conflict, usodS);

        // Different operator approves unfreeze -> Active (v5)
        var (uaS, uaB) = await PostJsonAsync($"/api/batches/{batchId}/unfreeze-review", new
        {
            reviewerId = "op-charlie", approve = true, notes = "Released", expectedRowVersion = 4
        });
        Assert.Equal(HttpStatusCode.OK, uaS);
        Assert.Equal("Active", uaB.GetProperty("status").GetString());
        Assert.Equal(5, uaB.GetProperty("rowVersion").GetInt32());
    }

    [Fact]
    public async Task T07_R2_OptimisticConcurrencyLock_ParallelRaceExactlyOneWins()
    {
        int batchId = await CreateFreshBatchAsync(3, 100);

        // Fire 8 concurrent freeze-requests with expectedRowVersion = 1
        var tasks = Enumerable.Range(0, 8).Select(i =>
            PostJsonAsync($"/api/batches/{batchId}/freeze-request", new
            {
                requestedBy = $"racer-{i}",
                reason = $"Concurrent race #{i}",
                expectedRowVersion = 1
            })).ToArray();

        var results = await Task.WhenAll(tasks);
        int okCount = results.Count(r => r.Status == HttpStatusCode.OK);
        int conflictCount = results.Count(r => r.Status == HttpStatusCode.Conflict);
        Assert.Equal(1, okCount);
        Assert.Equal(7, conflictCount);

        var detail = await GetJsonAsync($"/api/batches/{batchId}");
        Assert.Equal("FreezeRequested", detail.GetProperty("status").GetString());
        Assert.Equal(2, detail.GetProperty("rowVersion").GetInt32());

        // Fire 6 concurrent freeze-reviews by distinct reviewers with expectedRowVersion = 2
        var revTasks = Enumerable.Range(0, 6).Select(i =>
            PostJsonAsync($"/api/batches/{batchId}/freeze-review", new
            {
                reviewerId = $"reviewer-race-{i}",
                approve = true,
                notes = "Concurrent review",
                expectedRowVersion = 2
            })).ToArray();

        var revResults = await Task.WhenAll(revTasks);
        Assert.Equal(1, revResults.Count(r => r.Status == HttpStatusCode.OK));
        Assert.Equal(5, revResults.Count(r => r.Status == HttpStatusCode.Conflict));

        var afterRev = await GetJsonAsync($"/api/batches/{batchId}");
        Assert.Equal("Frozen", afterRev.GetProperty("status").GetString());
        Assert.Equal(3, afterRev.GetProperty("rowVersion").GetInt32());
    }

    [Fact]
    public async Task T08_R3_TransactionalZoneTransferAndTraceability()
    {
        int batchId = await CreateFreshBatchAsync(3, 250);
        var z3Before = await GetJsonAsync("/api/zones/3");
        var z2Before = await GetJsonAsync("/api/zones/2");
        int occ3Before = z3Before.GetProperty("occupiedVials").GetInt32();
        int occ2Before = z2Before.GetProperty("occupiedVials").GetInt32();

        // Same-zone transfer -> 400
        var (sameS, _) = await PostJsonAsync($"/api/batches/{batchId}/transfer", new
        {
            targetZoneId = 3, operatorId = "op-chen", reason = "No-op", expectedRowVersion = 1
        });
        Assert.Equal(HttpStatusCode.BadRequest, sameS);

        // Valid transfer 3 -> 2
        var (okS, tDto) = await PostJsonAsync($"/api/batches/{batchId}/transfer", new
        {
            targetZoneId = 2, operatorId = "op-chen", reason = "Rebalance", expectedRowVersion = 1
        });
        Assert.Equal(HttpStatusCode.OK, okS);
        Assert.Equal("Z-CHILL", tDto.GetProperty("fromZoneCode").GetString());
        Assert.Equal("Z-FROZEN", tDto.GetProperty("toZoneCode").GetString());
        Assert.Equal(2, tDto.GetProperty("resultingRowVersion").GetInt32());

        var z3After = await GetJsonAsync("/api/zones/3");
        var z2After = await GetJsonAsync("/api/zones/2");
        Assert.Equal(occ3Before - 250, z3After.GetProperty("occupiedVials").GetInt32());
        Assert.Equal(occ2Before + 250, z2After.GetProperty("occupiedVials").GetInt32());

        var transfers = await GetJsonAsync($"/api/batches/{batchId}/transfers");
        Assert.Equal(1, transfers.GetArrayLength());
        Assert.Equal("Z-FROZEN", transfers[0].GetProperty("toZoneCode").GetString());

        // Re-read transferred batch to confirm persisted zoneId and rowVersion
        var movedDetail = await GetJsonAsync($"/api/batches/{batchId}");
        Assert.Equal(2, movedDetail.GetProperty("zoneId").GetInt32());
        Assert.Equal(2, movedDetail.GetProperty("rowVersion").GetInt32());

        // Cross-zone consecutive-warning guard: Warning in Zone 3 -> transfer to Zone 2 -> single Warning in Zone 2 MUST stay Warning
        int streakBatchId = await CreateFreshBatchAsync(3, 50);
        var streakT0 = DateTime.UtcNow.AddMinutes(-10);
        var (w3s, w3b) = await PostJsonAsync($"/api/batches/{streakBatchId}/readings", new
        {
            sensorId = 6,
            temperatureC = 9.8,
            humidityPct = 42.0,
            inspector = "op-streak",
            notes = "Zone 3 warning before transfer",
            recordedAtUtc = streakT0
        });
        Assert.Equal(HttpStatusCode.Created, w3s);
        Assert.Equal("Warning", w3b.GetProperty("severity").GetString());

        var (stTrS, _) = await PostJsonAsync($"/api/batches/{streakBatchId}/transfer", new
        {
            targetZoneId = 2,
            operatorId = "op-streak",
            reason = "Reset warning streak across zones",
            expectedRowVersion = 1
        });
        Assert.Equal(HttpStatusCode.OK, stTrS);

        // Active alert created in Zone 3 MUST be atomically reassigned to destination Zone 2
        int warn3ReadingId = w3b.GetProperty("id").GetInt32();
        var movedAlertsZ2 = await GetJsonAsync("/api/alerts?zoneId=2&activeOnly=true");
        Assert.Contains(movedAlertsZ2.EnumerateArray(), a =>
            a.GetProperty("readingId").GetInt32() == warn3ReadingId && a.GetProperty("zoneId").GetInt32() == 2);
        var movedAlertsZ3 = await GetJsonAsync("/api/alerts?zoneId=3&activeOnly=true");
        Assert.DoesNotContain(movedAlertsZ3.EnumerateArray(), a =>
            a.GetProperty("readingId").GetInt32() == warn3ReadingId);

        var (w2s, w2b) = await PostJsonAsync($"/api/batches/{streakBatchId}/readings", new
        {
            sensorId = 3,
            temperatureC = -13.0,
            humidityPct = 42.0,
            inspector = "op-streak",
            notes = "First Zone 2 warning after transfer",
            recordedAtUtc = DateTime.UtcNow.AddSeconds(1)
        });
        Assert.Equal(HttpStatusCode.Created, w2s);
        Assert.Equal("Warning", w2b.GetProperty("severity").GetString());
    }

    [Fact]
    public async Task T09_R3_TransferGuards_FrozenAndOverCapacityRejected()
    {
        // 1) Frozen batch transfer MUST be rejected 409
        int batchId = await CreateFreshBatchAsync(3, 100);
        var (s1, _) = await PostJsonAsync($"/api/batches/{batchId}/freeze-request", new { requestedBy = "op-a", reason = "Lock", expectedRowVersion = 1 });
        Assert.Equal(HttpStatusCode.OK, s1);

        // Even FreezeRequested must not transfer
        var (sReqTr, _) = await PostJsonAsync($"/api/batches/{batchId}/transfer", new { targetZoneId = 2, operatorId = "op-c", reason = "Bypass?", expectedRowVersion = 2 });
        Assert.Equal(HttpStatusCode.Conflict, sReqTr);

        var (s2, _) = await PostJsonAsync($"/api/batches/{batchId}/freeze-review", new { reviewerId = "op-b", approve = true, notes = "Freeze", expectedRowVersion = 2 });
        Assert.Equal(HttpStatusCode.OK, s2);

        var (sFrzTr, _) = await PostJsonAsync($"/api/batches/{batchId}/transfer", new { targetZoneId = 2, operatorId = "op-c", reason = "Move frozen", expectedRowVersion = 3 });
        Assert.Equal(HttpStatusCode.Conflict, sFrzTr);

        var transfers = await GetJsonAsync($"/api/batches/{batchId}/transfers");
        Assert.Equal(0, transfers.GetArrayLength());

        // 2) Over-capacity transfer MUST be rejected 409 with zero state change
        var z1 = await GetJsonAsync("/api/zones/1");
        int remainingZ1 = z1.GetProperty("maxCapacityVials").GetInt32() - z1.GetProperty("occupiedVials").GetInt32();
        var z3 = await GetJsonAsync("/api/zones/3");
        int remainingZ3 = z3.GetProperty("maxCapacityVials").GetInt32() - z3.GetProperty("occupiedVials").GetInt32();

        // UnfreezeRequested MUST also reject transfer (409)
        var (sUnfReq, _) = await PostJsonAsync($"/api/batches/{batchId}/unfreeze-request", new { requestedBy = "op-a", reason = "Resume", expectedRowVersion = 3 });
        Assert.Equal(HttpStatusCode.OK, sUnfReq);
        var (sUnfTr, _) = await PostJsonAsync($"/api/batches/{batchId}/transfer", new { targetZoneId = 2, operatorId = "op-c", reason = "Move while UnfreezeRequested", expectedRowVersion = 4 });
        Assert.Equal(HttpStatusCode.Conflict, sUnfTr);

        // Stale expectedRowVersion on transfer MUST be rejected 409
        int staleBatchId = await CreateFreshBatchAsync(3, 50);
        var (sStaleTr, _) = await PostJsonAsync($"/api/batches/{staleBatchId}/transfer", new { targetZoneId = 2, operatorId = "op-c", reason = "Stale version", expectedRowVersion = 999 });
        Assert.Equal(HttpStatusCode.Conflict, sStaleTr);

        // Integer overflow on capacity guard MUST be rejected (409), never wrap around 32-bit int
        var (ovfCreateS, _) = await PostJsonAsync("/api/batches", new
        {
            batchCode = $"VAC-OVF-{UniqueSuffix()}",
            vaccineName = "OverflowProbe",
            manufacturer = "VerifyLab",
            zoneId = 1,
            vialCount = int.MaxValue,
            expiryDateUtc = DateTime.UtcNow.AddDays(180).ToString("O"),
            operatorId = "op-c"
        });
        Assert.Equal(HttpStatusCode.Conflict, ovfCreateS);

        int bigBatchId;
        int bigBatchVersion = 1;
        if (remainingZ3 >= remainingZ1 + 50 && remainingZ1 >= 0)
        {
            int bigVials = remainingZ1 + 1;
            bigBatchId = await CreateFreshBatchAsync(3, bigVials);
        }
        else
        {
            // Shared-DB re-run fallback: reuse an existing Active batch in Zone 3 exceeding remainingZ1
            var z3Batches = await GetJsonAsync("/api/batches?zoneId=3&status=Active");
            var candidate = z3Batches.EnumerateArray().FirstOrDefault(b => b.GetProperty("vialCount").GetInt32() > remainingZ1);
            Assert.True(candidate.ValueKind != JsonValueKind.Undefined, $"Cannot find or create overflow batch: remainingZ1={remainingZ1}, remainingZ3={remainingZ3}");
            bigBatchId = candidate.GetProperty("id").GetInt32();
            bigBatchVersion = candidate.GetProperty("rowVersion").GetInt32();
        }
        var (overS, _) = await PostJsonAsync($"/api/batches/{bigBatchId}/transfer", new
        {
            targetZoneId = 1, operatorId = "op-c", reason = "Overflow test", expectedRowVersion = bigBatchVersion
        });
        Assert.Equal(HttpStatusCode.Conflict, overS);

        var detail = await GetJsonAsync($"/api/batches/{bigBatchId}");
        Assert.Equal(3, detail.GetProperty("zoneId").GetInt32());
        Assert.Equal(bigBatchVersion, detail.GetProperty("rowVersion").GetInt32());

        // Concurrent transfer race on same active batch (expectedRowVersion=1): exactly 1 wins (200), 1 fails (409)
        int raceBatchId = await CreateFreshBatchAsync(3, 50);
        var trTask1 = PostJsonAsync($"/api/batches/{raceBatchId}/transfer", new { targetZoneId = 2, operatorId = "op-r1", reason = "Race 1", expectedRowVersion = 1 });
        var trTask2 = PostJsonAsync($"/api/batches/{raceBatchId}/transfer", new { targetZoneId = 1, operatorId = "op-r2", reason = "Race 2", expectedRowVersion = 1 });
        var trResults = await Task.WhenAll(trTask1, trTask2);
        Assert.Equal(1, trResults.Count(r => r.Status == HttpStatusCode.OK));
        Assert.Equal(1, trResults.Count(r => r.Status == HttpStatusCode.Conflict));
        var raceTransfers = await GetJsonAsync($"/api/batches/{raceBatchId}/transfers");
        Assert.Single(raceTransfers.EnumerateArray());
    }

    [Fact]
    public async Task T10_R4_CsvIdempotentImportReplayAndKeyConflict()
    {
        var key = $"idem-csv-{UniqueSuffix()}";
        var ts = DateTime.UtcNow.AddMinutes(-15).ToString("O");
        var csv = string.Join("\n", new[]
        {
            "batch_code,sensor_code,temperature_c,humidity_pct,recorded_at_utc,inspector",
            $"VAC-2026-009,SEN-CH-01,5.1,42.0,{ts},op-csv",
            $"VAC-2026-011,SEN-CH-02,15.5,48.0,{ts},op-csv",
            $"UNKNOWN-BATCH,SEN-CH-01,4.0,40.0,{ts},op-csv",
            $"VAC-2026-009,SEN-CH-01,999.0,40.0,{ts},op-csv"
        });

        var beforeSummary = await GetJsonAsync("/api/dashboard/summary");
        int beforeReadings = beforeSummary.GetProperty("totalReadings").GetInt32();

        var (s1, r1) = await PostJsonAsync("/api/imports/readings-csv", new { csvContent = csv, operatorId = "op-csv" },
            new Dictionary<string, string> { ["Idempotency-Key"] = key });
        Assert.Equal(HttpStatusCode.Created, s1);
        Assert.False(r1.GetProperty("idempotentReplay").GetBoolean());
        Assert.Equal(4, r1.GetProperty("totalRows").GetInt32());
        Assert.Equal(2, r1.GetProperty("importedRows").GetInt32());
        Assert.Equal(2, r1.GetProperty("failedRows").GetInt32());
        Assert.Equal(1, r1.GetProperty("alertsGenerated").GetInt32());

        var afterFirst = await GetJsonAsync("/api/dashboard/summary");
        Assert.Equal(beforeReadings + 2, afterFirst.GetProperty("totalReadings").GetInt32());

        // Exact replay -> 200 OK, idempotentReplay == true, ZERO additional readings!
        var (s2, r2) = await PostJsonAsync("/api/imports/readings-csv", new { csvContent = csv, operatorId = "op-csv" },
            new Dictionary<string, string> { ["Idempotency-Key"] = key });
        Assert.Equal(HttpStatusCode.OK, s2);
        Assert.True(r2.GetProperty("idempotentReplay").GetBoolean());
        Assert.Equal(r1.GetProperty("contentHash").GetString(), r2.GetProperty("contentHash").GetString());

        var afterReplay = await GetJsonAsync("/api/dashboard/summary");
        Assert.Equal(beforeReadings + 2, afterReplay.GetProperty("totalReadings").GetInt32());

        // Same key with DIFFERENT payload -> 409 Conflict
        var diffCsv = $"batch_code,sensor_code,temperature_c,humidity_pct,recorded_at_utc,inspector\nVAC-2026-009,SEN-CH-01,6.0,42.0,{ts},op-csv";
        var (s3, _) = await PostJsonAsync("/api/imports/readings-csv", new { csvContent = diffCsv, operatorId = "op-csv" },
            new Dictionary<string, string> { ["Idempotency-Key"] = key });
        Assert.Equal(HttpStatusCode.Conflict, s3);
    }

    [Fact]
    public async Task T11_R4_CsvImportCoupledWithSilenceWindowAndFrozenBatch()
    {
        // Create and freeze a batch in Zone 1 (Z-ULTRA: -80..-60 C, CriticalOffset 5 => Crit > -55)
        int frozenBatchId = await CreateFreshBatchAsync(1, 100);
        var bDetail = await GetJsonAsync($"/api/batches/{frozenBatchId}");
        var frozenCode = bDetail.GetProperty("batchCode").GetString()!;

        await PostJsonAsync($"/api/batches/{frozenBatchId}/freeze-request", new { requestedBy = "op-f1", reason = "Hold", expectedRowVersion = 1 });
        await PostJsonAsync($"/api/batches/{frozenBatchId}/freeze-review", new { reviewerId = "op-f2", approve = true, notes = "Frozen", expectedRowVersion = 2 });

        // Enable silence window on Zone 1
        var sStart = new DateTime(2026, 12, 22, 1, 0, 0, DateTimeKind.Utc);
        var sEnd = new DateTime(2026, 12, 22, 5, 0, 0, DateTimeKind.Utc);
        var (sws, _) = await PutJsonAsync("/api/zones/1/silence-window", new { silenceStartUtc = sStart, silenceEndUtc = sEnd, reason = "LN2 refill", operatorId = "op-m" });
        Assert.Equal(HttpStatusCode.OK, sws);

        try
        {
            var key = $"idem-coupled-{UniqueSuffix()}";
            var csv = string.Join("\n", new[]
            {
                "batch_code,sensor_code,temperature_c,humidity_pct,recorded_at_utc,inspector",
                $"{frozenCode},SEN-UL-01,-58.0,35.0,{sStart.AddHours(1):O},op-csv",
                $"VAC-2026-001,SEN-UL-02,-50.0,35.0,{sStart.AddHours(2):O},op-csv"
            });

            var (impS, impR) = await PostJsonAsync("/api/imports/readings-csv", new { csvContent = csv, operatorId = "op-csv" },
                new Dictionary<string, string> { ["Idempotency-Key"] = key });
            Assert.Equal(HttpStatusCode.Created, impS);
            Assert.Equal(2, impR.GetProperty("importedRows").GetInt32());
            Assert.Equal(2, impR.GetProperty("alertsGenerated").GetInt32());
            Assert.Equal(1, impR.GetProperty("suppressedAlerts").GetInt32());

            var afterFrozen = await GetJsonAsync($"/api/batches/{frozenBatchId}");
            Assert.True(afterFrozen.GetProperty("readings")[0].GetProperty("recordedWhileFrozen").GetBoolean());
        }
        finally
        {
            await PutJsonAsync("/api/zones/1/silence-window", new { silenceStartUtc = (DateTime?)null, silenceEndUtc = (DateTime?)null, reason = (string?)null, operatorId = "op-m" });
        }
    }

    [Fact]
    public async Task T12_R5_SignalRRealTimeBroadcastAndApiLatency()
    {
        var received = new ConcurrentQueue<JsonElement>();
        await using var hub = new HubConnectionBuilder()
            .WithUrl($"{_baseUrl}/hubs/coldchain")
            .Build();

        hub.On<JsonElement>("ColdChainEvent", evt => received.Enqueue(evt.Clone()));
        await hub.StartAsync();
        await hub.InvokeAsync("JoinZone", 3);

        var sw = Stopwatch.StartNew();
        int batchId = await CreateFreshBatchAsync(3, 100);
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 2000, $"CreateBatch latency too high: {sw.ElapsedMilliseconds}ms");

        await PostJsonAsync($"/api/batches/{batchId}/freeze-request", new
        {
            requestedBy = "op-sr1", reason = "SignalR push test", expectedRowVersion = 1
        });

        var deadline = DateTime.UtcNow.AddSeconds(5);
        bool sawFreeze = false;
        while (DateTime.UtcNow < deadline && !sawFreeze)
        {
            foreach (var ev in received)
            {
                if (ev.TryGetProperty("eventType", out var et) && et.GetString() == "FreezeRequested"
                    && ev.TryGetProperty("batchId", out var bid) && bid.GetInt32() == batchId)
                {
                    sawFreeze = true;
                    break;
                }
            }
            if (!sawFreeze) await Task.Delay(100);
        }

        Assert.True(sawFreeze, $"Did not receive FreezeRequested SignalR event for batch {batchId}. Received count: {received.Count}");
    }

    [Fact]
    public async Task T13_LegacyAndAlertAck_CapacityOverflowFiltersAndAlertDeactivation()
    {
        // Zone capacity overflow on CreateBatch -> 409 Conflict
        var (capStatus, _) = await PostJsonAsync("/api/batches", new
        {
            batchCode = $"VAC-CAP-{UniqueSuffix()}",
            vaccineName = "OverflowVax",
            manufacturer = "QA",
            zoneId = 1,
            vialCount = 999999,
            expiryDateUtc = DateTime.UtcNow.AddDays(120),
            operatorId = "op-cap"
        });
        Assert.Equal(HttpStatusCode.Conflict, capStatus);

        // Batch filtering by zoneId, status, search
        var filtered = await GetJsonAsync("/api/batches?zoneId=1&status=Active&search=VAC-2026-001");
        Assert.True(filtered.GetArrayLength() >= 1);
        Assert.Equal("VAC-2026-001", filtered[0].GetProperty("batchCode").GetString());

        // SQLite LIKE wildcard safety: literal '%' and '_' MUST NOT match all batches
        var pctSearch = await GetJsonAsync("/api/batches?search=%25");
        Assert.Equal(0, pctSearch.GetArrayLength());
        var underscoreSearch = await GetJsonAsync("/api/batches?search=_");
        Assert.Equal(0, underscoreSearch.GetArrayLength());

        // Case-insensitive status query filter
        var lowerStatus = await GetJsonAsync("/api/batches?status=active");
        Assert.True(lowerStatus.GetArrayLength() >= 1);
        foreach (var b in lowerStatus.EnumerateArray())
        {
            Assert.Equal("Active", b.GetProperty("status").GetString(), ignoreCase: true);
        }

        // Inspections outOfRangeOnly=true filter
        var oor = await GetJsonAsync("/api/inspections?page=1&pageSize=20&outOfRangeOnly=true");
        var items = oor.GetProperty("items");
        Assert.True(items.GetArrayLength() >= 1);
        foreach (var item in items.EnumerateArray())
        {
            Assert.True(item.GetProperty("isOutOfRange").GetBoolean());
        }

        // Reading range validation (-100..60 C, 0..100% humidity)
        int bId = await CreateFreshBatchAsync(3, 50);
        var (badTempS, _) = await PostJsonAsync($"/api/batches/{bId}/readings", new
        {
            sensorId = 6, temperatureC = 150.0, humidityPct = 40.0, inspector = "op-val", notes = "Too hot"
        });
        Assert.Equal(HttpStatusCode.BadRequest, badTempS);
        var (badHumS, _) = await PostJsonAsync($"/api/batches/{bId}/readings", new
        {
            sensorId = 6, temperatureC = 5.0, humidityPct = 120.0, inspector = "op-val", notes = "Bad humidity"
        });
        Assert.Equal(HttpStatusCode.BadRequest, badHumS);
        using (var nanReq = new HttpRequestMessage(HttpMethod.Post, $"/api/batches/{bId}/readings"))
        {
            nanReq.Content = new StringContent("{\"sensorId\":6,\"temperatureC\":\"NaN\",\"humidityPct\":40.0,\"inspector\":\"op-val\"}", System.Text.Encoding.UTF8, "application/json");
            var nanResp = await _http.SendAsync(nanReq);
            Assert.Equal(HttpStatusCode.BadRequest, nanResp.StatusCode);
        }
        using (var infReq = new HttpRequestMessage(HttpMethod.Post, $"/api/batches/{bId}/readings"))
        {
            infReq.Content = new StringContent("{\"sensorId\":6,\"temperatureC\":5.0,\"humidityPct\":\"Infinity\",\"inspector\":\"op-val\"}", System.Text.Encoding.UTF8, "application/json");
            var infResp = await _http.SendAsync(infReq);
            Assert.Equal(HttpStatusCode.BadRequest, infResp.StatusCode);
        }

        // Pagination integer overflow guard: page=int.MaxValue must return empty page, never wrap to page 1
        var overflowPage = await GetJsonAsync("/api/inspections?page=2147483647&pageSize=100");
        Assert.Equal(0, overflowPage.GetProperty("items").GetArrayLength());

        // Case-insensitive BatchCode duplicate must be rejected (409), preventing CSV dictionary collision
        var (caseDupS, _) = await PostJsonAsync("/api/batches", new
        {
            batchCode = "vac-2026-001", vaccineName = "CaseDup", manufacturer = "QA", zoneId = 3, vialCount = 10,
            expiryDateUtc = DateTime.UtcNow.AddDays(90), operatorId = "op-val"
        });
        Assert.Equal(HttpStatusCode.Conflict, caseDupS);

        // Acking an out-of-range reading MUST deactivate its linked active alert
        var (rS, rData) = await PostJsonAsync($"/api/batches/{bId}/readings", new
        {
            sensorId = 6, temperatureC = 15.0, humidityPct = 45.0, inspector = "op-val", notes = "Trigger alert for ack"
        });
        Assert.Equal(HttpStatusCode.Created, rS);
        int readingId = rData.GetProperty("id").GetInt32();

        var alertsBefore = await GetJsonAsync("/api/alerts?zoneId=3&activeOnly=true");
        Assert.Contains(alertsBefore.EnumerateArray(), a => a.GetProperty("readingId").GetInt32() == readingId && a.GetProperty("isActive").GetBoolean());

        var (ackS, ackR) = await PostJsonAsync($"/api/readings/{readingId}/ack", new { operatorId = "op-ack", notes = "Handled" });
        Assert.Equal(HttpStatusCode.OK, ackS);
        Assert.True(ackR.GetProperty("isAcknowledged").GetBoolean());

        // Calibration POST MUST return 201 with Location: /api/sensors/1/calibrations/{id}
        using (var calReq = new HttpRequestMessage(HttpMethod.Post, "/api/sensors/1/calibrations")
        {
            Content = JsonContent.Create(new
            {
                offsetC = 0.05,
                technician = "tech-loc",
                notes = "Location header regression"
            })
        })
        {
            var calResp = await _http.SendAsync(calReq);
            var calBody = JsonDocument.Parse(await calResp.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(HttpStatusCode.Created, calResp.StatusCode);
            int calId = calBody.GetProperty("id").GetInt32();
            Assert.Equal($"/api/sensors/1/calibrations/{calId}", calResp.Headers.Location?.OriginalString);
        }

        // Double-ack on an already acknowledged reading MUST return 409 Conflict
        var (dupAckS, _) = await PostJsonAsync($"/api/readings/{readingId}/ack", new { operatorId = "op-ack-2", notes = "Duplicate ack" });
        Assert.Equal(HttpStatusCode.Conflict, dupAckS);

        // Out-of-range calibration offsetC MUST return 400 BadRequest
        var (badCalS, _) = await PostJsonAsync("/api/sensors/1/calibrations", new
        {
            offsetC = 999999,
            technician = "tech-bad",
            notes = "Out-of-range offset"
        });
        Assert.Equal(HttpStatusCode.BadRequest, badCalS);

        // Cross-zone sensor reading MUST return 400 BadRequest
        var (crossZoneS, _) = await PostJsonAsync($"/api/batches/{bId}/readings", new
        {
            sensorId = 1,
            temperatureC = 5.0,
            humidityPct = 45.0,
            inspector = "op-cross",
            notes = "Zone 1 sensor on Zone 3 batch"
        });
        Assert.Equal(HttpStatusCode.BadRequest, crossZoneS);

        var alertsAfter = await GetJsonAsync("/api/alerts?zoneId=3&activeOnly=true");
        Assert.DoesNotContain(alertsAfter.EnumerateArray(), a => a.GetProperty("readingId").GetInt32() == readingId);
    }

    [Fact]
    public async Task T14_R2_RejectionTransitions_FreezeAndUnfreezeRejections()
    {
        int batchId = await CreateFreshBatchAsync(3, 100);

        // FreezeRequested -> reject (approve=false) -> back to Active, RowVersion 1 -> 2 -> 3
        var (r1, _) = await PostJsonAsync($"/api/batches/{batchId}/freeze-request", new { requestedBy = "op-r1", reason = "Check", expectedRowVersion = 1 });
        Assert.Equal(HttpStatusCode.OK, r1);

        var (rejS, rejD) = await PostJsonAsync($"/api/batches/{batchId}/freeze-review", new { reviewerId = "op-r2", approve = false, notes = "False alarm", expectedRowVersion = 2 });
        Assert.Equal(HttpStatusCode.OK, rejS);
        Assert.Equal("Active", rejD.GetProperty("status").GetString());
        Assert.Equal(3, rejD.GetProperty("rowVersion").GetInt32());

        // Now freeze properly: Active (3) -> FreezeRequested (4) -> Frozen (5)
        Assert.Equal(HttpStatusCode.OK, (await PostJsonAsync($"/api/batches/{batchId}/freeze-request", new { requestedBy = "op-r1", reason = "Confirmed", expectedRowVersion = 3 })).Status);
        Assert.Equal(HttpStatusCode.OK, (await PostJsonAsync($"/api/batches/{batchId}/freeze-review", new { reviewerId = "op-r2", approve = true, notes = "Approved", expectedRowVersion = 4 })).Status);

        // UnfreezeRequested (6) -> reject (approve=false) -> back to Frozen (7)
        Assert.Equal(HttpStatusCode.OK, (await PostJsonAsync($"/api/batches/{batchId}/unfreeze-request", new { requestedBy = "op-r3", reason = "Try release", expectedRowVersion = 5 })).Status);
        var (uRejS, uRejD) = await PostJsonAsync($"/api/batches/{batchId}/unfreeze-review", new { reviewerId = "op-r4", approve = false, notes = "Hold longer", expectedRowVersion = 6 });
        Assert.Equal(HttpStatusCode.OK, uRejS);
        Assert.Equal("Frozen", uRejD.GetProperty("status").GetString());
        Assert.Equal(7, uRejD.GetProperty("rowVersion").GetInt32());
    }

    [Fact]
    public async Task T15_R4_TextCsvCrlfNormalizationNanRejectionAndBlankLineRowNumbers()
    {
        var key = $"idem-raw-{UniqueSuffix()}";
        var ts = DateTime.UtcNow.AddMinutes(-20).ToString("O");
        // Includes a blank line on line 3, NaN on line 4, Infinity on line 5
        var csvLf = string.Join("\n", new[]
        {
            "batch_code,sensor_code,temperature_c,humidity_pct,recorded_at_utc,inspector",
            $"VAC-2026-009,SEN-CH-01,4.6,41.0,{ts},op-raw",
            "",
            $"VAC-2026-009,SEN-CH-01,NaN,41.0,{ts},op-raw",
            $"VAC-2026-009,SEN-CH-01,Infinity,41.0,{ts},op-raw"
        });

        using var req1 = new HttpRequestMessage(HttpMethod.Post, "/api/imports/readings-csv")
        {
            Content = new StringContent(csvLf, System.Text.Encoding.UTF8, "text/csv")
        };
        req1.Headers.Add("Idempotency-Key", key);
        var resp1 = await _http.SendAsync(req1);
        var body1 = JsonDocument.Parse(await resp1.Content.ReadAsStringAsync()).RootElement;

        Assert.Equal(HttpStatusCode.Created, resp1.StatusCode);
        Assert.Equal(3, body1.GetProperty("totalRows").GetInt32());
        Assert.Equal(1, body1.GetProperty("importedRows").GetInt32());
        Assert.Equal(2, body1.GetProperty("failedRows").GetInt32());
        var errors = body1.GetProperty("errors");
        Assert.Equal(2, errors.GetArrayLength());
        Assert.Equal(4, errors[0].GetProperty("rowNumber").GetInt32());
        Assert.Equal(5, errors[1].GetProperty("rowNumber").GetInt32());

        // Same CSV with CRLF (\r\n) line endings and same Idempotency-Key MUST replay 200 OK with same hash!
        var csvCrlf = csvLf.Replace("\n", "\r\n");
        using var req2 = new HttpRequestMessage(HttpMethod.Post, "/api/imports/readings-csv")
        {
            Content = new StringContent(csvCrlf, System.Text.Encoding.UTF8, "text/csv")
        };
        req2.Headers.Add("Idempotency-Key", key);
        var resp2 = await _http.SendAsync(req2);
        var body2 = JsonDocument.Parse(await resp2.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
        Assert.True(body2.GetProperty("idempotentReplay").GetBoolean());
        Assert.Equal(body1.GetProperty("contentHash").GetString(), body2.GetProperty("contentHash").GetString());

        // Malformed JSON body MUST return 400 (never 500)
        using (var badJsonReq = new HttpRequestMessage(HttpMethod.Post, "/api/imports/readings-csv"))
        {
            badJsonReq.Headers.Add("Idempotency-Key", $"idem-badjson-{UniqueSuffix()}");
            badJsonReq.Content = new StringContent("{bad json", System.Text.Encoding.UTF8, "application/json");
            var badJsonResp = await _http.SendAsync(badJsonReq);
            Assert.Equal(HttpStatusCode.BadRequest, badJsonResp.StatusCode);
        }

        // Overlong Idempotency-Key (200 chars), missing Idempotency-Key, and duplicate wire Idempotency-Key headers MUST return 400 BadRequest
        using (var longKeyReq = new HttpRequestMessage(HttpMethod.Post, "/api/imports/readings-csv")
        {
            Content = new StringContent(csvLf, System.Text.Encoding.UTF8, "text/csv")
        })
        {
            longKeyReq.Headers.TryAddWithoutValidation("Idempotency-Key", new string('k', 200));
            var longKeyResp = await _http.SendAsync(longKeyReq);
            Assert.Equal(HttpStatusCode.BadRequest, longKeyResp.StatusCode);
        }
        using (var missingKeyReq = new HttpRequestMessage(HttpMethod.Post, "/api/imports/readings-csv")
        {
            Content = new StringContent(csvLf, System.Text.Encoding.UTF8, "text/csv")
        })
        {
            var missingKeyResp = await _http.SendAsync(missingKeyReq);
            Assert.Equal(HttpStatusCode.BadRequest, missingKeyResp.StatusCode);
        }
        {
            var uri = new Uri(_baseUrl);
            using var tcp = new System.Net.Sockets.TcpClient();
            await tcp.ConnectAsync(uri.Host, uri.Port);
            await using var stream = tcp.GetStream();
            var rawBody = Encoding.UTF8.GetBytes(csvLf);
            var rawHttp =
                $"POST /api/imports/readings-csv HTTP/1.1\r\n" +
                $"Host: {uri.Host}:{uri.Port}\r\n" +
                $"Content-Type: text/csv\r\n" +
                $"Idempotency-Key: idem-dup-a\r\n" +
                $"Idempotency-Key: idem-dup-b\r\n" +
                $"Content-Length: {rawBody.Length}\r\n" +
                $"Connection: close\r\n\r\n";
            var hdrBytes = Encoding.ASCII.GetBytes(rawHttp);
            await stream.WriteAsync(hdrBytes);
            await stream.WriteAsync(rawBody);
            await stream.FlushAsync();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            var statusLine = await reader.ReadLineAsync();
            Assert.NotNull(statusLine);
            Assert.Contains(" 400 ", statusLine!, StringComparison.Ordinal);
        }

        // Leading blank lines MUST preserve physical 1-based CSV rowNumber (header on line 3, BADROW on line 4)
        var leadBlankCsv = "\n\nbatch_code,sensor_code,temperature_c,humidity_pct,recorded_at_utc,inspector\nBADROW";
        using (var leadReq = new HttpRequestMessage(HttpMethod.Post, "/api/imports/readings-csv")
        {
            Content = new StringContent(leadBlankCsv, System.Text.Encoding.UTF8, "text/csv")
        })
        {
            leadReq.Headers.Add("Idempotency-Key", $"idem-leadblank-{UniqueSuffix()}");
            var leadResp = await _http.SendAsync(leadReq);
            var leadBody = JsonDocument.Parse(await leadResp.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(HttpStatusCode.Created, leadResp.StatusCode);
            Assert.Equal(1, leadBody.GetProperty("failedRows").GetInt32());
            Assert.Equal(4, leadBody.GetProperty("errors")[0].GetProperty("rowNumber").GetInt32());
        }

        // RFC 4180 quoted CSV row with embedded comma in inspector column MUST parse cleanly
        var rfcKey = $"idem-rfc4180-{UniqueSuffix()}";
        var rfcCsv = string.Join("\n", new[]
        {
            "batch_code,sensor_code,temperature_c,humidity_pct,recorded_at_utc,inspector",
            "\"VAC-2026-001\",\"SEN-UL-01\",-68.5,42.0,\"2026-12-30T12:00:00Z\",\"Audit, QA\""
        });
        using (var rfcReq = new HttpRequestMessage(HttpMethod.Post, "/api/imports/readings-csv"))
        {
            rfcReq.Headers.Add("Idempotency-Key", rfcKey);
            rfcReq.Content = new StringContent(rfcCsv, System.Text.Encoding.UTF8, "text/csv");
            var rfcResp = await _http.SendAsync(rfcReq);
            var rfcBody = JsonDocument.Parse(await rfcResp.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(HttpStatusCode.Created, rfcResp.StatusCode);
            Assert.Equal(1, rfcBody.GetProperty("totalRows").GetInt32());
            Assert.Equal(1, rfcBody.GetProperty("importedRows").GetInt32());
            Assert.Equal(0, rfcBody.GetProperty("failedRows").GetInt32());
        }
    }

    [Fact]
    public async Task T16_R5_SignalRZoneGroupAndMultiEventBroadcasts()
    {
        var globalEvents = new ConcurrentQueue<JsonElement>();
        var zoneEvents = new ConcurrentQueue<JsonElement>();
        var destZoneEvents = new ConcurrentQueue<JsonElement>();
        var otherZoneEvents = new ConcurrentQueue<JsonElement>();
        await using var hub = new HubConnectionBuilder()
            .WithUrl($"{_baseUrl}/hubs/coldchain")
            .Build();
        await using var hubDest = new HubConnectionBuilder()
            .WithUrl($"{_baseUrl}/hubs/coldchain")
            .Build();
        await using var hubOther = new HubConnectionBuilder()
            .WithUrl($"{_baseUrl}/hubs/coldchain")
            .Build();

        hub.On<JsonElement>("ColdChainEvent", evt => globalEvents.Enqueue(evt.Clone()));
        hub.On<JsonElement>("ZoneEvent", evt => zoneEvents.Enqueue(evt.Clone()));
        hubDest.On<JsonElement>("ZoneEvent", evt => destZoneEvents.Enqueue(evt.Clone()));
        hubOther.On<JsonElement>("ZoneEvent", evt => otherZoneEvents.Enqueue(evt.Clone()));
        await hub.StartAsync();
        await hubDest.StartAsync();
        await hubOther.StartAsync();
        await hub.InvokeAsync("JoinZone", 3);
        await hubDest.InvokeAsync("JoinZone", 2);
        await hubOther.InvokeAsync("JoinZone", 1);
        await Assert.ThrowsAsync<Microsoft.AspNetCore.SignalR.HubException>(() => hub.InvokeAsync("JoinZone", 0));

        int batchId = await CreateFreshBatchAsync(3, 80);

        // R1 reading broadcast
        await PostJsonAsync($"/api/batches/{batchId}/readings", new
        {
            sensorId = 6, temperatureC = 5.0, humidityPct = 42.0, inspector = "op-sr", notes = "R1 signalr"
        });

        // R3 transfer broadcast + audit log check
        var (trS, _) = await PostJsonAsync($"/api/batches/{batchId}/transfer", new
        {
            targetZoneId = 2, operatorId = "op-sr", reason = "R3 signalr", expectedRowVersion = 1
        });
        Assert.Equal(HttpStatusCode.OK, trS);

        // Verify AuditLog entry for transfer
        var auditLogs = await GetJsonAsync("/api/audit-logs?limit=50");
        Assert.Contains(auditLogs.EnumerateArray(), a =>
            a.GetProperty("entityId").GetString() == batchId.ToString()
            && a.GetProperty("action").GetString() == "BatchTransferred");

        // R4 CSV import broadcast
        var key = $"idem-sr-{UniqueSuffix()}";
        var csv = $"batch_code,sensor_code,temperature_c,humidity_pct,recorded_at_utc,inspector\nVAC-2026-009,SEN-CH-01,4.5,40.0,{DateTime.UtcNow:O},op-sr";
        await PostJsonAsync("/api/imports/readings-csv", new { csvContent = csv, operatorId = "op-sr" },
            new Dictionary<string, string> { ["Idempotency-Key"] = key });

        var deadline = DateTime.UtcNow.AddSeconds(5);
        bool sawTransfer = false, sawCsv = false, sawZoneEvent = false, sawOriginTransferZoneEvent = false, sawDestZoneEvent = false;
        while (DateTime.UtcNow < deadline && !(sawTransfer && sawCsv && sawZoneEvent && sawOriginTransferZoneEvent && sawDestZoneEvent))
        {
            foreach (var ev in globalEvents)
            {
                var et = ev.TryGetProperty("eventType", out var p) ? p.GetString() : "";
                if (et == "BatchTransferred" && ev.TryGetProperty("batchId", out var b) && b.GetInt32() == batchId) sawTransfer = true;
                if (et == "CsvImportCompleted") sawCsv = true;
            }
            foreach (var zev in zoneEvents)
            {
                var et = zev.TryGetProperty("eventType", out var p) ? p.GetString() : "";
                if (zev.TryGetProperty("zoneId", out var zp) && zp.ValueKind == JsonValueKind.Number && zp.GetInt32() == 3
                    && zev.TryGetProperty("batchId", out var bp) && bp.ValueKind == JsonValueKind.Number && bp.GetInt32() == batchId)
                {
                    sawZoneEvent = true;
                }
                if (et == "BatchTransferred"
                    && zev.TryGetProperty("batchId", out var tbp) && tbp.ValueKind == JsonValueKind.Number && tbp.GetInt32() == batchId)
                {
                    sawOriginTransferZoneEvent = true;
                }
            }
            foreach (var dzev in destZoneEvents)
            {
                var et = dzev.TryGetProperty("eventType", out var p) ? p.GetString() : "";
                if (et == "BatchTransferred"
                    && dzev.TryGetProperty("zoneId", out var zp) && zp.ValueKind == JsonValueKind.Number && zp.GetInt32() == 2
                    && dzev.TryGetProperty("batchId", out var bp) && bp.ValueKind == JsonValueKind.Number && bp.GetInt32() == batchId)
                {
                    sawDestZoneEvent = true;
                }
            }
            if (!(sawTransfer && sawCsv && sawZoneEvent && sawOriginTransferZoneEvent && sawDestZoneEvent)) await Task.Delay(100);
        }

        Assert.True(sawTransfer, "Did not receive BatchTransferred ColdChainEvent.");
        Assert.True(sawCsv, "Did not receive CsvImportCompleted ColdChainEvent.");
        Assert.True(sawZoneEvent, "Did not receive ZoneEvent for joined Zone 3.");
        Assert.True(sawOriginTransferZoneEvent, "Did not receive BatchTransferred ZoneEvent for origin Zone 3.");
        Assert.True(sawDestZoneEvent, "Did not receive BatchTransferred ZoneEvent for destination Zone 2.");
        // Group isolation: hubOther (joined only to Zone 1) must NOT receive Zone 3's reading or Zone 3->2 transfer ZoneEvent
        Assert.DoesNotContain(otherZoneEvents, zev =>
            zev.TryGetProperty("batchId", out var bp) && bp.ValueKind == JsonValueKind.Number && bp.GetInt32() == batchId);

        // LeaveZone(3): subsequent Zone 3 write must arrive on ColdChainEvent (causal barrier) but NOT on ZoneEvent
        await hub.InvokeAsync("LeaveZone", 3);
        while (zoneEvents.TryDequeue(out _)) { }
        int postLeaveBatchId = await CreateFreshBatchAsync(3, 20);
        await PostJsonAsync($"/api/batches/{postLeaveBatchId}/readings", new
        {
            sensorId = 6, temperatureC = 4.8, humidityPct = 41.0, inspector = "op-leave", notes = "After LeaveZone"
        });
        var leaveDeadline = DateTime.UtcNow.AddSeconds(5);
        bool sawPostLeaveGlobal = false;
        while (DateTime.UtcNow < leaveDeadline && !sawPostLeaveGlobal)
        {
            foreach (var ev in globalEvents)
            {
                if (ev.TryGetProperty("eventType", out var etp) && etp.GetString() == "ReadingRecorded"
                    && ev.TryGetProperty("batchId", out var bp) && bp.ValueKind == JsonValueKind.Number && bp.GetInt32() == postLeaveBatchId)
                {
                    sawPostLeaveGlobal = true;
                    break;
                }
            }
            if (!sawPostLeaveGlobal) await Task.Delay(50);
        }
        Assert.True(sawPostLeaveGlobal, "Did not receive post-LeaveZone ReadingRecorded ColdChainEvent.");
        await Task.Delay(150);
        Assert.DoesNotContain(zoneEvents, zev =>
            zev.TryGetProperty("zoneId", out var zp) && zp.ValueKind == JsonValueKind.Number && zp.GetInt32() == 3
            && zev.TryGetProperty("batchId", out var bp) && bp.ValueKind == JsonValueKind.Number && bp.GetInt32() == postLeaveBatchId);
    }
}
