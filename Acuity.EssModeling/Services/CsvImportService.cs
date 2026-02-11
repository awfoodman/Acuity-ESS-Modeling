using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Acuity.EssModeling.Data;
using Acuity.EssModeling.Data.Entities;

namespace Acuity.EssModeling.Services;

public class CsvImportResult
{
    public bool Success { get; set; }
    public int RecordCount { get; set; }
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public List<string> Warnings { get; set; } = new();
    public string? Error { get; set; }
    public int? DatasetId { get; set; }
    public MicrogridConfig? ExtractedConfig { get; set; }
}

public class CsvImportService
{
    private readonly IDbContextFactory<EssModelingDbContext> _dbFactory;

    public CsvImportService(IDbContextFactory<EssModelingDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    /// <summary>
    /// Import a CSV file in the ETB Output format.
    /// Detects the "Interval Data" marker, parses header metadata and 15-minute data.
    /// </summary>
    public async Task<CsvImportResult> ImportAsync(int projectId, string fileName, Stream fileStream)
    {
        var result = new CsvImportResult();

        try
        {
            using var reader = new StreamReader(fileStream);
            var lines = new List<string>();
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                lines.Add(line);
            }

            // --- Phase 1: Extract config from header ---
            var config = ExtractMicrogridConfig(lines, projectId);
            result.ExtractedConfig = config;

            // --- Phase 2: Find interval data section ---
            int dataStartIndex = -1;
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].StartsWith("Interval Data", StringComparison.OrdinalIgnoreCase))
                {
                    dataStartIndex = i;
                    break;
                }
            }

            if (dataStartIndex < 0)
            {
                result.Error = "Could not find 'Interval Data' section marker in CSV.";
                return result;
            }

            // Find the header row (Date,Time,...)
            int headerIndex = -1;
            for (int i = dataStartIndex; i < Math.Min(dataStartIndex + 10, lines.Count); i++)
            {
                if (lines[i].StartsWith("Date,", StringComparison.OrdinalIgnoreCase) ||
                    lines[i].Contains("Date,Time,", StringComparison.OrdinalIgnoreCase))
                {
                    headerIndex = i;
                    break;
                }
            }

            if (headerIndex < 0)
            {
                result.Error = "Could not find interval data header row (Date,Time,...).";
                return result;
            }

            // --- Phase 3: Parse interval data ---
            var dataPoints = new List<IntervalDataPoint>();
            for (int i = headerIndex + 1; i < lines.Count; i++)
            {
                var parts = lines[i].Split(',');
                if (parts.Length < 6 || string.IsNullOrWhiteSpace(parts[0]))
                    continue;

                if (!TryParseDateTime(parts[0].Trim(), parts[1].Trim(), out var timestamp))
                    continue;

                if (!double.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var loadKw))
                    continue;

                double.TryParse(parts[3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var pvKw);
                double.TryParse(parts[4].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var batteryPower);
                double.TryParse(parts[5].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var soc);
                double.TryParse(parts.Length > 6 ? parts[6].Trim() : "0", NumberStyles.Float, CultureInfo.InvariantCulture, out var netDemand);

                dataPoints.Add(new IntervalDataPoint
                {
                    Timestamp = timestamp,
                    LoadKw = loadKw,
                    PvKw = pvKw,
                    BatteryPowerKw = batteryPower,
                    BatterySoc = soc,
                    NetDemandKw = netDemand
                });
            }

            if (dataPoints.Count == 0)
            {
                result.Error = "No valid interval data rows found.";
                return result;
            }

            // Validate 15-minute intervals
            var sorted = dataPoints.OrderBy(d => d.Timestamp).ToList();
            int gapCount = 0;
            for (int i = 1; i < sorted.Count; i++)
            {
                var delta = sorted[i].Timestamp - sorted[i - 1].Timestamp;
                if (delta != TimeSpan.FromMinutes(15))
                    gapCount++;
            }
            if (gapCount > 0)
                result.Warnings.Add($"{gapCount} interval gap(s) detected in data.");

            // --- Phase 4: Persist ---
            using var db = await _dbFactory.CreateDbContextAsync();
            var dataset = new IntervalDataset
            {
                ProjectId = projectId,
                FileName = fileName,
                UploadedUtc = DateTime.UtcNow,
                RecordCount = sorted.Count,
                StartDate = sorted.First().Timestamp,
                EndDate = sorted.Last().Timestamp
            };
            db.IntervalDatasets.Add(dataset);
            await db.SaveChangesAsync();

            // Set dataset ID on all points
            foreach (var dp in sorted)
                dp.DatasetId = dataset.Id;

            // Bulk insert in batches
            const int batchSize = 5000;
            for (int i = 0; i < sorted.Count; i += batchSize)
            {
                var batch = sorted.Skip(i).Take(batchSize);
                db.IntervalDataPoints.AddRange(batch);
                await db.SaveChangesAsync();
            }

            // Create v0 baseline model version with "no battery" results
            var baselineResults = ComputeBaselineResults(sorted);
            var baseline = new ModelVersion
            {
                ProjectId = projectId,
                VersionNumber = 0,
                Label = "Baseline (No Optimization)",
                Status = ModelStatus.Complete,
                CreatedUtc = DateTime.UtcNow,
                CompletedUtc = DateTime.UtcNow,
                ResultJson = baselineResults.ToJson()
            };
            db.ModelVersions.Add(baseline);
            await db.SaveChangesAsync();

            // Save extracted config if present
            if (config != null)
            {
                var existingConfig = await db.MicrogridConfigs
                    .FirstOrDefaultAsync(c => c.ProjectId == projectId);
                if (existingConfig == null)
                {
                    db.MicrogridConfigs.Add(config);
                    await db.SaveChangesAsync();
                }
            }

            result.Success = true;
            result.RecordCount = sorted.Count;
            result.StartDate = sorted.First().Timestamp;
            result.EndDate = sorted.Last().Timestamp;
            result.DatasetId = dataset.Id;
        }
        catch (Exception ex)
        {
            result.Error = $"Import failed: {ex.Message}";
        }

        return result;
    }

    /// <summary>
    /// Extract microgrid configuration from CSV header section.
    /// </summary>
    private MicrogridConfig? ExtractMicrogridConfig(List<string> lines, int projectId)
    {
        var config = new MicrogridConfig { ProjectId = projectId };
        bool found = false;

        foreach (var line in lines.Take(130))
        {
            var parts = line.Split(',');
            if (parts.Length < 4) continue;

            var label = parts[0].Trim();
            var value = parts[3].Trim();

            switch (label)
            {
                case "Power Rating (kW-DC)":
                    if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var kwdc))
                    { config.SolarCapacityKwDc = kwdc; found = true; }
                    break;
                case "Power Rating (kW-AC)":
                    if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var kwac))
                    { config.SolarCapacityKwAc = kwac; found = true; }
                    break;
                case "Total Energy Capacity (kWh)":
                    if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var eKwh))
                    { config.BatteryEnergyCapacityKwh = eKwh; found = true; }
                    break;
                case "Max Discharge Power (kW)":
                    if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var dischKw))
                    { config.BatteryMaxDischargePowerKw = dischKw; config.BatteryMaxChargePowerKw = dischKw; found = true; }
                    break;
                case "Tilt":
                    if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var tilt))
                    { config.SolarTilt = tilt; }
                    break;
            }

            // Stop parsing once we're past the header
            if (label.StartsWith("Interval Data", StringComparison.OrdinalIgnoreCase))
                break;
        }

        return found ? config : null;
    }

    private static bool TryParseDateTime(string date, string time, out DateTime result)
    {
        // Handles formats: "1/1/2025" + "00:00", "01/01/2025" + "00:15"
        var combined = $"{date} {time}";
        return DateTime.TryParse(combined, CultureInfo.InvariantCulture, DateTimeStyles.None, out result);
    }

    /// <summary>
    /// Compute baseline "no battery" results from interval data.
    /// Uses the same rate structure as the optimizer for apples-to-apples comparison.
    /// </summary>
    private static OptimizationResults ComputeBaselineResults(List<IntervalDataPoint> sorted)
    {
        const double energyRate = 0.24;   // $/kWh — matches optimizer placeholder
        const double demandRate = 15.0;   // $/kW  — matches optimizer placeholder
        const double intervalHours = 0.25; // 15-minute intervals

        var monthlySummaries = new List<MonthlySummary>();
        double totalEnergyCost = 0, totalDemandCost = 0, totalPvKwh = 0;

        foreach (var monthGroup in sorted.GroupBy(dp => dp.Timestamp.Month).OrderBy(g => g.Key))
        {
            double loadKwh = 0, pvKwh = 0, peakDemandKw = 0;

            foreach (var dp in monthGroup)
            {
                loadKwh += dp.LoadKw * intervalHours;
                pvKwh += dp.PvKw * intervalHours;
                var netLoad = Math.Max(0, dp.LoadKw - dp.PvKw);
                if (netLoad > peakDemandKw) peakDemandKw = netLoad;
            }

            var netDemandKwh = Math.Max(0, loadKwh - pvKwh);
            var energyCost = netDemandKwh * energyRate;
            var demandCost = peakDemandKw * demandRate;

            var monthName = new DateTime(2025, monthGroup.Key, 1).ToString("MMMM");
            monthlySummaries.Add(new MonthlySummary
            {
                Month = monthGroup.Key,
                MonthName = monthName,
                LoadKwh = loadKwh,
                PvKwh = pvKwh,
                EssDischargeKwh = 0,
                EssChargeKwh = 0,
                NetDemandKwh = netDemandKwh,
                PeakDemandKw = peakDemandKw,
                EnergyCost = energyCost,
                DemandCost = demandCost,
                TotalCost = energyCost + demandCost
            });

            totalEnergyCost += energyCost;
            totalDemandCost += demandCost;
            totalPvKwh += pvKwh;
        }

        return new OptimizationResults
        {
            TotalEnergyCostBefore = totalEnergyCost,
            TotalEnergyCostAfter = totalEnergyCost,
            TotalDemandCostBefore = totalDemandCost,
            TotalDemandCostAfter = totalDemandCost,
            TotalEnergySavings = 0,     // No savings — this IS the baseline
            TotalDemandSavings = 0,
            TotalSavings = 0,
            PvGenerationKwh = totalPvKwh,
            EssDischargeKwh = 0,
            EssChargeKwh = 0,
            MonthlySummaries = monthlySummaries
        };
    }
}
