using ColdChainPulse.Web.Domain;
using ColdChainPulse.Web.Services;

namespace ColdChainPulse.Web.Endpoints;

public static class LegacyApiEndpoints
{
    public static void MapLegacyApi(this WebApplication app)
    {
        app.MapGet("/healthz", () => Results.Ok(new
        {
            status = "healthy",
            service = "ColdChainPulse",
            mode = "baseline-workspace",
            utc = DateTime.UtcNow
        }));

        var api = app.MapGroup("/api");

        api.MapGet("/zones", async (InspectionService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetZonesAsync(ct)));

        api.MapGet("/zones/{id:int}", async (int id, InspectionService svc, CancellationToken ct) =>
        {
            var zone = await svc.GetZoneByIdAsync(id, ct);
            return zone is null ? Results.NotFound(new { error = "Zone not found" }) : Results.Ok(zone);
        });

        api.MapGet("/batches", async (int? zoneId, string? status, string? search, InspectionService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetBatchesAsync(zoneId, status, search, ct)));

        api.MapGet("/batches/{id:int}", async (int id, InspectionService svc, CancellationToken ct) =>
        {
            var detail = await svc.GetBatchDetailAsync(id, ct);
            return detail is null ? Results.NotFound(new { error = "Batch not found" }) : Results.Ok(detail);
        });

        api.MapPost("/batches", async (CreateBatchRequest req, InspectionService svc, CancellationToken ct) =>
        {
            var (ok, code, err, data) = await svc.CreateBatchAsync(req, ct);
            return ok ? Results.Created($"/api/batches/{data!.Id}", data) : Results.Json(new { error = err }, statusCode: code);
        });

        api.MapPost("/batches/{id:int}/readings", async (int id, CreateReadingRequest req, InspectionService svc, CancellationToken ct) =>
        {
            var (ok, code, err, data) = await svc.AddReadingAsync(id, req, ct);
            return ok ? Results.Created($"/api/readings/{data!.Id}", data) : Results.Json(new { error = err }, statusCode: code);
        });

        api.MapPost("/readings/{id:int}/ack", async (int id, AckReadingRequest req, InspectionService svc, CancellationToken ct) =>
        {
            var (ok, code, err, data) = await svc.AcknowledgeReadingAsync(id, req, ct);
            return ok ? Results.Ok(data) : Results.Json(new { error = err }, statusCode: code);
        });

        api.MapGet("/dashboard/summary", async (InspectionService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetDashboardSummaryAsync(ct)));

        api.MapGet("/inspections", async (int? page, int? pageSize, bool? outOfRangeOnly, InspectionService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetInspectionsAsync(page ?? 1, pageSize ?? 20, outOfRangeOnly, ct)));

        api.MapGet("/sensors", async (InspectionService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetSensorsAsync(ct)));

        api.MapPost("/sensors/{id:int}/calibrations", async (int id, CreateCalibrationRequest req, InspectionService svc, CancellationToken ct) =>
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

        api.MapGet("/audit-logs", async (int? limit, InspectionService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetAuditLogsAsync(limit ?? 100, ct)));

        api.MapGet("/batches/{id:int}/report", async (int id, InspectionService svc, CancellationToken ct) =>
        {
            var report = await svc.GetBatchReportAsync(id, ct);
            return report is null ? Results.NotFound(new { error = "Batch not found" }) : Results.Ok(report);
        });
    }
}
