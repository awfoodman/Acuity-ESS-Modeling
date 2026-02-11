using Microsoft.EntityFrameworkCore;
using Acuity.EssModeling.Data;
using Acuity.EssModeling.Data.Entities;

namespace Acuity.EssModeling.Services;

public class ModelComparisonService
{
    private readonly IDbContextFactory<EssModelingDbContext> _dbFactory;

    public ModelComparisonService(IDbContextFactory<EssModelingDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task<ModelVersion?> GetVersionAsync(int versionId)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        return await db.ModelVersions.FindAsync(versionId);
    }

    public async Task<List<ModelVersion>> GetVersionsForProjectAsync(int projectId)
    {
        using var db = await _dbFactory.CreateDbContextAsync();
        return await db.ModelVersions
            .Where(v => v.ProjectId == projectId)
            .OrderBy(v => v.VersionNumber)
            .ToListAsync();
    }

    /// <summary>
    /// Compare two model versions and compute deltas.
    /// </summary>
    public ComparisonResult CompareVersions(ModelVersion baseline, ModelVersion comparison)
    {
        var baseResults = OptimizationResults.FromJson(baseline.ResultJson);
        var compResults = OptimizationResults.FromJson(comparison.ResultJson);

        if (baseResults == null || compResults == null)
            return new ComparisonResult { Error = "Cannot compare — one or both versions have no results." };

        return new ComparisonResult
        {
            BaselineVersion = baseline.VersionNumber,
            ComparisonVersion = comparison.VersionNumber,
            BaselineLabel = baseline.Label,
            ComparisonLabel = comparison.Label,
            EnergySavingsDelta = compResults.TotalEnergySavings - baseResults.TotalEnergySavings,
            DemandSavingsDelta = compResults.TotalDemandSavings - baseResults.TotalDemandSavings,
            TotalSavingsDelta = compResults.TotalSavings - baseResults.TotalSavings,
            PvGenerationDelta = compResults.PvGenerationKwh - baseResults.PvGenerationKwh,
            EssDischargeDelta = compResults.EssDischargeKwh - baseResults.EssDischargeKwh,
            BaselineResults = baseResults,
            ComparisonResults = compResults
        };
    }
}

public class ComparisonResult
{
    public string? Error { get; set; }
    public int BaselineVersion { get; set; }
    public int ComparisonVersion { get; set; }
    public string BaselineLabel { get; set; } = "";
    public string ComparisonLabel { get; set; } = "";
    public double EnergySavingsDelta { get; set; }
    public double DemandSavingsDelta { get; set; }
    public double TotalSavingsDelta { get; set; }
    public double PvGenerationDelta { get; set; }
    public double EssDischargeDelta { get; set; }
    public OptimizationResults? BaselineResults { get; set; }
    public OptimizationResults? ComparisonResults { get; set; }
}
