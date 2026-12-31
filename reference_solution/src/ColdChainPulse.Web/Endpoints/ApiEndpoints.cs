using ColdChainPulse.Web.Domain;
using ColdChainPulse.Web.Services;

namespace ColdChainPulse.Web.Endpoints;

public static class ApiEndpoints
{
    public static void MapColdChainApi(this WebApplication app)
    {
        app.MapGet("/healthz", () => Results.Ok(new
        {
            status = "healthy",
            service = "ColdChainPulse",
            mode = "reference-solution",
            utc = DateTime.UtcNow
        }));

        var api = app.MapGroup("/api");

        // --- 14 Existing Inspection Features ---
        api.MapGet("/zones", async (ColdChainOperationsService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetZonesAsync(ct)));

        api.MapGet("/zones/{id:int}", async (int id, ColdChainOperationsService svc, CancellationToken ct) =>
        {
            var zone = await svc.GetZoneByIdAsync(id, ct);
            return zone is null ? Results.NotFound(new { error = "Zone not found" }) : Results.Ok(zone);
        });

        api.MapGet("/batches", async (int? zoneId, string? status, string? search, ColdChainOperationsService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetBatchesAsync(zoneId, status, search, ct)));

        api.MapGet("/batches/{id:int}", async (int id, ColdChainOperationsService svc, CancellationToken ct) =>
        {
            var detail = await svc.GetBatchDetailAsync(id, ct);
            return detail is null ? Results.NotFound(new { error = "Batch not found" }) : Results.Ok(detail);
        });

        api.MapPost("/batches", async (CreateBatchRequest req, ColdChainOperationsService svc, CancellationToken ct) =>
        {
            var (ok, code, err, data) = await svc.CreateBatchAsync(req, ct);
            return ok ? Results.Created($"/api/batches/{data!.Id}", data) : Results.Json(new { error = err }, statusCode: code);
        });

        api.MapPost("/batches/{id:int}/readings", async (int id, CreateReadingRequest req, ColdChainOperationsService svc, CancellationToken ct) =>
        {
            var (ok, code, err, data) = await svc.AddReadingAsync(id, req, ct);
            return ok ? Results.Created($"/api/readings/{data!.Id}", data) : Results.Json(new { error = err }, statusCode: code);
        });

        api.MapPost("/readings/{id:int}/ack", async (int id, AckReadingRequest req, ColdChainOperationsService svc, CancellationToken ct) =>
        {
            var (ok, code, err, data) = await svc.AcknowledgeReadingAsync(id, req, ct);
            return ok ? Results.Ok(data) : Results.Json(new { error = err }, statusCode: code);
        });

        api.MapGet("/dashboard/summary", async (ColdChainOperationsService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetDashboardSummaryAsync(ct)));

        api.MapGet("/inspections", async (int? page, int? pageSize, bool? outOfRangeOnly, ColdChainOperationsService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetInspectionsAsync(page ?? 1, pageSize ?? 20, outOfRangeOnly, ct)));

        api.MapGet("/sensors", async (ColdChainOperationsService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetSensorsAsync(ct)));

        api.MapPost("/sensors/{id:int}/calibrations", async (int id, CreateCalibrationRequest req, ColdChainOperationsService svc, CancellationToken ct) =>
        {
            var (ok, code, err, data) = await svc.AddCalibrationAsync(id, req, ct);
            return ok ? Results.Created($"/api/sensors/{id}/calibrations/{data!.Id}", new
            {
                data.Id,
                data.SensorId,
                data.OffsetC,
                data.Technician,
                data.Notes,
                data.CalibratedAtUtc
            }) : Results.Json(new { error = err }, statusCode: code);
        });

        api.MapGet("/audit-logs", async (int? limit, ColdChainOperationsService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetAuditLogsAsync(limit ?? 100, ct)));

        api.MapGet("/batches/{id:int}/report", async (int id, ColdChainOperationsService svc, CancellationToken ct) =>
        {
            var report = await svc.GetBatchReportAsync(id, ct);
            return report is null ? Results.NotFound(new { error = "Batch not found" }) : Results.Ok(report);
        });

        // --- R1: Tiered Alerts & Silence Window ---
        api.MapPut("/zones/{id:int}/silence-window", async (int id, UpdateSilenceWindowRequest req, ColdChainOperationsService svc, CancellationToken ct) =>
        {
            var (ok, code, err, data) = await svc.UpdateSilenceWindowAsync(id, req, ct);
            return ok ? Results.Ok(data) : Results.Json(new { error = err }, statusCode: code);
        });

        api.MapGet("/alerts", async (int? zoneId, string? severity, bool? activeOnly, bool? includeSuppressed, ColdChainOperationsService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetAlertsAsync(zoneId, severity, activeOnly, includeSuppressed ?? true, ct)));

        // --- R2: Dual-Control Freeze / Unfreeze State Machine ---
        api.MapPost("/batches/{id:int}/freeze-request", async (int id, FreezeRequestDto req, ColdChainOperationsService svc, CancellationToken ct) =>
        {
            var (ok, code, err, data) = await svc.RequestFreezeAsync(id, req, ct);
            return ok ? Results.Ok(data) : Results.Json(new { error = err }, statusCode: code);
        });

        api.MapPost("/batches/{id:int}/freeze-review", async (int id, FreezeReviewDto req, ColdChainOperationsService svc, CancellationToken ct) =>
        {
            var (ok, code, err, data) = await svc.ReviewFreezeAsync(id, req, ct);
            return ok ? Results.Ok(data) : Results.Json(new { error = err }, statusCode: code);
        });

        api.MapPost("/batches/{id:int}/unfreeze-request", async (int id, FreezeRequestDto req, ColdChainOperationsService svc, CancellationToken ct) =>
        {
            var (ok, code, err, data) = await svc.RequestUnfreezeAsync(id, req, ct);
            return ok ? Results.Ok(data) : Results.Json(new { error = err }, statusCode: code);
        });

        api.MapPost("/batches/{id:int}/unfreeze-review", async (int id, FreezeReviewDto req, ColdChainOperationsService svc, CancellationToken ct) =>
        {
            var (ok, code, err, data) = await svc.ReviewUnfreezeAsync(id, req, ct);
            return ok ? Results.Ok(data) : Results.Json(new { error = err }, statusCode: code);
        });

        // --- R3: Transactional Zone Transfer ---
        api.MapPost("/batches/{id:int}/transfer", async (int id, TransferBatchRequest req, ColdChainOperationsService svc, CancellationToken ct) =>
        {
            var (ok, code, err, data) = await svc.TransferBatchAsync(id, req, ct);
            return ok ? Results.Ok(data) : Results.Json(new { error = err }, statusCode: code);
        });

        api.MapGet("/batches/{id:int}/transfers", async (int id, ColdChainOperationsService svc, CancellationToken ct) =>
        {
            var list = await svc.GetBatchTransfersAsync(id, ct);
            return list is null ? Results.NotFound(new { error = "Batch not found" }) : Results.Ok(list);
        });

        // --- R4: Idempotent CSV Import ---
        api.MapPost("/imports/readings-csv", async (HttpRequest httpReq, ColdChainOperationsService svc, CancellationToken ct) =>
        {
            if (httpReq.Headers["Idempotency-Key"].Count > 1)
                return Results.Json(new { error = "Duplicate Idempotency-Key headers are not allowed." }, statusCode: 400);
            var idempotencyKey = httpReq.Headers["Idempotency-Key"].FirstOrDefault() ?? "";
            string csvContent;
            string operatorId = httpReq.Headers["X-Operator-Id"].FirstOrDefault() ?? "csv-importer";

            if (httpReq.ContentType?.Contains("application/json", StringComparison.OrdinalIgnoreCase) == true)
            {
                CsvImportRequest? body;
                try
                {
                    body = await httpReq.ReadFromJsonAsync<CsvImportRequest>(ct);
                }
                catch (System.Text.Json.JsonException)
                {
                    return Results.Json(new { error = "Malformed JSON request body." }, statusCode: 400);
                }
                csvContent = body?.CsvContent ?? "";
                if (!string.IsNullOrWhiteSpace(body?.OperatorId)) operatorId = body.OperatorId!;
            }
            else
            {
                using var reader = new StreamReader(httpReq.Body);
                csvContent = await reader.ReadToEndAsync(ct);
            }

            var (ok, code, err, data) = await svc.ImportReadingsCsvAsync(idempotencyKey, csvContent, operatorId, ct);
            return ok ? Results.Json(data, statusCode: code) : Results.Json(new { error = err }, statusCode: code);
        });
    }
}
