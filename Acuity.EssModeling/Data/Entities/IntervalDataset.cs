namespace Acuity.EssModeling.Data.Entities;

public class IntervalDataset
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public DateTime UploadedUtc { get; set; } = DateTime.UtcNow;
    public int RecordCount { get; set; }
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }

    // Navigation
    public Project? Project { get; set; }
    public List<IntervalDataPoint> DataPoints { get; set; } = new();
}

public class IntervalDataPoint
{
    public long Id { get; set; }
    public int DatasetId { get; set; }
    public DateTime Timestamp { get; set; }
    public double LoadKw { get; set; }          // Current Demand
    public double PvKw { get; set; }            // Solar PV Power
    public double BatteryPowerKw { get; set; }  // Battery Power (+ = discharge)
    public double BatterySoc { get; set; }      // Battery SOC (0-1)
    public double NetDemandKw { get; set; }     // Net Demand

    // Navigation (no back-reference to dataset for bulk perf)
}
