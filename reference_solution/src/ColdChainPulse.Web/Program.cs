using ColdChainPulse.Web.Components;
using ColdChainPulse.Web.Data;
using ColdChainPulse.Web.Endpoints;
using ColdChainPulse.Web.Hubs;
using ColdChainPulse.Web.Services;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var dbPath = Environment.GetEnvironmentVariable("COLDCHAIN_DB_PATH");
var connStr = string.IsNullOrWhiteSpace(dbPath)
    ? builder.Configuration.GetConnectionString("ColdChainDb") ?? "Data Source=coldchain_pulse.db"
    : $"Data Source={dbPath}";

var busyTimeoutInterceptor = new SqliteBusyTimeoutInterceptor();
builder.Services.AddDbContextFactory<ColdChainDbContext>(options =>
    options.UseSqlite(connStr).AddInterceptors(busyTimeoutInterceptor));
builder.Services.AddSingleton<SqliteWriteGate>();
builder.Services.AddSingleton<IColdChainEventBroadcaster, SignalRColdChainBroadcaster>();
builder.Services.AddScoped<ColdChainOperationsService>();
builder.Services.AddSignalR();
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var app = builder.Build();

{
    var dbFactory = app.Services.GetRequiredService<IDbContextFactory<ColdChainDbContext>>();
    await using var db = await dbFactory.CreateDbContextAsync();
    var seedStr = Environment.GetEnvironmentVariable("SEED");
    int seed = int.TryParse(seedStr, out var parsed) ? parsed : builder.Configuration.GetValue<int>("ColdChain:Seed", 42);
    await SeedData.InitializeAsync(db, seed);
}

app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (BadHttpRequestException)
    {
        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "Invalid request payload." });
        }
    }
});

app.UseStaticFiles();
app.UseAntiforgery();

app.MapColdChainApi();
app.MapHub<ColdChainHub>("/hubs/coldchain");

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
