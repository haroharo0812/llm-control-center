using LlmControl.Core;

namespace LlmControl.Tests;

public class CatalogTests
{
    [Theory]
    [InlineData("claude-opus-5-5", "Claude Opus 5.5")]
    [InlineData("claude-opus-5", "Claude Opus 5")]
    [InlineData("claude-sonnet-5-5", "Claude Sonnet 5.5")]
    [InlineData("claude-haiku-4-5", "Claude Haiku 4.5")]
    [InlineData("google/gemma-4-e4b", "ローカル (LM Studio)")]
    [InlineData("sim-echo", "シミュレーター")]
    public void 長い名前を優先して仕様を引く(string model, string label) =>
        Assert.Equal(label, ModelCatalog.Find(model).Label);

    [Fact]
    public void 費用はトークン数と単価で計算する()
    {
        // Opus 5.5: 入力 $4 / 出力 $20 (100 万トークンあたり)
        Assert.Equal(4m + 10m, ModelCatalog.EstimateCostUsd("claude-opus-5-5", 1_000_000, 500_000));
        Assert.Equal(0m, ModelCatalog.EstimateCostUsd("google/gemma-4-e4b", 1_000_000, 1_000_000));
    }

    [Fact]
    public void トークンの概算は日本語を重く数える()
    {
        Assert.Equal(1, ModelCatalog.EstimateTokens("abcd"));
        Assert.True(ModelCatalog.EstimateTokens("日本語のテキスト") >= 8);
        Assert.Equal(0, ModelCatalog.EstimateTokens(""));
    }
}

public class PlannerTests
{
    static ChatRequest Req(string model, string provider = "anthropic") => new()
    {
        ProviderId = provider, Model = model, Messages = [new("user", "こんにちは")], MaxTokens = 1000,
    };

    [Fact]
    public void Opus55にはtemperatureとtop_pを送らない()
    {
        var r = Req("claude-opus-5-5"); r.Temperature = 0.3; r.TopP = 0.9;
        var plan = ParameterPlanner.Plan(r);
        Assert.Null(plan.Effective.Temperature);
        Assert.Null(plan.Effective.TopP);
        Assert.Contains(plan.Adjustments, a => a.Parameter == "temperature" && a.Kind == AdjustKind.Dropped);
        Assert.Equal(0.3, r.Temperature);   // 元の要求は書き換えない
    }

    [Fact]
    public void ローカルモデルはtemperatureとseedをそのまま送る()
    {
        var r = Req("google/gemma-4-e4b", "lmstudio"); r.Temperature = 0.3; r.Seed = 7;
        var plan = ParameterPlanner.Plan(r);
        Assert.Equal(0.3, plan.Effective.Temperature);
        Assert.Equal(7, plan.Effective.Seed);
        Assert.Empty(plan.Adjustments);
    }

    [Fact]
    public void 範囲外のtemperatureは収める()
    {
        var r = Req("google/gemma-4-e4b", "lmstudio"); r.Temperature = 5;
        var plan = ParameterPlanner.Plan(r);
        Assert.Equal(2, plan.Effective.Temperature);
        Assert.Contains(plan.Adjustments, a => a.Kind == AdjustKind.Clamped);
    }

    [Fact]
    public void ローカルモデルにeffortと思考表示は送らない()
    {
        var r = Req("google/gemma-4-e4b", "lmstudio"); r.Effort = "high"; r.ShowThinking = true;
        var plan = ParameterPlanner.Plan(r);
        Assert.Null(plan.Effective.Effort);
        Assert.False(plan.Effective.ShowThinking);
    }

    [Fact]
    public void effort未指定ならモデルの既定値を知らせる()
    {
        var plan = ParameterPlanner.Plan(Req("claude-opus-5-5"));
        Assert.Contains(plan.Adjustments, a => a.Kind == AdjustKind.Defaulted && a.Reason.Contains("medium"));
    }

    [Fact]
    public void 対応外のeffortは外す()
    {
        var r = Req("claude-sonnet-4-6"); r.Effort = "xhigh";
        var plan = ParameterPlanner.Plan(r);
        Assert.Null(plan.Effective.Effort);
    }

    [Fact]
    public void Haiku45はeffort非対応で拒否時切替も外す()
    {
        var r = Req("claude-haiku-4-5"); r.Effort = "low";
        var plan = ParameterPlanner.Plan(r);
        Assert.Null(plan.Effective.Effort);
        Assert.False(plan.Effective.UseRefusalFallback);
        Assert.True(ParameterPlanner.Plan(Req("claude-opus-5-5")).Effective.UseRefusalFallback);
    }

    [Fact]
    public void 出力上限はモデルの上限に収める()
    {
        var r = Req("claude-haiku-4-5"); r.MaxTokens = 200_000;
        Assert.Equal(64_000, ParameterPlanner.Plan(r).Effective.MaxTokens);
    }

    [Fact]
    public void 読み込んだコンテキスト長を超えるなら出力上限を下げる()
    {
        var r = Req("google/gemma-4-e4b", "lmstudio"); r.MaxTokens = 4090;
        var plan = ParameterPlanner.Plan(r, loadedContextLength: 4096);
        Assert.True(plan.Effective.MaxTokens < 4096);
        Assert.Contains(plan.Adjustments, a => a.Parameter == "context");
    }

    [Fact]
    public void OpenAI互換のstopは4個まで()
    {
        var r = Req("google/gemma-4-e4b", "lmstudio"); r.StopSequences = ["a", "b", "c", "d", "e"];
        Assert.Equal(4, ParameterPlanner.Plan(r).Effective.StopSequences.Count);
        var c = Req("claude-opus-5-5"); c.StopSequences = ["a", "b", "c", "d", "e"];
        Assert.Equal(5, ParameterPlanner.Plan(c).Effective.StopSequences.Count);
    }

    [Fact]
    public void 最初の発言がuserでなければ警告する()
    {
        var r = Req("sim-echo", "sim"); r.Messages = [new("assistant", "x")];
        Assert.Contains(ParameterPlanner.Plan(r).Adjustments, a => a.Parameter == "messages");
    }
}
