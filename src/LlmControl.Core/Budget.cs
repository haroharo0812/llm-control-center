namespace LlmControl.Core;

public sealed class BudgetPolicy
{
    /// <summary>1 日の上限 (USD)。0 なら無制限。</summary>
    public decimal DailyLimitUsd { get; set; } = 5m;
    /// <summary>1 回の要求の見積り上限 (USD)。0 なら無制限。</summary>
    public decimal PerRequestLimitUsd { get; set; } = 0.5m;
    /// <summary>1 分あたりの要求数の上限。0 なら無制限。</summary>
    public int RequestsPerMinute { get; set; } = 20;
}

/// <summary>
/// 費用と回数の歯止め。送る前に「最悪いくらかかるか」(入力見積り + 出力上限いっぱい) で判定する。
/// </summary>
public sealed class BudgetGuard(BudgetPolicy policy, Func<DateTime> clock)
{
    readonly object _gate = new();
    readonly Queue<DateTime> _recent = new();
    decimal _spentToday;
    DateOnly _day = DateOnly.FromDateTime(clock());

    public BudgetPolicy Policy => policy;

    public decimal SpentToday
    {
        get { lock (_gate) { RollDay(); return _spentToday; } }
    }

    /// <summary>監査ログから今日の実績を読み直すときに使う。</summary>
    public void Seed(decimal spentToday)
    {
        lock (_gate) { RollDay(); _spentToday = spentToday; }
    }

    public static decimal WorstCaseCost(ChatRequest r) =>
        ModelCatalog.EstimateCostUsd(r.Model, ModelCatalog.EstimateTokens(r), r.MaxTokens);

    public (bool ok, string? reason) TryAcquire(ChatRequest r)
    {
        lock (_gate)
        {
            RollDay();
            var now = clock();
            while (_recent.Count > 0 && now - _recent.Peek() >= TimeSpan.FromMinutes(1)) _recent.Dequeue();
            if (policy.RequestsPerMinute > 0 && _recent.Count >= policy.RequestsPerMinute)
                return (false, $"1 分あたり {policy.RequestsPerMinute} 回の上限に達した");

            var worst = WorstCaseCost(r);
            if (policy.PerRequestLimitUsd > 0 && worst > policy.PerRequestLimitUsd)
                return (false, $"この要求は最大 ${worst:0.0000} かかる見込みで、1 回の上限 ${policy.PerRequestLimitUsd} を超える (出力上限を下げると通る)");
            if (policy.DailyLimitUsd > 0 && _spentToday + worst > policy.DailyLimitUsd)
                return (false, $"本日の利用 ${_spentToday:0.0000} + 見込み ${worst:0.0000} が日次上限 ${policy.DailyLimitUsd} を超える");

            _recent.Enqueue(now);
            return (true, null);
        }
    }

    public void Record(decimal actualUsd)
    {
        lock (_gate) { RollDay(); _spentToday += actualUsd; }
    }

    void RollDay()
    {
        var today = DateOnly.FromDateTime(clock());
        if (today != _day) { _day = today; _spentToday = 0; }
    }
}
