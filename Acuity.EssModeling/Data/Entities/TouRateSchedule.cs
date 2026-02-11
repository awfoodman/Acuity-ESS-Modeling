using System.Text.Json;

namespace Acuity.EssModeling.Data.Entities;

/// <summary>
/// Time-of-Use rate schedule based on PG&E B20P tariff structure.
/// Classifies each timestamp into a TOU period and returns the applicable rate.
/// </summary>
public class TouRateSchedule
{
    /// <summary>Season definitions. Summer = Jun–Sep, Winter = Oct–May.</summary>
    public static bool IsSummer(int month) => month >= 6 && month <= 9;

    // ── Energy Rates ($/kWh) ──
    // Based on PG&E B20P 2025 projected rates
    public double SummerPeakRate { get; set; } = 0.42;
    public double SummerPartialPeakRate { get; set; } = 0.28;
    public double SummerOffPeakRate { get; set; } = 0.14;

    public double WinterPeakRate { get; set; } = 0.38;
    public double WinterPartialPeakRate { get; set; } = 0.25;
    public double WinterOffPeakRate { get; set; } = 0.12;

    // ── Demand Rates ($/kW) ──
    public double SummerDemandRate { get; set; } = 22.0;
    public double WinterDemandRate { get; set; } = 12.0;

    // ── Standby Reservation ──
    /// <summary>Capacity reservation as fraction of max annual demand (typically 0.85).</summary>
    public double StandbyReservationFraction { get; set; } = 0.85;
    /// <summary>Monthly standby rate per kW of reserved capacity.</summary>
    public double StandbyRatePerKw { get; set; } = 0.0;  // 0 = not modeled

    /// <summary>
    /// Classify a timestamp into a TOU period.
    /// PG&E B20P: Peak 4–9 PM, Partial-Peak 2–4 PM & 9–11 PM (summer only), Off-Peak all other hours.
    /// </summary>
    public static TouPeriod GetPeriod(DateTime timestamp)
    {
        int hour = timestamp.Hour;
        bool summer = IsSummer(timestamp.Month);

        // Peak: 4:00 PM – 9:00 PM (16:00 – 20:59) — both seasons
        if (hour >= 16 && hour < 21)
            return TouPeriod.Peak;

        // Partial-Peak: Summer only — 2:00–4:00 PM (14–15) and 9:00–11:00 PM (21–22)
        if (summer && ((hour >= 14 && hour < 16) || (hour >= 21 && hour < 23)))
            return TouPeriod.PartialPeak;

        // Everything else is Off-Peak
        return TouPeriod.OffPeak;
    }

    /// <summary>Get the energy rate ($/kWh) for a given timestamp.</summary>
    public double GetEnergyRate(DateTime timestamp)
    {
        bool summer = IsSummer(timestamp.Month);
        return GetPeriod(timestamp) switch
        {
            TouPeriod.Peak => summer ? SummerPeakRate : WinterPeakRate,
            TouPeriod.PartialPeak => summer ? SummerPartialPeakRate : WinterPartialPeakRate,
            TouPeriod.OffPeak => summer ? SummerOffPeakRate : WinterOffPeakRate,
            _ => summer ? SummerOffPeakRate : WinterOffPeakRate
        };
    }

    /// <summary>Get the demand rate ($/kW) for a given month.</summary>
    public double GetDemandRate(int month)
    {
        return IsSummer(month) ? SummerDemandRate : WinterDemandRate;
    }

    /// <summary>Create a default B20P schedule.</summary>
    public static TouRateSchedule DefaultB20P() => new();

    public string ToJson() => JsonSerializer.Serialize(this);
    public static TouRateSchedule? FromJson(string? json)
        => string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<TouRateSchedule>(json);
}

public enum TouPeriod
{
    OffPeak,
    PartialPeak,
    Peak
}
