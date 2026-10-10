namespace LlmControl.Core;

public sealed record BenchmarkRow(
    string Profile, string Model, int Run, bool Ok, string Error,
    double? TtftMs, double TotalMs, double? TokensPerSecond,
    long InputTokens, long OutputTokens, decimal CostUsd, string Text, IReadOnlyList<Adjustment> Adjustments);

/// <summary>
/// 同じ問いを複数プロファイルに投げて比べる。ルーティングやフォールバックは通さず、
/// そのプロファイルの素の挙動 (速度・長さ・費用) を測る。ガードレールと予算は通す。
/// </summary>
public sealed class BenchmarkRunner(IReadOnlyDictionary<string, ILlmProvider> providers, Func<ControlSettings> settings, BudgetGuard budget)
{
    public Func<string, int?> LoadedContextLookup { get; set; } = _ => null;

    public async Task<List<BenchmarkRow>> RunAsync(
        string prompt, IReadOnlyList<ModelProfile> profiles, int runs, Action<BenchmarkRow>? onRow, CancellationToken ct)
    {
        var s = settings();
        var rows = new List<BenchmarkRow>();
        var g = Guardrails.CheckInput(prompt, s.Guardrails);
        if (g.Blocked) throw new InvalidOperationException(g.BlockReason);

        foreach (var profile in profiles)
        {
            for (int run = 1; run <= runs; run++)
            {
                ct.ThrowIfCancellationRequested();
                BenchmarkRow row;
                var plan = ParameterPlanner.Plan(profile.ToRequest([new("user", g.Text)]),
                    profile.ProviderId == "lmstudio" ? LoadedContextLookup(profile.Model) : null);

                if (g.ForceLocal && providers.TryGetValue(profile.ProviderId, out var pv0) && !pv0.IsLocal)
                {
                    row = new(profile.Name, profile.Model, run, false, g.ForceLocalReason!, null, 0, null, 0, 0, 0, "", plan.Adjustments);
                }
                else if (!providers.TryGetValue(profile.ProviderId, out var provider))
                {
                    row = new(profile.Name, profile.Model, run, false, "提供元が未登録", null, 0, null, 0, 0, 0, "", plan.Adjustments);
                }
                else if (budget.TryAcquire(plan.Effective) is (false, var why))
                {
                    row = new(profile.Name, profile.Model, run, false, why!, null, 0, null, 0, 0, 0, "", plan.Adjustments);
                }
                else
                {
                    try
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        timeout.CancelAfter(TimeSpan.FromSeconds(s.Retry.TimeoutSeconds));
                        ChatResult? r = null;
                        await foreach (var ev in provider.StreamAsync(plan.Effective, timeout.Token))
                            if (ev is Completed c) r = c.Result;
                        r ??= new ChatResult();
                        var cost = ModelCatalog.EstimateCostUsd(r.ModelUsed, r.InputTokens, r.OutputTokens);
                        budget.Record(cost);
                        var (outText, _) = Guardrails.CheckOutput(r.Text, s.Guardrails);
                        row = new(profile.Name, r.ModelUsed, run, true, "", r.TimeToFirstTokenMs, r.TotalMs, r.TokensPerSecond,
                            r.InputTokens, r.OutputTokens, cost, outText, plan.Adjustments);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        row = new(profile.Name, profile.Model, run, false, ex.Message, null, 0, null, 0, 0, 0, "", plan.Adjustments);
                    }
                }
                rows.Add(row);
                onRow?.Invoke(row);
            }
        }
        return rows;
    }

    public static IEnumerable<(string Profile, int Ok, double? AvgTtft, double AvgTotal, double? AvgTps, decimal Cost)> Aggregate(IEnumerable<BenchmarkRow> rows) =>
        rows.GroupBy(r => r.Profile).Select(g =>
        {
            var ok = g.Where(r => r.Ok).ToList();
            double? Avg(IEnumerable<double?> v) { var l = v.OfType<double>().ToList(); return l.Count == 0 ? null : l.Average(); }
            return (g.Key, ok.Count, Avg(ok.Select(r => r.TtftMs)), ok.Count == 0 ? 0 : ok.Average(r => r.TotalMs), Avg(ok.Select(r => r.TokensPerSecond)), g.Sum(r => r.CostUsd));
        });
}
