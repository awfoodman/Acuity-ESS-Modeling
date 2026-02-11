using Microsoft.EntityFrameworkCore;
using Acuity.EssModeling.Data;
using Acuity.EssModeling.Services;
using Acuity.EssModeling.Data.Entities;
using Acuity.EssModeling.Hubs;
using Acuity.EssModeling.Components;

var builder = WebApplication.CreateBuilder(args);

// Blazor Server
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// SignalR
builder.Services.AddSignalR(options =>
{
    options.KeepAliveInterval = TimeSpan.FromSeconds(15);
    options.ClientTimeoutInterval = TimeSpan.FromSeconds(60);
    options.MaximumReceiveMessageSize = 10 * 1024 * 1024; // 10 MB for large CSV uploads
});

// EF Core + SQLite
var dbPath = Path.Combine(builder.Environment.ContentRootPath, "..", "db", "ess-modeling");
Directory.CreateDirectory(dbPath);
var connectionString = $"Data Source={Path.Combine(dbPath, "ess_modeling.sqlite")}";
builder.Services.AddDbContextFactory<EssModelingDbContext>(options =>
    options.UseSqlite(connectionString));

// Application services
builder.Services.AddScoped<ProjectService>();
builder.Services.AddScoped<CsvImportService>();
builder.Services.AddScoped<OptimizationService>();
builder.Services.AddScoped<ModelComparisonService>();
builder.Services.AddSingleton<AppConfigService>();
builder.Services.AddScoped<AiOptimizationService>();

// Port
builder.WebHost.UseUrls("http://localhost:6800");

var app = builder.Build();

// Auto-migrate on startup
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<EssModelingDbContext>>()
        .CreateDbContext();
    db.Database.EnsureCreated();

    // Backfill v0 baselines that are missing ResultJson
    var missingBaselines = db.ModelVersions
        .Where(v => v.VersionNumber == 0 && v.ResultJson == null)
        .ToList();

    foreach (var baseline in missingBaselines)
    {
        var dataset = db.IntervalDatasets
            .Where(d => d.ProjectId == baseline.ProjectId)
            .OrderByDescending(d => d.UploadedUtc)
            .FirstOrDefault();
        if (dataset == null) continue;

        var points = db.IntervalDataPoints
            .Where(dp => dp.DatasetId == dataset.Id)
            .OrderBy(dp => dp.Timestamp)
            .ToList();
        if (points.Count == 0) continue;

        const double energyRate = 0.24;
        const double demandRate = 15.0;
        const double intervalHours = 0.25;
        var summaries = new List<MonthlySummary>();
        double totalEnergyCost = 0, totalDemandCost = 0, totalPvKwh = 0;

        foreach (var mg in points.GroupBy(dp => dp.Timestamp.Month).OrderBy(g => g.Key))
        {
            double loadKwh = 0, pvKwh = 0, peak = 0;
            foreach (var dp in mg)
            {
                loadKwh += dp.LoadKw * intervalHours;
                pvKwh += dp.PvKw * intervalHours;
                var net = Math.Max(0, dp.LoadKw - dp.PvKw);
                if (net > peak) peak = net;
            }
            var netKwh = Math.Max(0, loadKwh - pvKwh);
            var eCost = netKwh * energyRate;
            var dCost = peak * demandRate;
            summaries.Add(new MonthlySummary
            {
                Month = mg.Key,
                MonthName = new DateTime(2025, mg.Key, 1).ToString("MMMM"),
                LoadKwh = loadKwh, PvKwh = pvKwh, NetDemandKwh = netKwh,
                PeakDemandKw = peak, EnergyCost = eCost, DemandCost = dCost,
                TotalCost = eCost + dCost
            });
            totalEnergyCost += eCost;
            totalDemandCost += dCost;
            totalPvKwh += pvKwh;
        }

        baseline.ResultJson = new OptimizationResults
        {
            TotalEnergyCostBefore = totalEnergyCost, TotalEnergyCostAfter = totalEnergyCost,
            TotalDemandCostBefore = totalDemandCost, TotalDemandCostAfter = totalDemandCost,
            PvGenerationKwh = totalPvKwh, MonthlySummaries = summaries
        }.ToJson();

        db.ModelVersions.Update(baseline);
    }

    if (missingBaselines.Count > 0)
        db.SaveChanges();
}

app.UseStaticFiles();
app.UseAntiforgery();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.MapHub<OptimizationHub>("/hubs/optimization");

app.Run();
