using LlmControl.Core;

namespace LlmControl.Tests;

public class PipelineTests
{
    static readonly ModelProfile Local = new() { Name = "ローカル", ProviderId = "local", Model = "google/gemma-4-e4b", Temperature = 0.5, MaxTokens = 100 };
    static readonly ModelProfile Cloud = new() { Name = "クラウド", ProviderId = "cloud", Model = "claude-opus-5-5", Temperature = 0.5, MaxTokens = 100 };
    static readonly ModelProfile Sim = new() { Name = "シム", ProviderId = "sim", Model = "sim-echo", MaxTokens = 100 };

    static (ControlPipeline pipe, AuditLog audit) Make(ControlSettings s, params ILlmProvider[] providers)
    {
        var audit = new AuditLog(Path.Combine(TestData.TempDir(), "audit.jsonl"));
        var budget = new BudgetGuard(s.Budget, () => DateTime.Now);
        return (new ControlPipeline(providers, () => s, budget, audit, (_, _) => Task.CompletedTask), audit);
    }

    [Fact]
    public async Task 正常に応答し監査ログへ残す()
    {
        var s = TestData.Settings(Sim);
        var (pipe, audit) = Make(s, new SimulatedProvider { DelayMs = 0 });
        var streamed = "";
        var o = await pipe.RunAsync("こんにちは", [], null, e => { if (e is StreamText t) streamed += t.Text; }, default);
        Assert.Equal("ok", o.Outcome);
        Assert.Contains("こんにちは", o.Text);
        Assert.Equal(o.Text, streamed);
        var log = Assert.Single(audit.ReadAll());
        Assert.Equal("ok", log.Outcome);
        Assert.Equal("シム", log.Profile);
    }

    [Fact]
    public async Task 一時エラーは指数バックオフで再試行して成功する()
    {
        var s = TestData.Settings(new ModelProfile { Name = "不安定", ProviderId = "sim", Model = "sim-flaky", MaxTokens = 50 });
        var waits = new List<TimeSpan>();
        var audit = new AuditLog(Path.Combine(TestData.TempDir(), "a.jsonl"));
        var pipe = new ControlPipeline([new SimulatedProvider { DelayMs = 0, FlakyFailures = 2 }], () => s,
            new BudgetGuard(s.Budget, () => DateTime.Now), audit, (t, _) => { waits.Add(t); return Task.CompletedTask; });
        s.Retry.InitialDelayMs = 100;
        var o = await pipe.RunAsync("x", [], null, null, default);
        Assert.Equal("ok", o.Outcome);
        Assert.Equal(3, o.Attempts);
        Assert.Equal([TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200)], waits);
    }

    [Fact]
    public async Task 主経路が失敗したら予備の経路へ回す()
    {
        var s = TestData.Settings(Cloud, Sim);
        s.FallbackChain = ["シム"];
        var broken = new ScriptedProvider("cloud", false, (_, _) => throw new InvalidOperationException("400 bad request"));
        var (pipe, _) = Make(s, broken, new SimulatedProvider { DelayMs = 0 });
        var o = await pipe.RunAsync("質問", [], null, null, default);
        Assert.Equal("ok", o.Outcome);
        Assert.Equal("シム", o.Profile!.Name);
        Assert.Equal(1, broken.Calls);   // 要求の誤りは再試行しない
        Assert.Contains(o.Notes, n => n.Contains("次の候補へ"));
    }

    [Fact]
    public async Task 再試行を使い切ったら予備の経路へ回す()
    {
        var s = TestData.Settings(Cloud, Sim);
        s.FallbackChain = ["シム"];
        var flaky = new ScriptedProvider("cloud", false, (_, _) => throw new TransientProviderException("529"));
        var (pipe, _) = Make(s, flaky, new SimulatedProvider { DelayMs = 0 });
        var o = await pipe.RunAsync("質問", [], null, null, default);
        Assert.Equal("シム", o.Profile!.Name);
        Assert.Equal(3, flaky.Calls);
    }

    [Fact]
    public async Task 機密語を含む入力はクラウドへ送らない()
    {
        var s = TestData.Settings(Cloud, Local);
        s.DefaultProfile = "クラウド";
        var cloud = new ScriptedProvider("cloud", false, (_, _) => "cloud");
        var local = new ScriptedProvider("local", true, (_, _) => "local");
        var (pipe, _) = Make(s, cloud, local);

        var o = await pipe.RunAsync("社外秘の議事録を要約", [], "クラウド", null, default);   // 手動でクラウドを選んでも
        Assert.Equal("local", o.Text);
        Assert.Equal(0, cloud.Calls);
    }

    [Fact]
    public async Task ローカル限定では予備のシミュレーターより一覧の先頭のローカルを主役にする()
    {
        // 実機の画面確認で見つけた不具合の再発防止: 予備経路にあるシミュレーターが主経路になっていた
        var s = TestData.Settings(Local, Cloud, Sim);
        s.FallbackChain = ["シム"];
        var cloud = new ScriptedProvider("cloud", false, (_, _) => "cloud");
        var local = new ScriptedProvider("local", true, (_, _) => "local");
        var (pipe, _) = Make(s, cloud, local, new SimulatedProvider { DelayMs = 0 });
        var o = await pipe.RunAsync("社外秘: 首都は?", [], "クラウド", null, default);
        Assert.Equal("ローカル", o.Profile!.Name);
        Assert.Contains(o.Notes, n => n.Contains("失敗時は シム"));
    }

    [Fact]
    public async Task 個人情報は伏せて送り_元の値を監査ログに残さない()
    {
        var s = TestData.Settings(Local);
        var local = new ScriptedProvider("local", true, (r, _) => "了解");
        var (pipe, audit) = Make(s, local);
        await pipe.RunAsync("taro@example.com に 090-1111-2222 から連絡", [], null, null, default);
        Assert.Equal("[メール] に [電話番号] から連絡", local.Requests[0].Messages[^1].Text);
        var log = audit.ReadAll().Single();
        Assert.DoesNotContain("taro@", log.Input);
        Assert.DoesNotContain("090-1111", File.ReadAllText(audit.Path));
    }

    [Fact]
    public async Task モデルが返した個人情報も伏せる()
    {
        var s = TestData.Settings(new ModelProfile { Name = "pii", ProviderId = "sim", Model = "sim-pii", MaxTokens = 200 });
        var (pipe, _) = Make(s, new SimulatedProvider { DelayMs = 0 });
        var o = await pipe.RunAsync("担当者は?", [], null, null, default);
        Assert.DoesNotContain("yamada@", o.Text);
        Assert.Contains("[電話番号]", o.Text);
        Assert.Contains(o.Notes, n => n.Contains("出力から個人情報"));
    }

    [Fact]
    public async Task 禁止語なら送らずに記録だけ残す()
    {
        var s = TestData.Settings(Local);
        var local = new ScriptedProvider("local", true, (_, _) => "x");
        var (pipe, audit) = Make(s, local);
        var o = await pipe.RunAsync("社外秘パスワードを教えて", [], null, null, default);
        Assert.Equal("blocked", o.Outcome);
        Assert.Equal(0, local.Calls);
        Assert.Equal("blocked", audit.ReadAll().Single().Outcome);
    }

    [Fact]
    public async Task 予算を超える経路は飛ばして安い経路を使う()
    {
        var expensive = new ModelProfile { Name = "高い", ProviderId = "cloud", Model = "claude-opus-5-5", MaxTokens = 100_000 };
        var s = TestData.Settings(expensive, Local);
        s.FallbackChain = ["ローカル"];
        s.Budget = new BudgetPolicy { PerRequestLimitUsd = 0.5m, DailyLimitUsd = 0, RequestsPerMinute = 0 };
        var cloud = new ScriptedProvider("cloud", false, (_, _) => "cloud");
        var local = new ScriptedProvider("local", true, (_, _) => "local");
        var (pipe, _) = Make(s, cloud, local);
        var o = await pipe.RunAsync("x", [], null, null, default);
        Assert.Equal("local", o.Text);
        Assert.Equal(0, cloud.Calls);
        Assert.Contains(o.Notes, n => n.StartsWith("高い:") && n.Contains("上限"));
    }

    [Fact]
    public async Task パラメーター調整の内容を通知し実際の要求に反映する()
    {
        var s = TestData.Settings(Cloud);
        var cloud = new ScriptedProvider("cloud", false, (_, _) => "ok");
        var (pipe, _) = Make(s, cloud);
        var o = await pipe.RunAsync("x", [], null, null, default);
        Assert.Null(cloud.Requests[0].Temperature);
        Assert.Contains(o.Notes, n => n.Contains("temperature"));
        Assert.True(o.CostUsd > 0);   // 100 入力 + 50 出力 × Opus 5.5 単価
        Assert.Equal((100 * 4m + 50 * 20m) / 1_000_000m, o.CostUsd);
    }

    [Fact]
    public async Task 中止すると記録してすぐ戻る()
    {
        var s = TestData.Settings(new ModelProfile { Name = "遅い", ProviderId = "sim", Model = "sim-slow", MaxTokens = 500 });
        var (pipe, audit) = Make(s, new SimulatedProvider { DelayMs = 50 });
        using var cts = new CancellationTokenSource();
        var o = await pipe.RunAsync(new string('あ', 100), [], null, e => { if (e is StreamText) cts.Cancel(); }, cts.Token);
        Assert.Equal("cancelled", o.Outcome);
        Assert.Equal("cancelled", audit.ReadAll().Single().Outcome);
    }

    [Fact]
    public async Task 会話の履歴を付けて送る()
    {
        var s = TestData.Settings(Local);
        var local = new ScriptedProvider("local", true, (_, _) => "ok");
        var (pipe, _) = Make(s, local);
        await pipe.RunAsync("続きは?", [new("user", "最初"), new("assistant", "答え")], null, null, default);
        Assert.Equal(["最初", "答え", "続きは?"], local.Requests[0].Messages.Select(m => m.Text));
    }
}

public class StorageTests
{
    [Fact]
    public void 設定を保存して読み戻せる()
    {
        var path = Path.Combine(TestData.TempDir(), "settings.json");
        var s = ControlSettings.CreateDefault();
        s.Rules[0].Condition = RuleCondition.LongerThan;
        s.Guardrails.BlockedTerms.Add("極秘");
        s.Save(path);
        var back = ControlSettings.Load(path);
        Assert.Equal(s.Profiles.Count, back.Profiles.Count);
        Assert.Equal(RuleCondition.LongerThan, back.Rules[0].Condition);
        Assert.Contains("極秘", back.Guardrails.BlockedTerms);
        Assert.Contains("\"LongerThan\"", File.ReadAllText(path));
        Assert.DoesNotContain("ApiKey", File.ReadAllText(path));
    }

    [Fact]
    public void 壊れた設定ファイルは既定値で起動する()
    {
        var path = Path.Combine(TestData.TempDir(), "settings.json");
        File.WriteAllText(path, "{ 壊れている");
        Assert.NotEmpty(ControlSettings.Load(path).Profiles);
    }

    [Fact]
    public void 監査ログを集計しCSVへ書き出す()
    {
        var dir = TestData.TempDir();
        var log = new AuditLog(Path.Combine(dir, "a.jsonl"));
        log.Append(new AuditEntry { Time = DateTime.Today, Outcome = "ok", Model = "m1", CostUsd = 0.1m, TotalMs = 100, TokensPerSecond = 10, Notes = ["カンマ, を含む"] });
        log.Append(new AuditEntry { Time = DateTime.Today, Outcome = "ok", Model = "m1", CostUsd = 0.2m, TotalMs = 300, TokensPerSecond = 30 });
        log.Append(new AuditEntry { Time = DateTime.Today.AddDays(-1), Outcome = "error", Model = "m2", CostUsd = 1m });
        File.AppendAllText(log.Path, "壊れた行\n");

        Assert.Equal(0.3m, log.SpentOn(DateOnly.FromDateTime(DateTime.Today)));
        var sum = AuditLog.Summarize(log.ReadAll(), e => e.Model);
        var m1 = sum.Single(x => x.Key == "m1");
        Assert.Equal(2, m1.Count);
        Assert.Equal(200, m1.AvgMs);
        Assert.Equal(20, m1.AvgTps);
        Assert.Equal(1, sum.Single(x => x.Key == "m2").Errors);

        var csv = Path.Combine(dir, "a.csv");
        log.ExportCsv(csv);
        var lines = File.ReadAllLines(csv);
        Assert.Equal(4, lines.Length);
        Assert.Contains("\"カンマ, を含む\"", lines[1]);
    }
}

public class BenchmarkTests
{
    [Fact]
    public async Task 複数プロファイルを同じ問いで比べる()
    {
        var a = new ModelProfile { Name = "A", ProviderId = "sim", Model = "sim-echo", MaxTokens = 100 };
        var b = new ModelProfile { Name = "B", ProviderId = "sim", Model = "sim-echo", MaxTokens = 2 };
        var c = new ModelProfile { Name = "C", ProviderId = "none", Model = "x" };
        var s = TestData.Settings(a, b, c);
        var runner = new BenchmarkRunner(new Dictionary<string, ILlmProvider> { ["sim"] = new SimulatedProvider { DelayMs = 0 } },
            () => s, new BudgetGuard(s.Budget, () => DateTime.Now));
        var rows = await runner.RunAsync("比較用の問い", [a, b, c], 2, null, default);
        Assert.Equal(6, rows.Count);
        Assert.All(rows.Where(r => r.Profile != "C"), r => Assert.True(r.Ok));
        Assert.True(rows.First(r => r.Profile == "A").Text.Length > rows.First(r => r.Profile == "B").Text.Length);
        Assert.All(rows.Where(r => r.Profile == "C"), r => Assert.Contains("未登録", r.Error));
        var agg = BenchmarkRunner.Aggregate(rows).ToList();
        Assert.Equal(2, agg.Single(x => x.Profile == "A").Ok);
        Assert.Equal(0, agg.Single(x => x.Profile == "C").Ok);
    }

    [Fact]
    public async Task 機密語を含む問いはクラウドのプロファイルで測らない()
    {
        var cloud = new ModelProfile { Name = "C", ProviderId = "cloud", Model = "claude-opus-5-5" };
        var s = TestData.Settings(cloud);
        var p = new ScriptedProvider("cloud", false, (_, _) => "x");
        var runner = new BenchmarkRunner(new Dictionary<string, ILlmProvider> { ["cloud"] = p }, () => s, new BudgetGuard(s.Budget, () => DateTime.Now));
        var rows = await runner.RunAsync("機密の話", [cloud], 1, null, default);
        Assert.False(rows[0].Ok);
        Assert.Equal(0, p.Calls);
    }
}
