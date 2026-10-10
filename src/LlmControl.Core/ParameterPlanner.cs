namespace LlmControl.Core;

public enum AdjustKind { Dropped, Clamped, Defaulted, Warning }

public sealed record Adjustment(AdjustKind Kind, string Parameter, string Reason);

public sealed record ParameterPlan(ChatRequest Effective, IReadOnlyList<Adjustment> Adjustments, ModelCapability Capability)
{
    public bool HasWarnings => Adjustments.Count > 0;
}

/// <summary>
/// 要求されたパラメーターを、モデルが受け付ける形に直す。
/// 「何を外したか・なぜか」を必ず記録して画面に出す (黙って変えない)。
/// </summary>
public static class ParameterPlanner
{
    public static ParameterPlan Plan(ChatRequest request, int? loadedContextLength = null)
    {
        var cap = ModelCatalog.Find(request.Model);
        var r = request.Clone();
        var adj = new List<Adjustment>();

        if (!cap.SupportsSampling)
        {
            if (r.Temperature is not null)
            {
                adj.Add(new(AdjustKind.Dropped, "temperature", $"{cap.Label} は temperature を受け付けない (送ると 400)"));
                r.Temperature = null;
            }
            if (r.TopP is not null)
            {
                adj.Add(new(AdjustKind.Dropped, "top_p", $"{cap.Label} は top_p を受け付けない (送ると 400)"));
                r.TopP = null;
            }
        }
        else
        {
            if (r.Temperature is { } t && (t < 0 || t > 2))
            {
                r.Temperature = Math.Clamp(t, 0, 2);
                adj.Add(new(AdjustKind.Clamped, "temperature", $"0〜2 の範囲に収めた ({t} → {r.Temperature})"));
            }
            if (r.TopP is { } p && (p <= 0 || p > 1))
            {
                r.TopP = Math.Clamp(p, 0.01, 1);
                adj.Add(new(AdjustKind.Clamped, "top_p", $"0〜1 の範囲に収めた ({p} → {r.TopP})"));
            }
        }

        if (!cap.SupportsSeed && r.Seed is not null)
        {
            adj.Add(new(AdjustKind.Dropped, "seed", $"{cap.Label} は seed を受け付けない"));
            r.Seed = null;
        }

        if (!cap.SupportsEffort)
        {
            if (r.Effort is not null)
            {
                adj.Add(new(AdjustKind.Dropped, "effort", $"{cap.Label} に effort はない"));
                r.Effort = null;
            }
            if (r.ShowThinking)
            {
                adj.Add(new(AdjustKind.Dropped, "思考の表示", $"{cap.Label} は思考の要約を返さない"));
                r.ShowThinking = false;
            }
        }
        else if (r.Effort is null)
        {
            if (cap.DefaultEffort is not null)
                adj.Add(new(AdjustKind.Defaulted, "effort", $"未指定のため既定値 {cap.DefaultEffort} で動く"));
        }
        else if (!cap.EffortLevels.Contains(r.Effort))
        {
            adj.Add(new(AdjustKind.Dropped, "effort", $"{cap.Label} は effort={r.Effort} を受け付けない → 既定値 {cap.DefaultEffort}"));
            r.Effort = null;
        }

        if (r.UseRefusalFallback && !cap.SupportsRefusalFallback)
            r.UseRefusalFallback = false;   // 対応外のモデルでは黙って外してよい (送らないだけで挙動は変わらない)

        if (r.MaxTokens < 1)
        {
            adj.Add(new(AdjustKind.Clamped, "max_tokens", "1 未満は送れないので 1 にした"));
            r.MaxTokens = 1;
        }
        if (r.MaxTokens > cap.MaxOutputTokens)
        {
            adj.Add(new(AdjustKind.Clamped, "max_tokens", $"{cap.Label} の上限 {cap.MaxOutputTokens:N0} に収めた ({r.MaxTokens:N0} → {cap.MaxOutputTokens:N0})"));
            r.MaxTokens = cap.MaxOutputTokens;
        }

        if (r.StopSequences.Count > 4 && !request.ProviderId.Equals("anthropic", StringComparison.OrdinalIgnoreCase))
        {
            adj.Add(new(AdjustKind.Clamped, "stop", "OpenAI 互換の stop は 4 個までなので先頭 4 個に絞った"));
            r.StopSequences = [.. r.StopSequences.Take(4)];
        }

        int context = loadedContextLength ?? cap.ContextWindow;
        int estimated = ModelCatalog.EstimateTokens(r);
        if (estimated + r.MaxTokens > context)
        {
            int room = Math.Max(1, context - estimated);
            adj.Add(new(AdjustKind.Warning, "context",
                $"入力 約{estimated:N0} + 出力上限 {r.MaxTokens:N0} がコンテキスト {context:N0} を超える。出力上限を {room:N0} に下げた"));
            r.MaxTokens = Math.Min(r.MaxTokens, room);
        }

        if (r.Messages.Count == 0 || r.Messages[0].Role != "user")
            adj.Add(new(AdjustKind.Warning, "messages", "最初の発言は user である必要がある"));

        return new(r, adj, cap);
    }
}
