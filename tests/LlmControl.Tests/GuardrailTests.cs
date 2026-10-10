using LlmControl.Core;

namespace LlmControl.Tests;

public class PiiTests
{
    [Fact]
    public void メールと電話番号を伏せる()
    {
        var (s, f) = PiiMasker.Mask("連絡は taro@example.com か 090-1234-5678、または 03-1234-5678 へ");
        Assert.Equal("連絡は [メール] か [電話番号]、または [電話番号] へ", s);
        Assert.Equal(3, f.Count);
    }

    [Fact]
    public void Luhnが通るカード番号だけ伏せる()
    {
        var (s, f) = PiiMasker.Mask("カード 4111 1111 1111 1111 と 4111 1111 1111 1112");
        Assert.Equal("カード [カード番号] と 4111 1111 1111 1112", s);
        Assert.Single(f);
    }

    [Fact]
    public void チェックデジットが合うマイナンバーだけ伏せる()
    {
        Assert.True(PiiMasker.IsValidMyNumber("123456789018"));
        Assert.False(PiiMasker.IsValidMyNumber("123456789012"));
        var (s, _) = PiiMasker.Mask("番号 1234-5678-9018 / 注文 123456789012");
        Assert.Equal("番号 [マイナンバー] / 注文 123456789012", s);
    }

    [Fact]
    public void APIキーらしき文字列を伏せる()
    {
        var (s, f) = PiiMasker.Mask("key=sk-ant-api03-abcdefghijklmnop と AKIAABCDEFGHIJKLMNOP");
        Assert.DoesNotContain("sk-ant", s);
        Assert.DoesNotContain("AKIA", s);
        Assert.Equal(2, f.Count);
    }

    [Fact]
    public void 日付や金額は伏せない()
    {
        var text = "2026-10-11 に 1,234,567 円を支払う。注文番号 20261011";
        Assert.Equal(text, PiiMasker.Mask(text).masked);
    }
}

public class GuardrailTests
{
    [Fact]
    public void 禁止語があれば止める()
    {
        var v = Guardrails.CheckInput("社外秘パスワードは abc", new GuardrailPolicy());
        Assert.True(v.Blocked);
    }

    [Fact]
    public void 文字数の上限を超えたら止める()
    {
        var v = Guardrails.CheckInput(new string('あ', 101), new GuardrailPolicy { MaxInputChars = 100 });
        Assert.True(v.Blocked);
        Assert.Contains("101", v.BlockReason);
    }

    [Fact]
    public void 機密語があればローカル限定にする()
    {
        var v = Guardrails.CheckInput("この機密資料を要約して", new GuardrailPolicy());
        Assert.False(v.Blocked);
        Assert.True(v.ForceLocal);
    }

    [Fact]
    public void 入力の個人情報は伏せて送る_設定で無効にもできる()
    {
        Assert.Equal("[メール] に送って", Guardrails.CheckInput("a@b.jp に送って", new GuardrailPolicy()).Text);
        Assert.Equal("a@b.jp に送って", Guardrails.CheckInput("a@b.jp に送って", new GuardrailPolicy { MaskPiiInInput = false }).Text);
    }

    [Fact]
    public void 出力の個人情報を伏せて監視語を警告する()
    {
        var p = new GuardrailPolicy { OutputWatchTerms = ["保証します"] };
        var (text, w) = Guardrails.CheckOutput("必ず儲かると保証します。担当 x@y.com", p);
        Assert.Contains("[メール]", text);
        Assert.Equal(2, w.Count);
    }
}

public class RouterTests
{
    static readonly ModelProfile Local = new() { Name = "L", ProviderId = "lmstudio", Model = "m" };
    static readonly ModelProfile Cloud = new() { Name = "C", ProviderId = "anthropic", Model = "claude-opus-5-5" };
    static readonly ModelProfile Deep = new() { Name = "D", ProviderId = "anthropic", Model = "claude-opus-5-5" };
    static readonly ModelProfile[] All = [Local, Cloud, Deep];
    static bool IsLocal(string id) => id == "lmstudio";

    static readonly List<RoutingRule> Rules =
    [
        new() { Name = "設計", Condition = RuleCondition.ContainsAny, Value = "設計, レビュー", TargetProfile = "D" },
        new() { Name = "無効", Enabled = false, Condition = RuleCondition.Always, TargetProfile = "C" },
        new() { Name = "長文", Condition = RuleCondition.LongerThan, Value = "10", TargetProfile = "C" },
    ];

    [Fact]
    public void 上から最初に当たった規則を使う()
    {
        var d = Router.Decide("この設計をレビューして欲しい長い文章です", Rules, All, "L", [], false, IsLocal);
        Assert.Equal("D", d.Primary.Name);
        Assert.Contains("設計", d.Reason);
    }

    [Fact]
    public void 無効な規則は飛ばし_当たらなければ既定()
    {
        Assert.Equal("C", Router.Decide("あいうえおかきくけこさ", Rules, All, "L", [], false, IsLocal).Primary.Name);
        Assert.Equal("L", Router.Decide("短い", Rules, All, "L", [], false, IsLocal).Primary.Name);
    }

    [Fact]
    public void 予備の経路は主経路を除いて並べる()
    {
        var d = Router.Decide("短い", Rules, All, "L", ["L", "C", "存在しない"], false, IsLocal);
        Assert.Equal(["C"], d.Fallbacks.Select(f => f.Name));
    }

    [Fact]
    public void ローカル限定ならクラウドの経路を外す()
    {
        var d = Router.Decide("設計の相談", Rules, All, "L", ["C"], true, IsLocal);
        Assert.Equal("L", d.Primary.Name);
        Assert.Empty(d.Fallbacks);
        Assert.Contains("ローカル限定", d.Reason);
    }

    [Fact]
    public void ローカル限定なのにローカルがなければ例外()
    {
        Assert.Throws<InvalidOperationException>(() =>
            Router.Decide("x", [], [Cloud], "C", [], true, IsLocal));
    }
}

public class BudgetTests
{
    static ChatRequest Opus(int maxTokens) => new()
    {
        ProviderId = "anthropic", Model = "claude-opus-5-5", MaxTokens = maxTokens, Messages = [new("user", "hi")],
    };

    [Fact]
    public void 一回の見積りが上限を超えたら止める()
    {
        var g = new BudgetGuard(new BudgetPolicy { PerRequestLimitUsd = 0.01m, DailyLimitUsd = 0, RequestsPerMinute = 0 }, () => DateTime.Now);
        Assert.False(g.TryAcquire(Opus(10_000)).ok);    // 1 万トークン × $20/M = $0.2
        Assert.True(g.TryAcquire(Opus(100)).ok);
    }

    [Fact]
    public void 日次上限は実績と見込みの合計で判定し日付が変わると戻る()
    {
        var now = new DateTime(2026, 10, 11, 23, 0, 0);
        var g = new BudgetGuard(new BudgetPolicy { DailyLimitUsd = 1m, PerRequestLimitUsd = 0, RequestsPerMinute = 0 }, () => now);
        g.Record(0.99m);
        Assert.False(g.TryAcquire(Opus(1000)).ok);
        now = now.AddHours(2);
        Assert.Equal(0m, g.SpentToday);
        Assert.True(g.TryAcquire(Opus(1000)).ok);
    }

    [Fact]
    public void 一分あたりの回数を数える()
    {
        var now = new DateTime(2026, 10, 11, 9, 0, 0);
        var g = new BudgetGuard(new BudgetPolicy { RequestsPerMinute = 2, DailyLimitUsd = 0, PerRequestLimitUsd = 0 }, () => now);
        Assert.True(g.TryAcquire(Opus(10)).ok);
        Assert.True(g.TryAcquire(Opus(10)).ok);
        Assert.False(g.TryAcquire(Opus(10)).ok);
        now = now.AddSeconds(61);
        Assert.True(g.TryAcquire(Opus(10)).ok);
    }

    [Fact]
    public void ローカルモデルは費用ゼロなので費用の上限に掛からない()
    {
        var g = new BudgetGuard(new BudgetPolicy { PerRequestLimitUsd = 0.000001m, DailyLimitUsd = 0.000001m, RequestsPerMinute = 0 }, () => DateTime.Now);
        Assert.True(g.TryAcquire(new ChatRequest { Model = "google/gemma-4-e4b", MaxTokens = 100_000, Messages = [new("user", "x")] }).ok);
    }
}
