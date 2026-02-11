using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Acuity.EssModeling.Data;
using Acuity.EssModeling.Data.Entities;
using Acuity.EssModeling.Hubs;

namespace Acuity.EssModeling.Services;

/// <summary>
/// AI-powered iterative optimization. Runs two parallel strategies —
/// energy-only and energy + demand reduction — each for 10 iterations,
/// then saves the single best result.
/// </summary>
public class AiOptimizationService
{
    private readonly OptimizationService _optimizationService;
    private readonly AppConfigService _configService;
    private readonly IDbContextFactory<EssModelingDbContext> _dbFactory;
    private readonly IHubContext<OptimizationHub> _hubContext;
    private readonly ILogger<AiOptimizationService> _logger;

    private const int IterationsPerStrategy = 10;
    private const int TotalSteps = IterationsPerStrategy * 2 + 1; // 10 per strategy + save

    public AiOptimizationService(
        OptimizationService optimizationService,
        AppConfigService configService,
        IDbContextFactory<EssModelingDbContext> dbFactory,
        IHubContext<OptimizationHub> hubContext,
        ILogger<AiOptimizationService> logger)
    {
        _optimizationService = optimizationService;
        _configService = configService;
        _dbFactory = dbFactory;
        _hubContext = hubContext;
        _logger = logger;
    }

    /// <summary>
    /// Run AI-assisted iterative optimization with dual strategy comparison.
    /// </summary>
    public async Task<ModelVersion> RunAiOptimizationAsync(
        int projectId,
        int datasetId,
        OptimizationConstraints initialConstraints,
        string label = "AI Optimization")
    {
        var group = $"project-{projectId}";
        var config = await _configService.LoadAsync();

        if (string.IsNullOrWhiteSpace(GetActiveApiKey(config)))
            throw new InvalidOperationException("No AI provider API key configured. Please configure one in Settings.");

        // Load interval data once
        using var db = await _dbFactory.CreateDbContextAsync();
        var dataPoints = await db.IntervalDataPoints
            .Where(dp => dp.DatasetId == datasetId)
            .OrderBy(dp => dp.Timestamp)
            .ToListAsync();

        if (dataPoints.Count == 0)
            throw new InvalidOperationException("No interval data available for optimization.");

        var months = dataPoints.GroupBy(dp => dp.Timestamp.Month).OrderBy(g => g.Key).ToList();

        // Compute baseline peaks per month (without battery)
        var baselinePeaks = new Dictionary<int, double>();
        foreach (var mg in months)
        {
            var peak = mg.Max(dp => Math.Max(0, dp.LoadKw - dp.PvKw));
            baselinePeaks[mg.Key] = Math.Round(peak, 1);
        }

        await BroadcastAiProgress(group, 0, TotalSteps, "Starting AI optimization — dual strategy...");

        // ── Strategy A: Energy + Demand Reduction ──
        _logger.LogInformation("═══ Strategy A: Energy + Demand Reduction ═══");
        var (bestConstraintsA, bestSavingsA, bestIterA) = await RunStrategyAsync(
            config, initialConstraints, dataPoints, months, baselinePeaks,
            group, "demand", 0);

        // ── Strategy B: Energy-Only (no demand targets) ──
        _logger.LogInformation("═══ Strategy B: Energy-Only ═══");
        var energyOnlyConstraints = CloneConstraints(initialConstraints);
        energyOnlyConstraints.MonthlyDemandTargetsKw = null; // No demand targets
        var (bestConstraintsB, bestSavingsB, bestIterB) = await RunStrategyAsync(
            config, energyOnlyConstraints, dataPoints, months, baselinePeaks,
            group, "energy", IterationsPerStrategy);

        // ── Pick the overall winner ──
        string winnerName;
        OptimizationConstraints winnerConstraints;
        double winnerSavings;
        int winnerIter;

        if (bestSavingsA >= bestSavingsB)
        {
            winnerName = "Energy+Demand";
            winnerConstraints = bestConstraintsA;
            winnerSavings = bestSavingsA;
            winnerIter = bestIterA;
        }
        else
        {
            winnerName = "Energy-Only";
            winnerConstraints = bestConstraintsB;
            winnerSavings = bestSavingsB;
            winnerIter = bestIterB;
        }

        _logger.LogInformation("Winner: {Strategy} (iteration {Iter}, ${Savings:N0})",
            winnerName, winnerIter, winnerSavings);

        await BroadcastAiProgress(group, TotalSteps - 1, TotalSteps,
            $"Saving best: {winnerName} run {winnerIter} — ${winnerSavings:N0}");

        // Save the winner
        var modelVersion = await _optimizationService.RunOptimizationAsync(
            projectId, datasetId, winnerConstraints,
            $"{label} ({winnerName}, best of {winnerIter}/10)");

        _logger.LogInformation("✓ AI Optimization complete for project {ProjectId}. Strategy: {Strategy}, Savings: ${Savings:N0}",
            projectId, winnerName, winnerSavings);

        return modelVersion;
    }

    /// <summary>
    /// Run a single strategy for 10 iterations, returning the best constraints + savings.
    /// </summary>
    private async Task<(OptimizationConstraints bestConstraints, double bestSavings, int bestIteration)> RunStrategyAsync(
        AppConfiguration config,
        OptimizationConstraints initialConstraints,
        List<IntervalDataPoint> dataPoints,
        List<IGrouping<int, IntervalDataPoint>> months,
        Dictionary<int, double> baselinePeaks,
        string group,
        string strategyType,
        int stepOffset)
    {
        OptimizationConstraints bestConstraints = CloneConstraints(initialConstraints);
        double bestSavings = double.MinValue;
        int bestIteration = 0;

        var currentConstraints = CloneConstraints(initialConstraints);
        var conversationHistory = new List<(string role, string content)>();
        var strategyLabel = strategyType == "demand" ? "Energy+Demand" : "Energy-Only";

        for (int iteration = 1; iteration <= IterationsPerStrategy; iteration++)
        {
            _logger.LogInformation("{Strategy} iteration {Iteration}/{Max}",
                strategyLabel, iteration, IterationsPerStrategy);

            // Run optimization trial (in-memory)
            var results = _optimizationService.RunTrialOptimization(dataPoints, months, currentConstraints);

            _logger.LogInformation("  {Strategy} #{Iter}: Savings=${Savings:N0} (Energy=${Energy:N0}, Demand=${Demand:N0})",
                strategyLabel, iteration, results.TotalSavings,
                results.TotalEnergySavings, results.TotalDemandSavings);

            // Track best
            if (results.TotalSavings > bestSavings)
            {
                bestSavings = results.TotalSavings;
                bestConstraints = CloneConstraints(currentConstraints);
                bestIteration = iteration;
            }

            var globalStep = stepOffset + iteration;
            await BroadcastAiProgress(group, globalStep, TotalSteps,
                $"{strategyLabel} {iteration}/{IterationsPerStrategy} — ${results.TotalSavings:N0}");

            // Last iteration — don't ask AI for more
            if (iteration == IterationsPerStrategy) break;

            // Ask AI for next set of adjustments
            var aiSuggestion = await GetAiSuggestionAsync(
                config, currentConstraints, results, baselinePeaks,
                iteration, strategyType, conversationHistory);

            if (aiSuggestion != null)
            {
                currentConstraints.MonthlyDemandTargetsKw = aiSuggestion;
                _logger.LogInformation("  AI targets: {Targets}",
                    string.Join(", ", aiSuggestion.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}:{kv.Value:N0}")));
            }
            else
            {
                // AI parse failure — perturb targets slightly to keep iterating
                _logger.LogWarning("  AI response unparseable, applying random perturbation");
                PerturbTargets(currentConstraints, baselinePeaks);
            }
        }

        return (bestConstraints, bestSavings, bestIteration);
    }

    // ── AI Provider Communication ──

    private async Task<Dictionary<int, double>?> GetAiSuggestionAsync(
        AppConfiguration config,
        OptimizationConstraints constraints,
        OptimizationResults results,
        Dictionary<int, double> baselinePeaks,
        int iteration,
        string strategyType,
        List<(string role, string content)> conversationHistory)
    {
        var prompt = BuildPrompt(constraints, results, baselinePeaks, iteration, strategyType);
        conversationHistory.Add(("user", prompt));

        try
        {
            string response;
            if (config.SelectedProvider == "gemini")
                response = await CallGeminiAsync(config, conversationHistory);
            else
                response = await CallOpenAiAsync(config, conversationHistory);

            conversationHistory.Add(("assistant", response));
            return ParseAiResponse(response);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AI provider call failed at iteration {Iter}", iteration);
            return null;
        }
    }

    private string BuildPrompt(
        OptimizationConstraints constraints,
        OptimizationResults results,
        Dictionary<int, double> baselinePeaks,
        int iteration,
        string strategyType)
    {
        var sb = new StringBuilder();
        var tou = constraints.GetTouSchedule();

        if (iteration == 1)
        {
            sb.AppendLine("You are an energy storage optimization expert. I will show you results from a battery dispatch simulation and you must suggest improved monthly demand targets to maximize total cost savings.");
            sb.AppendLine();

            if (strategyType == "energy")
            {
                sb.AppendLine("STRATEGY: ENERGY-ONLY OPTIMIZATION");
                sb.AppendLine("Focus on maximizing energy arbitrage savings by charging during off-peak hours (cheap rates) and discharging during peak hours (expensive rates). Set demand targets high to allow aggressive battery cycling for energy savings.");
            }
            else
            {
                sb.AppendLine("STRATEGY: ENERGY + DEMAND REDUCTION");
                sb.AppendLine("Focus on both demand charge reduction (peak shaving) AND energy savings. The battery charges during off-peak hours and discharges during peak. Set demand targets that balance peak shaving value against energy arbitrage value.");
            }

            sb.AppendLine();
            sb.AppendLine("BATTERY SPECIFICATIONS:");
            sb.AppendLine($"- Energy Capacity: {constraints.BatteryEnergyCapacityKwh:N0} kWh");
            sb.AppendLine($"- Max Discharge Power: {constraints.BatteryMaxDischargePowerKw:N0} kW");
            sb.AppendLine($"- Max Charge Power: {constraints.BatteryMaxChargePowerKw:N0} kW");
            sb.AppendLine($"- Round-trip Efficiency: {constraints.BatteryEfficiency:P0}");
            sb.AppendLine($"- SOC Range: {constraints.MinSoc:P0} to {constraints.MaxSoc:P0}");
            sb.AppendLine();
            sb.AppendLine("TOU RATE SCHEDULE (PG&E B20P):");
            sb.AppendLine("  Peak hours: 4:00 PM – 9:00 PM (both seasons)");
            sb.AppendLine("  Partial-Peak: 2:00–4:00 PM & 9:00–11:00 PM (summer only)");
            sb.AppendLine("  Off-Peak: all other hours");
            sb.AppendLine($"  Summer (Jun-Sep) energy rates: Peak=${tou.SummerPeakRate:F2}, Partial=${tou.SummerPartialPeakRate:F2}, Off-Peak=${tou.SummerOffPeakRate:F2}/kWh");
            sb.AppendLine($"  Winter (Oct-May) energy rates: Peak=${tou.WinterPeakRate:F2}, Partial=${tou.WinterPartialPeakRate:F2}, Off-Peak=${tou.WinterOffPeakRate:F2}/kWh");
            sb.AppendLine($"  Summer demand rate: ${tou.SummerDemandRate:F2}/kW/month");
            sb.AppendLine($"  Winter demand rate: ${tou.WinterDemandRate:F2}/kW/month");
            sb.AppendLine();
            sb.AppendLine("KEY INSIGHT: The 2025 rate structure heavily favors energy arbitrage (buy off-peak, sell peak). Lower demand targets force more peak shaving but may reduce cycling for energy arbitrage.");
            sb.AppendLine();
            sb.AppendLine("BASELINE PEAK DEMANDS (kW, without battery):");
            foreach (var kv in baselinePeaks.OrderBy(kv => kv.Key))
                sb.AppendLine($"  Month {kv.Key}: {kv.Value:N0} kW");
            sb.AppendLine();
        }

        sb.AppendLine($"ITERATION {iteration} OF {IterationsPerStrategy} RESULTS:");
        sb.AppendLine($"Total Savings: ${results.TotalSavings:N0}");
        sb.AppendLine($"Demand Savings: ${results.TotalDemandSavings:N0}");
        sb.AppendLine($"Energy Savings: ${results.TotalEnergySavings:N0}");
        sb.AppendLine();
        sb.AppendLine("MONTHLY BREAKDOWN:");
        sb.AppendLine("Month | Target kW | Peak kW | Demand$ | Energy$ | ESS Disch kWh | ESS Chrg kWh");
        sb.AppendLine("------|-----------|---------|---------|---------|---------------|-------------");

        foreach (var ms in results.MonthlySummaries.OrderBy(m => m.Month))
        {
            var targetKw = constraints.MonthlyDemandTargetsKw?.GetValueOrDefault(ms.Month, 0) ?? 0;
            sb.AppendLine($"  {ms.Month,2}  | {targetKw,9:N0} | {ms.PeakDemandKw,7:N0} | ${ms.DemandCost,6:N0} | ${ms.EnergyCost,6:N0} | {ms.EssDischargeKwh,13:N0} | {ms.EssChargeKwh,11:N0}");
        }

        sb.AppendLine();
        sb.AppendLine("IMPORTANT: You MUST provide new targets for ALL 10 iterations. Do NOT say 'converged' or 'optimal'.");
        sb.AppendLine("Always try different values. If targets were too aggressive (peak exceeded target), raise them slightly. If they were met easily, lower them to push harder.");
        sb.AppendLine("Consider that LOWER targets reduce demand charges but may limit energy arbitrage cycling.");
        sb.AppendLine();
        sb.AppendLine("RESPOND WITH ONLY a JSON object mapping month numbers (1-12) to target kW values. No explanation, no markdown, just JSON.");
        sb.AppendLine("Example: {\"1\": 1500, \"2\": 1600, \"3\": 1450, \"4\": 1380, \"5\": 1550, \"6\": 1300, \"7\": 2100, \"8\": 2050, \"9\": 1900, \"10\": 1800, \"11\": 1600, \"12\": 1580}");

        return sb.ToString();
    }

    private Dictionary<int, double>? ParseAiResponse(string response)
    {
        if (string.IsNullOrWhiteSpace(response))
            return null;

        // Extract JSON from response (AI might wrap in markdown code blocks)
        var json = response;
        var jsonStart = json.IndexOf('{');
        var jsonEnd = json.LastIndexOf('}');
        if (jsonStart >= 0 && jsonEnd > jsonStart)
            json = json[jsonStart..(jsonEnd + 1)];
        else
            return null;

        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, double>>(json);
            if (parsed == null || parsed.Count == 0) return null;

            var result = new Dictionary<int, double>();
            foreach (var kv in parsed)
            {
                if (int.TryParse(kv.Key, out var month) && month >= 1 && month <= 12 && kv.Value > 0)
                    result[month] = Math.Round(kv.Value, 0);
            }

            return result.Count > 0 ? result : null;
        }
        catch
        {
            _logger.LogWarning("Failed to parse AI response as JSON: {Response}",
                response[..Math.Min(200, response.Length)]);
            return null;
        }
    }

    /// <summary>
    /// When AI fails to produce valid JSON, apply random perturbation to keep iterating.
    /// </summary>
    private static void PerturbTargets(OptimizationConstraints constraints, Dictionary<int, double> baselinePeaks)
    {
        var rng = new Random();
        var targets = constraints.MonthlyDemandTargetsKw ?? new Dictionary<int, double>();

        foreach (var month in baselinePeaks.Keys)
        {
            var baseline = baselinePeaks[month];
            var current = targets.GetValueOrDefault(month, baseline);
            // Perturb by ±5%
            var perturbation = current * (0.95 + rng.NextDouble() * 0.10);
            targets[month] = Math.Round(Math.Max(0, perturbation), 0);
        }

        constraints.MonthlyDemandTargetsKw = targets;
    }

    // ── OpenAI API ──

    private async Task<string> CallOpenAiAsync(
        AppConfiguration config,
        List<(string role, string content)> history)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.Add("Authorization", $"Bearer {config.OpenAiApiKey}");

        var messages = history.Select(h => new { role = h.role, content = h.content }).ToList();

        var body = JsonSerializer.Serialize(new
        {
            model = config.OpenAiModel,
            messages,
            temperature = 0.4,
            max_tokens = 500
        });

        var response = await http.PostAsync(
            "https://api.openai.com/v1/chat/completions",
            new StringContent(body, Encoding.UTF8, "application/json"));

        var responseBody = await response.Content.ReadAsStringAsync();
        response.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(responseBody);
        return doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString() ?? "";
    }

    // ── Gemini API ──

    private async Task<string> CallGeminiAsync(
        AppConfiguration config,
        List<(string role, string content)> history)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

        var contents = history.Select(h => new
        {
            role = h.role == "assistant" ? "model" : "user",
            parts = new[] { new { text = h.content } }
        }).ToList();

        var body = JsonSerializer.Serialize(new
        {
            contents,
            generationConfig = new
            {
                temperature = 0.4,
                maxOutputTokens = 500
            }
        });

        var response = await http.PostAsync(
            $"https://generativelanguage.googleapis.com/v1beta/models/{config.GeminiModel}:generateContent?key={config.GeminiApiKey}",
            new StringContent(body, Encoding.UTF8, "application/json"));

        var responseBody = await response.Content.ReadAsStringAsync();
        response.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(responseBody);
        return doc.RootElement
            .GetProperty("candidates")[0]
            .GetProperty("content")
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString() ?? "";
    }

    // ── Helper Methods ──

    private async Task BroadcastAiProgress(string group, int step, int totalSteps, string message)
    {
        var percent = (int)(step * 100.0 / totalSteps);
        await _hubContext.Clients.Group(group)
            .SendAsync("OptimizationProgress", new
            {
                percent,
                month = message,
                versionId = 0,
                isAi = true
            });
    }

    private static string? GetActiveApiKey(AppConfiguration config)
    {
        return config.SelectedProvider == "gemini" ? config.GeminiApiKey : config.OpenAiApiKey;
    }

    private static OptimizationConstraints CloneConstraints(OptimizationConstraints c)
    {
        return new OptimizationConstraints
        {
            BatteryMaxDischargePowerKw = c.BatteryMaxDischargePowerKw,
            BatteryMaxChargePowerKw = c.BatteryMaxChargePowerKw,
            BatteryEnergyCapacityKwh = c.BatteryEnergyCapacityKwh,
            BatteryEfficiency = c.BatteryEfficiency,
            MinSoc = c.MinSoc,
            MaxSoc = c.MaxSoc,
            NonExportRule = c.NonExportRule,
            MonthlyDemandTargetsKw = c.MonthlyDemandTargetsKw != null
                ? new Dictionary<int, double>(c.MonthlyDemandTargetsKw)
                : null
        };
    }
}
