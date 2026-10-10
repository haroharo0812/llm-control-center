namespace LlmControl.Core;

/// <summary>
/// モデルごとに「受け付けるパラメーター」と「料金」をまとめたもの。
/// ここに書いた制約を <see cref="ParameterPlanner"/> が使い、送ると 400 になる項目を事前に外す。
/// </summary>
public sealed record ModelCapability(
    string Pattern,                 // 前方一致。"*" は全モデル
    string Label,
    bool SupportsSampling,          // temperature / top_p
    bool SupportsSeed,
    bool SupportsEffort,
    string[] EffortLevels,
    string? DefaultEffort,
    bool ThinkingAlwaysOn,
    bool SupportsRefusalFallback,
    int MaxOutputTokens,
    int ContextWindow,
    decimal InputPerMTok,           // USD / 100 万トークン
    decimal OutputPerMTok,
    string Note);

public static class ModelCatalog
{
    static readonly string[] AllEfforts = ["low", "medium", "high", "xhigh", "max"];

    /// <summary>
    /// Claude の値は 2026-10 時点の公開仕様 (Claude API ドキュメント) に基づく。
    /// ローカルモデルは料金 0、パラメーターは OpenAI 互換の範囲で受け付ける。
    /// </summary>
    public static readonly IReadOnlyList<ModelCapability> Builtin =
    [
        new("claude-fable-5-1", "Claude Fable 5.1", false, false, true, AllEfforts, "high", true, true,
            128_000, 1_000_000, 10m, 50m, "最上位。思考は常にオン、temperature/top_p は 400"),
        new("claude-opus-5-5", "Claude Opus 5.5", false, false, true, AllEfforts, "medium", true, true,
            128_000, 1_000_000, 4m, 20m, "思考は無効化不可。effort 既定は medium"),
        new("claude-opus-5", "Claude Opus 5", false, false, true, AllEfforts, "high", false, true,
            128_000, 1_000_000, 5m, 25m, "temperature/top_p は 400"),
        new("claude-sonnet-5-5", "Claude Sonnet 5.5", false, false, true, AllEfforts, "high", false, true,
            128_000, 1_000_000, 2m, 10m, "既定以外のサンプリング値は 400"),
        new("claude-sonnet-5", "Claude Sonnet 5", false, false, true, AllEfforts, "high", false, false,
            128_000, 1_000_000, 2m, 10m, "temperature/top_p は 400"),
        new("claude-haiku-5-5", "Claude Haiku 5.5", false, false, true, AllEfforts, "medium", false, false,
            128_000, 1_000_000, 0.10m, 0.50m, "既定以外のサンプリング値は 400。effort 既定は medium"),
        new("claude-opus-4-8", "Claude Opus 4.8", false, false, true, AllEfforts, "high", false, false,
            128_000, 1_000_000, 5m, 25m, "temperature/top_p は 400"),
        new("claude-sonnet-4-6", "Claude Sonnet 4.6", true, false, true, ["low", "medium", "high", "max"], "high", false, false,
            128_000, 1_000_000, 3m, 15m, "サンプリング指定可"),
        new("claude-haiku-4-5", "Claude Haiku 4.5", true, false, false, [], null, false, false,
            64_000, 200_000, 1m, 5m, "effort 非対応"),
        new("sim-", "シミュレーター", true, true, false, [], null, false, false,
            8_192, 32_768, 0m, 0m, "通信しない検証用モデル"),
        new("*", "ローカル (LM Studio)", true, true, false, [], null, false, false,
            32_768, 131_072, 0m, 0m, "OpenAI 互換。料金はかからない"),
    ];

    public static ModelCapability Find(string model)
    {
        // 長いパターンを優先 ("claude-opus-5-5" が "claude-opus-5" に食われないように)
        foreach (var c in Builtin.Where(c => c.Pattern != "*").OrderByDescending(c => c.Pattern.Length))
            if (model.StartsWith(c.Pattern, StringComparison.OrdinalIgnoreCase)) return c;
        return Builtin.Single(c => c.Pattern == "*");
    }

    public static decimal EstimateCostUsd(string model, long inputTokens, long outputTokens)
    {
        var c = Find(model);
        return (inputTokens * c.InputPerMTok + outputTokens * c.OutputPerMTok) / 1_000_000m;
    }

    /// <summary>
    /// 送信前の概算トークン数。日本語は 1 文字 ≒ 1 トークン強、英数字は 4 文字 ≒ 1 トークンとして数える。
    /// (正確な値は応答の usage で確定する)
    /// </summary>
    public static int EstimateTokens(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int ascii = 0, other = 0;
        foreach (var ch in text) { if (ch < 128) ascii++; else other++; }
        return (int)Math.Ceiling(ascii / 4.0 + other * 1.1);
    }

    public static int EstimateTokens(ChatRequest r) =>
        EstimateTokens(r.System ?? "") + r.Messages.Sum(m => EstimateTokens(m.Text) + 4);
}
