namespace LlmControl.Core;

/// <summary>名前を付けた「モデル + パラメーター」の組。ルーティングの行き先になる。</summary>
public sealed class ModelProfile
{
    public string Name { get; set; } = "";
    public string ProviderId { get; set; } = "";
    public string Model { get; set; } = "";
    public string? System { get; set; }
    public double? Temperature { get; set; }
    public double? TopP { get; set; }
    public int MaxTokens { get; set; } = 1024;
    public int? Seed { get; set; }
    public string? Effort { get; set; }
    public bool ShowThinking { get; set; }
    public List<string> StopSequences { get; set; } = [];

    public ChatRequest ToRequest(List<ChatTurn> messages) => new()
    {
        ProviderId = ProviderId, Model = Model, System = System, Messages = [.. messages],
        Temperature = Temperature, TopP = TopP, MaxTokens = MaxTokens, Seed = Seed,
        Effort = Effort, ShowThinking = ShowThinking, StopSequences = [.. StopSequences],
    };

    public override string ToString() => $"{Name} ({ProviderId}:{Model})";
}

public enum RuleCondition { Always, ContainsAny, LongerThan, ShorterThan }

/// <summary>上から順に評価し、最初に当てはまった規則の行き先を使う。</summary>
public sealed class RoutingRule
{
    public bool Enabled { get; set; } = true;
    public string Name { get; set; } = "";
    public RuleCondition Condition { get; set; }
    /// <summary>ContainsAny ならカンマ区切りの語、Longer/ShorterThan なら文字数。</summary>
    public string Value { get; set; } = "";
    public string TargetProfile { get; set; } = "";

    public bool Matches(string text) => Condition switch
    {
        RuleCondition.Always => true,
        RuleCondition.ContainsAny => Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase)),
        RuleCondition.LongerThan => int.TryParse(Value, out var n) && text.Length > n,
        RuleCondition.ShorterThan => int.TryParse(Value, out var n2) && text.Length < n2,
        _ => false,
    };
}

public sealed record RouteDecision(ModelProfile Primary, IReadOnlyList<ModelProfile> Fallbacks, string Reason);

public static class Router
{
    /// <param name="forceLocal">ガードレールが「ローカル限定」と判断したとき true。</param>
    public static RouteDecision Decide(
        string text,
        IReadOnlyList<RoutingRule> rules,
        IReadOnlyList<ModelProfile> profiles,
        string defaultProfile,
        IReadOnlyList<string> fallbackChain,
        bool forceLocal,
        Func<string, bool> isLocalProvider)
    {
        ModelProfile? Get(string name) => profiles.FirstOrDefault(p => p.Name == name);

        ModelProfile? primary = null;
        string reason = "";
        foreach (var r in rules.Where(r => r.Enabled))
        {
            if (!r.Matches(text)) continue;
            primary = Get(r.TargetProfile);
            if (primary is null) continue;
            reason = $"規則「{r.Name}」に一致";
            break;
        }
        if (primary is null)
        {
            primary = Get(defaultProfile) ?? profiles.FirstOrDefault()
                ?? throw new InvalidOperationException("プロファイルが 1 件もない");
            reason = "どの規則にも当たらないので既定プロファイル";
        }

        var fallbacks = fallbackChain.Select(Get).OfType<ModelProfile>()
            .Where(p => p.Name != primary.Name).ToList();

        var decision = new RouteDecision(primary, fallbacks, reason);
        return forceLocal ? RestrictToLocal(decision, profiles, isLocalProvider) : decision;
    }

    /// <summary>
    /// クラウドへ出せない入力のとき、経路をローカルだけに組み直す。
    /// 主経路がクラウドなら、プロファイル一覧で最初のローカルを代わりに使う
    /// (予備の経路の中から拾うと、検証用のシミュレーターなどが主役になってしまうため)。
    /// </summary>
    public static RouteDecision RestrictToLocal(RouteDecision d, IReadOnlyList<ModelProfile> profiles, Func<string, bool> isLocalProvider)
    {
        if (isLocalProvider(d.Primary.ProviderId) && d.Fallbacks.All(f => isLocalProvider(f.ProviderId)))
            return d;
        var primary = isLocalProvider(d.Primary.ProviderId)
            ? d.Primary
            : profiles.FirstOrDefault(p => isLocalProvider(p.ProviderId))
              ?? throw new InvalidOperationException("ローカル限定の入力だが、ローカルのプロファイルがない");
        var fallbacks = d.Fallbacks.Where(f => isLocalProvider(f.ProviderId) && f.Name != primary.Name).ToList();
        return new(primary, fallbacks, d.Reason + " → ローカル限定のためクラウドを除外");
    }
}
