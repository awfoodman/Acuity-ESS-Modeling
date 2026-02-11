using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Acuity.EssModeling.Data;
using Acuity.EssModeling.Data.Entities;
using Acuity.EssModeling.Hubs;

namespace Acuity.EssModeling.Services;

public class OptimizationService
{
    private readonly IDbContextFactory<EssModelingDbContext> _dbFactory;
    private readonly IHubContext<OptimizationHub> _hubContext;
    private readonly ILogger<OptimizationService> _logger;

    public OptimizationService(
        IDbContextFactory<EssModelingDbContext> dbFactory,
        IHubContext<OptimizationHub> hubContext,
        ILogger<OptimizationService> logger)
    {
        _dbFactory = dbFactory;
        _hubContext = hubContext;
        _logger = logger;
    }

    /// <summary>
    /// Run constraint-based battery dispatch optimization for a project.
    /// Broadcasts progress via SignalR.
    /// </summary>
    public async Task<ModelVersion> RunOptimizationAsync(
        int projectId,
        int datasetId,
        OptimizationConstraints constraints,
        string label = "Optimization")
    {
        using var db = await _dbFactory.CreateDbContextAsync();

        // Determine next version number
        var maxVersion = await db.ModelVersions
            .Where(v => v.ProjectId == projectId)
            .MaxAsync(v => (int?)v.VersionNumber) ?? 0;

        var modelVersion = new ModelVersion
        {
            ProjectId = projectId,
            VersionNumber = maxVersion + 1,
            Label = label,
            Status = ModelStatus.Running,
            CreatedUtc = DateTime.UtcNow,
            ConstraintJson = constraints.ToJson()
        };
        db.ModelVersions.Add(modelVersion);
        await db.SaveChangesAsync();

        var group = $"project-{projectId}";

        try
        {
            await _hubContext.Clients.Group(group)
                .SendAsync("OptimizationProgress", new { percent = 0, month = "Starting...", versionId = modelVersion.Id });

            // Load interval data
            var dataPoints = await db.IntervalDataPoints
                .Where(dp => dp.DatasetId == datasetId)
                .OrderBy(dp => dp.Timestamp)
                .ToListAsync();

            if (dataPoints.Count == 0)
                throw new InvalidOperationException("No interval data available for optimization.");

            // Run month-by-month dispatch optimization
            var monthlySummaries = new List<MonthlySummary>();
            var months = dataPoints.GroupBy(dp => dp.Timestamp.Month).OrderBy(g => g.Key);

            var touSchedule = constraints.GetTouSchedule();
            double totalEnergyCostBefore = 0, totalEnergyCostAfter = 0;
            double totalDemandCostBefore = 0, totalDemandCostAfter = 0;
            double totalPvKwh = 0, totalEssDischarge = 0, totalEssCharge = 0;
            int monthIndex = 0;
            int totalMonths = months.Count();

            // Calculate baseline energy cost (raw load × TOU rate per interval, no PV/ESS)
            foreach (var dp in dataPoints)
            {
                double rate = constraints.TouEnabled
                    ? touSchedule.GetEnergyRate(dp.Timestamp)
                    : 0.24;
                totalEnergyCostBefore += dp.LoadKw * 0.25 * rate;
            }

            // Calculate baseline demand cost (raw peak load, no PV/ESS)
            foreach (var monthGroup in months)
            {
                double baselinePeak = monthGroup.Max(dp => dp.LoadKw);
                double demandRate = constraints.TouEnabled
                    ? touSchedule.GetDemandRate(monthGroup.Key)
                    : 15.0;
                totalDemandCostBefore += baselinePeak * demandRate;
            }

            foreach (var monthGroup in months)
            {
                var monthData = monthGroup.OrderBy(dp => dp.Timestamp).ToList();
                var summary = CalculateMonthSummary(monthData, constraints, monthGroup.Key);
                monthlySummaries.Add(summary);

                totalEnergyCostAfter += summary.EnergyCost;
                totalPvKwh += summary.PvKwh;
                totalEssDischarge += summary.EssDischargeKwh;
                totalEssCharge += summary.EssChargeKwh;

                monthIndex++;
                int percent = (int)(monthIndex * 100.0 / totalMonths);

                await _hubContext.Clients.Group(group)
                    .SendAsync("OptimizationProgress", new
                    {
                        percent,
                        month = summary.MonthName,
                        versionId = modelVersion.Id
                    });

                // Small delay to allow UI to update
                await Task.Delay(100);
            }

            // Calculate demand cost after optimization
            totalDemandCostAfter = monthlySummaries.Sum(m => m.DemandCost);

            var results = new OptimizationResults
            {
                TotalEnergyCostBefore = totalEnergyCostBefore,
                TotalEnergyCostAfter = totalEnergyCostAfter,
                TotalDemandCostBefore = totalDemandCostBefore,
                TotalDemandCostAfter = totalDemandCostAfter,
                TotalEnergySavings = totalEnergyCostBefore - totalEnergyCostAfter,
                TotalDemandSavings = totalDemandCostBefore - totalDemandCostAfter,
                TotalSavings = (totalEnergyCostBefore - totalEnergyCostAfter) + (totalDemandCostBefore - totalDemandCostAfter),
                PvGenerationKwh = totalPvKwh,
                EssDischargeKwh = totalEssDischarge,
                EssChargeKwh = totalEssCharge,
                MonthlySummaries = monthlySummaries
            };

            modelVersion.ResultJson = results.ToJson();
            modelVersion.Status = ModelStatus.Complete;
            modelVersion.CompletedUtc = DateTime.UtcNow;
            db.ModelVersions.Update(modelVersion);
            await db.SaveChangesAsync();

            await _hubContext.Clients.Group(group)
                .SendAsync("OptimizationComplete", new
                {
                    versionId = modelVersion.Id,
                    totalSavings = results.TotalSavings
                });

            _logger.LogInformation("✓ Optimization v{Version} complete for project {ProjectId}. Savings: ${Savings:N0}",
                modelVersion.VersionNumber, projectId, results.TotalSavings);

            return modelVersion;
        }
        catch (Exception ex)
        {
            modelVersion.Status = ModelStatus.Error;
            modelVersion.ResultJson = $"{{\"error\": \"{ex.Message}\"}}";
            db.ModelVersions.Update(modelVersion);
            await db.SaveChangesAsync();

            _logger.LogError(ex, "✗ Optimization failed for project {ProjectId}", projectId);

            await _hubContext.Clients.Group(group)
                .SendAsync("OptimizationError", new { versionId = modelVersion.Id, error = ex.Message });

            throw;
        }
    }

    /// <summary>
    /// Run optimization in-memory without saving to the database.
    /// Used by AiOptimizationService for iterative trial runs.
    /// </summary>
    public OptimizationResults RunTrialOptimization(
        List<IntervalDataPoint> dataPoints,
        List<IGrouping<int, IntervalDataPoint>> months,
        OptimizationConstraints constraints)
    {
        var touSchedule = constraints.GetTouSchedule();
        var monthlySummaries = new List<MonthlySummary>();
        double totalEnergyCostBefore = 0, totalEnergyCostAfter = 0;
        double totalDemandCostBefore = 0, totalDemandCostAfter = 0;
        double totalPvKwh = 0, totalEssDischarge = 0, totalEssCharge = 0;

        // Baseline energy cost per interval (raw load, no PV/ESS)
        foreach (var dp in dataPoints)
        {
            double rate = constraints.TouEnabled
                ? touSchedule.GetEnergyRate(dp.Timestamp)
                : 0.24;
            totalEnergyCostBefore += dp.LoadKw * 0.25 * rate;
        }

        // Baseline demand cost per month (raw peak load, no PV/ESS)
        foreach (var monthGroup in months)
        {
            double baselinePeak = monthGroup.Max(dp => dp.LoadKw);
            double demandRate = constraints.TouEnabled
                ? touSchedule.GetDemandRate(monthGroup.Key)
                : 15.0;
            totalDemandCostBefore += baselinePeak * demandRate;
        }

        foreach (var monthGroup in months)
        {
            var monthData = monthGroup.OrderBy(dp => dp.Timestamp).ToList();
            var summary = CalculateMonthSummary(monthData, constraints, monthGroup.Key);
            monthlySummaries.Add(summary);

            totalEnergyCostAfter += summary.EnergyCost;
            totalPvKwh += summary.PvKwh;
            totalEssDischarge += summary.EssDischargeKwh;
            totalEssCharge += summary.EssChargeKwh;
        }

        totalDemandCostAfter = monthlySummaries.Sum(m => m.DemandCost);

        return new OptimizationResults
        {
            TotalEnergyCostBefore = totalEnergyCostBefore,
            TotalEnergyCostAfter = totalEnergyCostAfter,
            TotalDemandCostBefore = totalDemandCostBefore,
            TotalDemandCostAfter = totalDemandCostAfter,
            TotalEnergySavings = totalEnergyCostBefore - totalEnergyCostAfter,
            TotalDemandSavings = totalDemandCostBefore - totalDemandCostAfter,
            TotalSavings = (totalEnergyCostBefore - totalEnergyCostAfter) + (totalDemandCostBefore - totalDemandCostAfter),
            PvGenerationKwh = totalPvKwh,
            EssDischargeKwh = totalEssDischarge,
            EssChargeKwh = totalEssCharge,
            MonthlySummaries = monthlySummaries
        };
    }

    /// <summary>
    /// Calculate monthly summary from interval data with battery constraints applied.
    /// Supports demand-target peak shaving when MonthlyDemandTargetsKw is set.
    /// </summary>
    private MonthlySummary CalculateMonthSummary(
        List<IntervalDataPoint> data,
        OptimizationConstraints constraints,
        int month)
    {
        var touSchedule = constraints.GetTouSchedule();
        double loadKwh = 0, pvKwh = 0, essDischargeKwh = 0, essChargeKwh = 0;
        double netDemandKwh = 0, peakDemand = 0;
        double energyCost = 0;
        double soc = constraints.MaxSoc * constraints.BatteryEnergyCapacityKwh; // Start full
        double intervalHours = 0.25; // 15 minutes

        // Check for a demand target for this month
        double demandTarget = double.MaxValue;
        if (constraints.MonthlyDemandTargetsKw != null &&
            constraints.MonthlyDemandTargetsKw.TryGetValue(month, out var target) && target > 0)
        {
            demandTarget = target;
        }

        foreach (var dp in data)
        {
            double load = dp.LoadKw;
            double pv = dp.PvKw;
            double netLoad = load - pv;

            // Determine TOU period for dispatch decisions
            var touPeriod = TouRateSchedule.GetPeriod(dp.Timestamp);
            double batteryPower = DispatchBattery(netLoad, demandTarget, touPeriod,
                ref soc, constraints, intervalHours);

            if (batteryPower > 0)
                essDischargeKwh += batteryPower * intervalHours;
            else if (batteryPower < 0)
                essChargeKwh += -batteryPower * intervalHours;

            double netDemand = Math.Max(0, netLoad - batteryPower);
            loadKwh += load * intervalHours;
            pvKwh += pv * intervalHours;
            netDemandKwh += netDemand * intervalHours;
            peakDemand = Math.Max(peakDemand, netDemand);

            // Per-interval energy cost using TOU rate
            double rate = constraints.TouEnabled
                ? touSchedule.GetEnergyRate(dp.Timestamp)
                : 0.24;
            energyCost += netDemand * intervalHours * rate;
        }

        // Demand charge for this month using seasonal rate
        double demandRate = constraints.TouEnabled
            ? touSchedule.GetDemandRate(month)
            : 15.0;
        double demandCost = peakDemand * demandRate;

        return new MonthlySummary
        {
            Month = month,
            MonthName = new DateTime(2025, month, 1).ToString("MMMM"),
            LoadKwh = Math.Round(loadKwh, 1),
            PvKwh = Math.Round(pvKwh, 1),
            EssDischargeKwh = Math.Round(essDischargeKwh, 1),
            EssChargeKwh = Math.Round(essChargeKwh, 1),
            NetDemandKwh = Math.Round(netDemandKwh, 1),
            PeakDemandKw = Math.Round(peakDemand, 1),
            EnergyCost = Math.Round(energyCost, 2),
            DemandCost = Math.Round(demandCost, 2),
            TotalCost = Math.Round(energyCost + demandCost, 2)
        };
    }

    /// <summary>
    /// TOU-aware battery dispatch logic.
    /// Charges ONLY from excess PV (netLoad < 0). Never charges from grid.
    /// Returns positive for discharge, negative for charge.
    /// </summary>
    private static double DispatchBattery(
        double netLoad, double demandTarget, TouPeriod touPeriod,
        ref double soc, OptimizationConstraints c, double intervalHours)
    {
        double minSocEnergy = c.MinSoc * c.BatteryEnergyCapacityKwh;
        double maxSocEnergy = c.MaxSoc * c.BatteryEnergyCapacityKwh;

        // ── Always capture excess PV (netLoad < 0) regardless of mode ──
        if (netLoad < 0)
        {
            double excessPv = -netLoad;
            double maxCharge = Math.Min(c.BatteryMaxChargePowerKw,
                (maxSocEnergy - soc) / intervalHours);
            double chargePower = Math.Min(excessPv, Math.Max(0, maxCharge));
            soc += chargePower * intervalHours * c.BatteryEfficiency;
            return -chargePower;
        }

        // ── netLoad >= 0: decide whether to discharge ──
        if (demandTarget < double.MaxValue)
        {
            // Peak-shaving mode: discharge only when above target
            if (netLoad > demandTarget)
            {
                double needed = netLoad - demandTarget;
                double maxDischarge = Math.Min(c.BatteryMaxDischargePowerKw,
                    (soc - minSocEnergy) / intervalHours);
                if (c.NonExportRule)
                    maxDischarge = Math.Min(maxDischarge, netLoad);
                double discharge = Math.Min(needed, Math.Max(0, maxDischarge));
                soc -= discharge * intervalHours / c.BatteryEfficiency;
                return discharge;
            }
            // Below or at target: hold SOC
            return 0;
        }
        else if (c.TouEnabled)
        {
            // TOU mode (no demand target): discharge during peak/partial-peak only
            if (touPeriod == TouPeriod.Peak)
            {
                double maxDischarge = Math.Min(c.BatteryMaxDischargePowerKw,
                    (soc - minSocEnergy) / intervalHours);
                if (c.NonExportRule)
                    maxDischarge = Math.Min(maxDischarge, netLoad);
                double discharge = Math.Max(0, maxDischarge);
                soc -= discharge * intervalHours / c.BatteryEfficiency;
                return discharge;
            }
            else if (touPeriod == TouPeriod.PartialPeak)
            {
                double maxDischarge = Math.Min(c.BatteryMaxDischargePowerKw * 0.5,
                    (soc - minSocEnergy) / intervalHours);
                if (c.NonExportRule)
                    maxDischarge = Math.Min(maxDischarge, netLoad);
                double discharge = Math.Max(0, maxDischarge);
                soc -= discharge * intervalHours / c.BatteryEfficiency;
                return discharge;
            }
            // Off-peak: hold SOC (save for peak)
            return 0;
        }
        else
        {
            // Greedy mode (legacy, TOU disabled): discharge whenever load exists
            double maxDischarge = Math.Min(c.BatteryMaxDischargePowerKw,
                (soc - minSocEnergy) / intervalHours);
            if (c.NonExportRule)
                maxDischarge = Math.Min(maxDischarge, netLoad);
            double discharge = Math.Max(0, maxDischarge);
            soc -= discharge * intervalHours / c.BatteryEfficiency;
            return discharge;
        }
    }

    /// <summary>
    /// Suggest optimal demand targets per month using binary search.
    /// Finds the lowest peak demand the battery can sustain for each month.
    /// </summary>
    public async Task<Dictionary<int, double>> SuggestDemandTargetsAsync(
        int projectId, OptimizationConstraints constraints)
    {
        using var db = await _dbFactory.CreateDbContextAsync();

        var dataset = await db.IntervalDatasets
            .Where(d => d.ProjectId == projectId)
            .OrderByDescending(d => d.UploadedUtc)
            .FirstOrDefaultAsync();

        if (dataset == null)
        {
            _logger.LogWarning("SuggestDemandTargets: No dataset found for project {ProjectId}", projectId);
            return new Dictionary<int, double>();
        }

        var allData = await db.IntervalDataPoints
            .Where(dp => dp.DatasetId == dataset.Id)
            .OrderBy(dp => dp.Timestamp)
            .ToListAsync();

        _logger.LogInformation("SuggestDemandTargets: Dataset {DatasetId} has {Count} data points. Battery: {Capacity} kWh, {MaxDischarge} kW",
            dataset.Id, allData.Count, constraints.BatteryEnergyCapacityKwh, constraints.BatteryMaxDischargePowerKw);

        var targets = new Dictionary<int, double>();
        var months = allData.GroupBy(dp => dp.Timestamp.Month);

        foreach (var monthGroup in months)
        {
            var monthData = monthGroup.OrderBy(dp => dp.Timestamp).ToList();
            double peakWithoutBattery = monthData.Max(dp => Math.Max(0, dp.LoadKw - dp.PvKw));
            double target = FindOptimalTarget(monthData, constraints);
            targets[monthGroup.Key] = Math.Round(target, 0);
            _logger.LogInformation("  Month {Month}: Peak={Peak:N0} kW → Target={Target:N0} kW",
                monthGroup.Key, peakWithoutBattery, target);
        }

        return targets;
    }

    /// <summary>
    /// Binary search for the lowest achievable peak demand for a month.
    /// </summary>
    private static double FindOptimalTarget(
        List<IntervalDataPoint> data, OptimizationConstraints constraints)
    {
        // Upper bound: peak of (load - pv) with no battery
        double high = data.Max(dp => Math.Max(0, dp.LoadKw - dp.PvKw));
        double low = 0;
        const double intervalHours = 0.25;

        // Binary search: 20 iterations gives precision ~0.001% of range
        for (int i = 0; i < 20; i++)
        {
            double mid = (low + high) / 2;
            if (CanSustainTarget(data, constraints, mid, intervalHours))
                high = mid;
            else
                low = mid;
        }

        return Math.Ceiling(high); // Round up to nearest whole kW
    }

    /// <summary>
    /// Simulate whether the battery can sustain a given demand target for all intervals.
    /// </summary>
    private static bool CanSustainTarget(
        List<IntervalDataPoint> data, OptimizationConstraints c,
        double demandTarget, double intervalHours)
    {
        double soc = c.MaxSoc * c.BatteryEnergyCapacityKwh;
        double minSocEnergy = c.MinSoc * c.BatteryEnergyCapacityKwh;
        double maxSocEnergy = c.MaxSoc * c.BatteryEnergyCapacityKwh;

        foreach (var dp in data)
        {
            double netLoad = dp.LoadKw - dp.PvKw;

            if (netLoad > demandTarget)
            {
                double needed = netLoad - demandTarget;
                double maxDischarge = Math.Min(c.BatteryMaxDischargePowerKw,
                    (soc - minSocEnergy) / intervalHours);
                maxDischarge = Math.Max(0, maxDischarge);

                if (maxDischarge < needed - 0.1)
                    return false; // Can't meet the target

                soc -= needed * intervalHours / c.BatteryEfficiency;
            }
            else if (netLoad < 0)
            {
                double excessPv = -netLoad;
                double maxCharge = Math.Min(c.BatteryMaxChargePowerKw,
                    (maxSocEnergy - soc) / intervalHours);
                double chargePower = Math.Min(excessPv, Math.Max(0, maxCharge));
                soc += chargePower * intervalHours * c.BatteryEfficiency;
            }
        }

        return true;
    }

    /// <summary>
    /// Compute per-interval dispatch data for a single month.
    /// Used to render the interval chart on ModelResults.
    /// </summary>
    public async Task<IntervalDispatchResult> GetIntervalDispatchAsync(
        int projectId, int month, OptimizationConstraints? constraints)
    {
        using var db = await _dbFactory.CreateDbContextAsync();

        var dataset = await db.IntervalDatasets
            .Where(d => d.ProjectId == projectId)
            .OrderByDescending(d => d.UploadedUtc)
            .FirstOrDefaultAsync();

        if (dataset == null)
            return new IntervalDispatchResult();

        var data = await db.IntervalDataPoints
            .Where(dp => dp.DatasetId == dataset.Id && dp.Timestamp.Month == month)
            .OrderBy(dp => dp.Timestamp)
            .ToListAsync();

        if (data.Count == 0)
            return new IntervalDispatchResult();

        var points = new List<IntervalPoint>(data.Count);
        double soc = constraints != null
            ? constraints.MaxSoc * constraints.BatteryEnergyCapacityKwh
            : 0;
        const double intervalHours = 0.25;

        // Get demand target if set
        double demandTarget = double.MaxValue;
        if (constraints?.MonthlyDemandTargetsKw != null &&
            constraints.MonthlyDemandTargetsKw.TryGetValue(month, out var target) && target > 0)
        {
            demandTarget = target;
        }

        foreach (var dp in data)
        {
            double load = dp.LoadKw;
            double pv = dp.PvKw;
            double netLoad = load - pv;
            double batteryPower = 0;

            if (constraints != null)
            {
                var touPeriod = TouRateSchedule.GetPeriod(dp.Timestamp);
                batteryPower = DispatchBattery(netLoad, demandTarget, touPeriod, ref soc, constraints, intervalHours);
            }

            double netDemand = Math.Max(0, netLoad - batteryPower);
            double socPercent = constraints != null && constraints.BatteryEnergyCapacityKwh > 0
                ? Math.Round(soc / constraints.BatteryEnergyCapacityKwh * 100, 1)
                : 0;

            points.Add(new IntervalPoint
            {
                Timestamp = dp.Timestamp.ToString("MMM d HH:mm"),
                LoadKw = Math.Round(load, 1),
                PvKw = Math.Round(pv, 1),
                BatteryKw = Math.Round(batteryPower, 1),
                NetDemandKw = Math.Round(netDemand, 1),
                SocPercent = socPercent
            });
        }

        // Compute peak demand values
        double peakBefore = points.Count > 0 ? points.Max(p => Math.Max(0, p.LoadKw - p.PvKw)) : 0;
        double peakAfter = points.Count > 0 ? points.Max(p => p.NetDemandKw) : 0;
        double demandRate = constraints != null && constraints.TouEnabled
            ? constraints.GetTouSchedule().GetDemandRate(month)
            : 15.0;

        return new IntervalDispatchResult
        {
            Points = points,
            PeakDemandBefore = Math.Round(peakBefore, 1),
            PeakDemandAfter = Math.Round(peakAfter, 1),
            DemandRate = demandRate,
            DemandCostSavings = Math.Round((peakBefore - peakAfter) * demandRate, 2),
            DemandTargetKw = demandTarget < double.MaxValue ? Math.Round(demandTarget, 1) : null
        };
    }
}

public class IntervalDispatchResult
{
    public List<IntervalPoint> Points { get; set; } = new();
    public double PeakDemandBefore { get; set; }
    public double PeakDemandAfter { get; set; }
    public double DemandRate { get; set; }
    public double DemandCostSavings { get; set; }
    public double? DemandTargetKw { get; set; }
}

public class IntervalPoint
{
    public string Timestamp { get; set; } = "";
    public double LoadKw { get; set; }
    public double PvKw { get; set; }
    public double BatteryKw { get; set; }
    public double NetDemandKw { get; set; }
    public double SocPercent { get; set; }
}
