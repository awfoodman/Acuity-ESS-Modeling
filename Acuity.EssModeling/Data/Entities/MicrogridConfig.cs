namespace Acuity.EssModeling.Data.Entities;

public class MicrogridConfig
{
    public int Id { get; set; }
    public int ProjectId { get; set; }

    // Solar PV
    public double SolarCapacityKwDc { get; set; }
    public double SolarCapacityKwAc { get; set; }
    public double SolarDegradationRate { get; set; } = 0.004;
    public double SolarTilt { get; set; }
    public double SolarAzimuth { get; set; } = 180;

    // Battery / ESS
    public double BatteryEnergyCapacityKwh { get; set; }
    public double BatteryMaxDischargePowerKw { get; set; }
    public double BatteryMaxChargePowerKw { get; set; }
    public double BatteryEfficiency { get; set; } = 0.90;
    public double BatteryDegradationRate { get; set; } = 0.03;
    public double BatteryMinSoc { get; set; } = 0.10;
    public double BatteryMaxSoc { get; set; } = 1.0;

    // Grid Rules
    public bool NonExportRule { get; set; } = true;

    // Navigation
    public Project? Project { get; set; }
}
