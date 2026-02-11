using System.Text.Json;

namespace Acuity.EssModeling.Data.Entities;

public enum ModelStatus
{
    Pending,
    Running,
    Complete,
    Error
}

public class ModelVersion
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public int VersionNumber { get; set; }          // 0 = baseline, 1 = first optimization, 2+ = alternatives
    public string Label { get; set; } = string.Empty;   // e.g. "Baseline", "Initial Optimization", "Reduced SOC"
    public ModelStatus Status { get; set; } = ModelStatus.Pending;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedUtc { get; set; }

    // Constraint/result data stored as JSON for flexibility
    public string? ConstraintJson { get; set; }
    public string? ResultJson { get; set; }

    // Navigation
    public Project? Project { get; set; }
}

/// <summary>
/// Constraint parameters for an optimization run.
/// Serialized to ModelVersion.ConstraintJson.
/// </summary>
public class OptimizationConstraints
{
    public double BatteryMaxDischargePowerKw { get; set; }
    public double BatteryMaxChargePowerKw { get; set; }
    public double BatteryEnergyCapacityKwh { get; set; }
    public double BatteryEfficiency { get; set; } = 0.90;
    public double MinSoc { get; set; } = 0.10;
    public double MaxSoc { get; set; } = 1.0;
    public bool NonExportRule { get; set; } = true;

    /// <summary>
    /// Per-month demand targets in kW (key = month 1-12).
    /// When set, the optimizer uses peak-shaving dispatch to keep demand ≤ target.
    /// When null/empty, uses greedy dispatch.
    /// </summary>
    public Dictionary<int, double>? MonthlyDemandTargetsKw { get; set; }

    /// <summary>Enable TOU-aware costing and dispatch.</summary>
    public bool TouEnabled { get; set; } = true;

    /// <summary>TOU schedule as JSON. Defaults to B20P if null.</summary>
    public string? TouScheduleJson { get; set; }

    /// <summary>Helper: get the TOU schedule object (default B20P).</summary>
    public TouRateSchedule GetTouSchedule()
    {
        if (!TouEnabled) return TouRateSchedule.DefaultB20P();
        return TouRateSchedule.FromJson(TouScheduleJson) ?? TouRateSchedule.DefaultB20P();
    }

    public string ToJson() => JsonSerializer.Serialize(this);
    public static OptimizationConstraints? FromJson(string? json)
        => string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<OptimizationConstraints>(json);
}

/// <summary>
/// Results summary for an optimization run.
/// Serialized to ModelVersion.ResultJson.
/// </summary>
public class OptimizationResults
{
    public double TotalEnergyCostBefore { get; set; }
    public double TotalEnergyCostAfter { get; set; }
    public double TotalDemandCostBefore { get; set; }
    public double TotalDemandCostAfter { get; set; }
    public double TotalEnergySavings { get; set; }
    public double TotalDemandSavings { get; set; }
    public double TotalSavings { get; set; }
    public double PvGenerationKwh { get; set; }
    public double EssDischargeKwh { get; set; }
    public double EssChargeKwh { get; set; }
    public List<MonthlySummary> MonthlySummaries { get; set; } = new();

    public string ToJson() => JsonSerializer.Serialize(this);
    public static OptimizationResults? FromJson(string? json)
        => string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<OptimizationResults>(json);
}

public class MonthlySummary
{
    public int Month { get; set; }
    public string MonthName { get; set; } = string.Empty;
    public double LoadKwh { get; set; }
    public double PvKwh { get; set; }
    public double EssDischargeKwh { get; set; }
    public double EssChargeKwh { get; set; }
    public double NetDemandKwh { get; set; }
    public double PeakDemandKw { get; set; }
    public double EnergyCost { get; set; }
    public double DemandCost { get; set; }
    public double TotalCost { get; set; }
}
