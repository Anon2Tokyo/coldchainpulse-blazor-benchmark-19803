using ColdChainPulse.Alt.Components;
using ColdChainPulse.Alt.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

var dbPath = Environment.GetEnvironmentVariable("COLDCHAIN_DB_PATH");
var connStr = string.IsNullOrWhiteSpace(dbPath) ? "Data Source=coldchain_alt.db" : $"Data Source={dbPath}";

builder.Services.AddSingleton<EventBusChannel>();
builder.Services.AddHostedService<SignalREventPumpService>();
builder.Services.AddSingleton(sp => new AltColdChainRepository(connStr, sp.GetRequiredService<EventBusChannel>()));
builder.Services.AddSignalR();
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
builder.Services.AddRazorComponents().AddInteractiveServerComponents();

var app = builder.Build();

var seedStr = Environment.GetEnvironmentVariable("SEED");
int seed = int.TryParse(seedStr, out var parsed) ? parsed : 42;
await SqliteSchemaAndSeed.EnsureReadyAsync(connStr, seed);

app.Use(async (ctx, next) =>
{
    try
    {
        await next();
    }
    catch (BadHttpRequestException)
    {
        if (!ctx.Response.HasStarted)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsJsonAsync(new { error = "Invalid request payload." });
        }
    }
});

app.UseStaticFiles();
app.UseAntiforgery();

app.MapGet("/healthz", () => Results.Ok(new { status = "healthy", service = "ColdChainPulse", mode = "reference-solution-alt-adonet", utc = DateTime.UtcNow }));

var api = app.MapGroup("/api");
api.MapGet("/zones", async (AltColdChainRepository r, CancellationToken ct) => Results.Ok(await r.GetZonesAsync(ct)));
api.MapGet("/zones/{id:int}", async (int id, AltColdChainRepository r, CancellationToken ct) => (await r.GetZoneByIdAsync(id, ct)) is { } z ? Results.Ok(z) : Results.NotFound(new { error = "Zone not found" }));
api.MapPut("/zones/{id:int}/silence-window", async (int id, SilenceWindowInput req, AltColdChainRepository r, CancellationToken ct) => { var (ok, c, e, d) = await r.UpdateSilenceWindowAsync(id, req, ct); return ok ? Results.Ok(d) : Results.Json(new { error = e }, statusCode: c); });
api.MapGet("/alerts", async (int? zoneId, string? severity, bool? activeOnly, bool? includeSuppressed, AltColdChainRepository r, CancellationToken ct) => Results.Ok(await r.GetAlertsAsync(zoneId, severity, activeOnly, includeSuppressed ?? true, ct)));
api.MapGet("/batches", async (int? zoneId, string? status, string? search, AltColdChainRepository r, CancellationToken ct) => Results.Ok(await r.GetBatchesAsync(zoneId, status, search, ct)));
api.MapGet("/batches/{id:int}", async (int id, AltColdChainRepository r, CancellationToken ct) => (await r.GetBatchDetailAsync(id, ct)) is { } b ? Results.Ok(b) : Results.NotFound(new { error = "Batch not found" }));
api.MapPost("/batches", async (CreateBatchInput req, AltColdChainRepository r, CancellationToken ct) => { var (ok, c, e, d) = await r.CreateBatchAsync(req, ct); return ok ? Results.Created($"/api/batches/{d!.Id}", d) : Results.Json(new { error = e }, statusCode: c); });
api.MapPost("/batches/{id:int}/readings", async (int id, CreateReadingInput req, AltColdChainRepository r, CancellationToken ct) => { var (ok, c, e, d) = await r.AddReadingAsync(id, req, ct); return ok ? Results.Created($"/api/readings/{d!.Id}", d) : Results.Json(new { error = e }, statusCode: c); });
api.MapPost("/readings/{id:int}/ack", async (int id, AckInput req, AltColdChainRepository r, CancellationToken ct) => { var (ok, c, e, d) = await r.AcknowledgeReadingAsync(id, req, ct); return ok ? Results.Ok(d) : Results.Json(new { error = e }, statusCode: c); });
api.MapPost("/batches/{id:int}/freeze-request", async (int id, FreezeReqInput req, AltColdChainRepository r, CancellationToken ct) => { var (ok, c, e, d) = await r.TransitionFreezeStateAsync(id, "freeze-request", req.RequestedBy, req.Reason, false, req.ExpectedRowVersion, ct); return ok ? Results.Ok(d) : Results.Json(new { error = e }, statusCode: c); });
api.MapPost("/batches/{id:int}/freeze-review", async (int id, FreezeRevInput req, AltColdChainRepository r, CancellationToken ct) => { var (ok, c, e, d) = await r.TransitionFreezeStateAsync(id, "freeze-review", req.ReviewerId, req.Notes, req.Approve, req.ExpectedRowVersion, ct); return ok ? Results.Ok(d) : Results.Json(new { error = e }, statusCode: c); });
api.MapPost("/batches/{id:int}/unfreeze-request", async (int id, FreezeReqInput req, AltColdChainRepository r, CancellationToken ct) => { var (ok, c, e, d) = await r.TransitionFreezeStateAsync(id, "unfreeze-request", req.RequestedBy, req.Reason, false, req.ExpectedRowVersion, ct); return ok ? Results.Ok(d) : Results.Json(new { error = e }, statusCode: c); });
api.MapPost("/batches/{id:int}/unfreeze-review", async (int id, FreezeRevInput req, AltColdChainRepository r, CancellationToken ct) => { var (ok, c, e, d) = await r.TransitionFreezeStateAsync(id, "unfreeze-review", req.ReviewerId, req.Notes, req.Approve, req.ExpectedRowVersion, ct); return ok ? Results.Ok(d) : Results.Json(new { error = e }, statusCode: c); });
api.MapPost("/batches/{id:int}/transfer", async (int id, TransferInput req, AltColdChainRepository r, CancellationToken ct) => { var (ok, c, e, d) = await r.TransferBatchAsync(id, req, ct); return ok ? Results.Ok(d) : Results.Json(new { error = e }, statusCode: c); });
api.MapGet("/batches/{id:int}/transfers", async (int id, AltColdChainRepository r, CancellationToken ct) => (await r.GetBatchTransfersAsync(id, ct)) is { } list ? Results.Ok(list) : Results.NotFound(new { error = "Batch not found" }));
api.MapPost("/imports/readings-csv", async (HttpRequest httpReq, AltColdChainRepository r, CancellationToken ct) =>
{
    var keyValues = httpReq.Headers["Idempotency-Key"];
    if (keyValues.Count > 1) return Results.Json(new { error = "Duplicate Idempotency-Key headers are not allowed." }, statusCode: 400);
    var key = keyValues.FirstOrDefault() ?? "";
    string csv;
    string op = httpReq.Headers["X-Operator-Id"].FirstOrDefault() ?? "csv-importer";
    if (httpReq.ContentType?.Contains("application/json", StringComparison.OrdinalIgnoreCase) == true)
    {
        CsvReqInput? body;
        try
        {
            body = await httpReq.ReadFromJsonAsync<CsvReqInput>(ct);
        }
        catch (System.Text.Json.JsonException)
        {
            return Results.Json(new { error = "Malformed JSON request body." }, statusCode: 400);
        }
        csv = body?.CsvContent ?? "";
        if (!string.IsNullOrWhiteSpace(body?.OperatorId)) op = body.OperatorId!;
    }
    else
    {
        using var reader = new StreamReader(httpReq.Body);
        csv = await reader.ReadToEndAsync(ct);
    }
    var (ok, c, e, d) = await r.ImportReadingsCsvAsync(key, csv, op, ct);
    return ok ? Results.Json(d, statusCode: c) : Results.Json(new { error = e }, statusCode: c);
});
api.MapGet("/dashboard/summary", async (AltColdChainRepository r, CancellationToken ct) => Results.Ok(await r.GetDashboardAsync(ct)));
api.MapGet("/inspections", async (int? page, int? pageSize, bool? outOfRangeOnly, AltColdChainRepository r, CancellationToken ct) => Results.Ok(await r.GetInspectionsAsync(page ?? 1, pageSize ?? 20, outOfRangeOnly, ct)));
api.MapGet("/sensors", async (AltColdChainRepository r, CancellationToken ct) => Results.Ok(await r.GetSensorsAsync(ct)));
api.MapPost("/sensors/{id:int}/calibrations", async (int id, CalibrationInput req, AltColdChainRepository r, CancellationToken ct) => { var (ok, c, e, d) = await r.AddCalibrationAsync(id, req, ct); return ok ? Results.Created($"/api/sensors/{id}/calibrations/{d!.Id}", d) : Results.Json(new { error = e }, statusCode: c); });
api.MapGet("/audit-logs", async (int? limit, AltColdChainRepository r, CancellationToken ct) => Results.Ok(await r.GetAuditLogsAsync(limit ?? 100, ct)));
api.MapGet("/batches/{id:int}/report", async (int id, AltColdChainRepository r, CancellationToken ct) => (await r.GetBatchReportAsync(id, ct)) is { } rp ? Results.Ok(rp) : Results.NotFound(new { error = "Batch not found" }));

app.MapHub<AltColdChainHub>("/hubs/coldchain");
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();
