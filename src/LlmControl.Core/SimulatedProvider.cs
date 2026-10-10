using System.Runtime.CompilerServices;

namespace LlmControl.Core;

/// <summary>
/// 通信しない検証用モデル。鍵もローカルモデルもない状態で、制御の流れ
/// (ガードレール・ルーティング・再試行・予算) を確かめるために使う。
/// sim-echo: 入力を返す / sim-flaky: 最初の N 回は一時エラー / sim-slow: ゆっくり返す / sim-pii: 個人情報を含む応答
/// </summary>
public sealed class SimulatedProvider : ILlmProvider
{
    int _flakyCalls;
    public int FlakyFailures { get; set; } = 2;
    public int DelayMs { get; set; } = 15;

    public string Id => "sim";
    public string DisplayName => "シミュレーター";
    public bool IsLocal => true;

    public Task<(bool ok, string message)> CheckAsync(CancellationToken ct) => Task.FromResult((true, "常に利用可能"));

    public Task<IReadOnlyList<ModelInfo>> ListModelsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ModelInfo>>(
    [
        new("sim-echo", "エコー", "loaded", 32768, "入力をそのまま返す"),
        new("sim-flaky", "不安定", "loaded", 32768, "最初の数回は一時エラー"),
        new("sim-slow", "低速", "loaded", 32768, "1 文字ずつゆっくり"),
        new("sim-pii", "個人情報を返す", "loaded", 32768, "出力ガードレールの確認用"),
    ]);

    public async IAsyncEnumerable<ChatEvent> StreamAsync(ChatRequest r, [EnumeratorCancellation] CancellationToken ct)
    {
        var start = DateTime.UtcNow;
        if (r.Model == "sim-flaky" && Interlocked.Increment(ref _flakyCalls) <= FlakyFailures)
            throw new TransientProviderException($"シミュレーター: 一時エラー ({_flakyCalls} 回目)");

        string reply = r.Model switch
        {
            "sim-pii" => "担当は山田です。連絡先 yamada@example.co.jp / 090-1234-5678 までどうぞ。",
            _ => $"[{r.Model}] 受け取った内容: {r.LastUserText}" +
                 (r.Temperature is { } t ? $" (temperature={t})" : "") +
                 (string.IsNullOrEmpty(r.System) ? "" : $" / system: {r.System}"),
        };

        foreach (var s in r.StopSequences.Where(s => s.Length > 0))
        {
            int i = reply.IndexOf(s, StringComparison.Ordinal);
            if (i >= 0) reply = reply[..i];
        }
        var chars = reply.ToCharArray();
        int limit = Math.Min(chars.Length, r.MaxTokens * 2);
        double? ttft = null;
        int delay = r.Model == "sim-slow" ? Math.Max(DelayMs, 40) : DelayMs;
        for (int i = 0; i < limit; i += 4)
        {
            ct.ThrowIfCancellationRequested();
            if (delay > 0) await Task.Delay(delay, ct);
            ttft ??= (DateTime.UtcNow - start).TotalMilliseconds;
            yield return new TextDelta(new string(chars, i, Math.Min(4, limit - i)));
        }
        var outText = new string(chars, 0, limit);
        var total = (DateTime.UtcNow - start).TotalMilliseconds;
        long outTok = ModelCatalog.EstimateTokens(outText);
        yield return new Completed(new ChatResult
        {
            Text = outText, ModelUsed = r.Model,
            InputTokens = ModelCatalog.EstimateTokens(r), OutputTokens = outTok,
            StopReason = limit < chars.Length ? "max_tokens" : "end_turn",
            TimeToFirstTokenMs = ttft, TotalMs = total,
            TokensPerSecond = total > 0 ? outTok / (total / 1000.0) : null,
        });
    }
}
