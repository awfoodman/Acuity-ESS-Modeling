namespace Acuity.EssModeling.Data.Entities;

public class UtilityRate
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Utility { get; set; } = string.Empty;
    public string RateSchedule { get; set; } = string.Empty;

    // Navigation
    public Project? Project { get; set; }
    public List<RatePeriod> Periods { get; set; } = new();
}

public class RatePeriod
{
    public int Id { get; set; }
    public int UtilityRateId { get; set; }
    public string Name { get; set; } = string.Empty;       // e.g. "On-Peak", "Off-Peak", "Part-Peak"
    public int StartHour { get; set; }
    public int EndHour { get; set; }
    public double EnergyRatePerKwh { get; set; }
    public double DemandRatePerKw { get; set; }
    public string Months { get; set; } = "1-12";            // e.g. "6-9" for summer

    // Navigation
    public UtilityRate? UtilityRate { get; set; }
}
