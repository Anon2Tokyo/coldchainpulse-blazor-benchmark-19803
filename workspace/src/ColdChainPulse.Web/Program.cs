using ColdChainPulse.Web.Components;
using ColdChainPulse.Web.Data;
using ColdChainPulse.Web.Endpoints;
using ColdChainPulse.Web.Services;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var dbPath = Environment.GetEnvironmentVariable("COLDCHAIN_DB_PATH");
var connStr = string.IsNullOrWhiteSpace(dbPath)
    ? builder.Configuration.GetConnectionString("ColdChainDb") ?? "Data Source=coldchain_pulse.db"
    : $"Data Source={dbPath}";

builder.Services.AddDbContext<ColdChainDbContext>(options => options.UseSqlite(connStr));
builder.Services.AddScoped<InspectionService>();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ColdChainDbContext>();
    var seedStr = Environment.GetEnvironmentVariable("SEED");
    int seed = int.TryParse(seedStr, out var parsed) ? parsed : builder.Configuration.GetValue<int>("ColdChain:Seed", 42);
    await SeedData.InitializeAsync(db, seed);
}

app.UseStaticFiles();
app.UseAntiforgery();

app.MapLegacyApi();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
