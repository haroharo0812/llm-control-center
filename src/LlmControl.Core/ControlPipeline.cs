namespace LlmControl.Core;

/// <summary>パイプラインの進行を画面へ知らせる出来事。</summary>
public abstract record PipelineEvent;
public sealed record StageEvent(string Stage, string Message) : PipelineEvent;
public sealed record AttemptStarted(ModelProfile Profile, int Attempt, ParameterPlan Plan) : PipelineEvent;
public sealed record StreamText(string Text) : PipelineEvent;
public sealed record StreamThinking(string Text) : PipelineEvent;

public sealed class PipelineOutcome
{
    public string Outcome { get; set; } = "";   // ok / blocked / error / cancelled
    public string Text { get; set; } = "";
    public string Thinking { get; set; } = "";
    public string SentInput { get; set; } = "";
    public ModelProfile? Profile { get; set; }
    public ParameterPlan? Plan { get; set; }
    public ChatResult? Result { get; set; }
    public decimal CostUsd { get; set; }
    public List<string> Notes { get; set; } = [];
    public string RouteReason { get; set; } = "";
    public int Attempts { get; set; }
}

/// <summary>
/// 制御の本体。1 回の問い合わせを次の順で処理する。
/// ①入力ガードレール → ②ルーティング → ③パラメーター調整 → ④予算・回数の歯止め
/// → ⑤呼び出し (一時エラーは指数バックオフで再試行、だめなら次の候補へ) → ⑥出力ガードレール → ⑦監査ログ
/// </summary>
public sealed class ControlPipeline
{
    readonly Dictionary<string, ILlmProvider> _providers;
    readonly Func<ControlSettings> _settings;
    readonly BudgetGuard _budget;
    readonly AuditLog? _audit;
    readonly Func<TimeSpan, CancellationToken, Task> _delay;

    /// <summary>LM Studio で読み込み済みのコンテキスト長 (識別子 → トークン数)。</summary>
    public Func<string, int?> LoadedContextLookup { get; set; } = _ => null;

    public ControlPipeline(
        IEnumerable<ILlmProvider> providers,
        Func<ControlSettings> settings,
        BudgetGuard budget,
        AuditLog? audit,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _providers = providers.ToDictionary(p => p.Id);
        _settings = settings;
        _budget = budget;
        _audit = audit;
        _delay = delay ?? ((t, ct) => Task.Delay(t, ct));
    }

    public BudgetGuard Budget => _budget;
    public IReadOnlyDictionary<string, ILlmProvider> Providers => _providers;

    bool IsLocal(string providerId) => _providers.TryGetValue(providerId, out var p) && p.IsLocal;

    /// <param name="history">これまでの会話 (伏字済み)。</param>
    /// <param name="manualProfile">指定するとルーティングを使わずこのプロファイルで送る。</param>
    public async Task<PipelineOutcome> RunAsync(
        string userText,
        IReadOnlyList<ChatTurn> history,
        string? manualProfile,
        Action<PipelineEvent>? onEvent,
        CancellationToken ct)
    {
        var s = _settings();
        var o = new PipelineOutcome();
        void Emit(PipelineEvent e) => onEvent?.Invoke(e);
        void Note(string stage, string msg) { o.Notes.Add(msg); Emit(new StageEvent(stage, msg)); }

        // ① 入力ガードレール
        var g = Guardrails.CheckInput(userText, s.Guardrails);
        o.SentInput = g.Text;
        if (g.Blocked)
        {
            o.Outcome = "blocked";
            Note("入力検査", "送信を止めた: " + g.BlockReason);
            Write(o, null);
            return o;
        }
        if (g.Findings.Count > 0)
            Note("入力検査", $"個人情報らしき文字列を {g.Findings.Count} 件伏せて送る ({string.Join("・", g.Findings.Select(f => f.Kind).Distinct())})");
        if (g.ForceLocal) Note("入力検査", g.ForceLocalReason!);

        // ② ルーティング
        RouteDecision route;
        try
        {
            if (manualProfile is not null)
            {
                var p = s.Profiles.FirstOrDefault(x => x.Name == manualProfile)
                    ?? throw new InvalidOperationException($"プロファイル「{manualProfile}」がない");
                var fb = s.FallbackChain.Select(n => s.Profiles.FirstOrDefault(x => x.Name == n)).OfType<ModelProfile>().Where(x => x.Name != p.Name).ToList();
                route = new(p, fb, "手動で選んだプロファイル");
                if (g.ForceLocal) route = Router.RestrictToLocal(route, s.Profiles, IsLocal);
            }
            else
            {
                route = Router.Decide(g.Text, s.Rules, s.Profiles, s.DefaultProfile, s.FallbackChain, g.ForceLocal, IsLocal);
            }
        }
        catch (InvalidOperationException ex)
        {
            o.Outcome = "blocked";
            Note("経路", ex.Message);
            Write(o, null);
            return o;
        }
        o.RouteReason = route.Reason;
        Note("経路", $"{route.Primary.Name} を使う ({route.Reason})" +
            (route.Fallbacks.Count > 0 ? $"。失敗時は {string.Join(" → ", route.Fallbacks.Select(f => f.Name))}" : ""));

        var messages = history.Append(new ChatTurn("user", g.Text)).ToList();

        // ③〜⑤ 候補を順に試す
        foreach (var profile in new[] { route.Primary }.Concat(route.Fallbacks))
        {
            ct.ThrowIfCancellationRequested();
            if (!_providers.TryGetValue(profile.ProviderId, out var provider))
            {
                Note("呼び出し", $"{profile.Name}: 提供元 {profile.ProviderId} が登録されていないので飛ばす");
                continue;
            }

            var plan = ParameterPlanner.Plan(profile.ToRequest(messages),
                profile.ProviderId == "lmstudio" ? LoadedContextLookup(profile.Model) : null);
            foreach (var a in plan.Adjustments) Note("パラメーター", $"{profile.Name}: {a.Parameter} — {a.Reason}");

            var (ok, why) = _budget.TryAcquire(plan.Effective);
            if (!ok)
            {
                Note("予算", $"{profile.Name}: {why}");
                continue;
            }

            var retry = s.Retry;
            for (int attempt = 1; attempt <= Math.Max(1, retry.MaxAttempts); attempt++)
            {
                o.Attempts++;
                Emit(new AttemptStarted(profile, attempt, plan));
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, retry.TimeoutSeconds)));
                try
                {
                    ChatResult? result = null;
                    await foreach (var ev in provider.StreamAsync(plan.Effective, timeout.Token))
                    {
                        switch (ev)
                        {
                            case TextDelta t: Emit(new StreamText(t.Text)); break;
                            case ThinkingDelta th: Emit(new StreamThinking(th.Text)); break;
                            case Completed c: result = c.Result; break;
                        }
                    }
                    if (result is null) throw new TransientProviderException("応答が途中で切れた");

                    // ⑥ 出力ガードレール
                    var (outText, warnings) = Guardrails.CheckOutput(result.Text, s.Guardrails);
                    foreach (var w in warnings) Note("出力検査", w);
                    if (result.FallbackNote is not null) Note("呼び出し", "サーバー側で切替: " + result.FallbackNote);
                    if (result.StopReason is "max_tokens" or "length") Note("呼び出し", "出力上限で打ち切られた (max_tokens を増やすと続きが出る)");
                    if (result.StopReason == "refusal") Note("呼び出し", "モデルが回答を拒否した");

                    o.Outcome = "ok";
                    o.Text = outText;
                    o.Thinking = result.Thinking;
                    o.Profile = profile;
                    o.Plan = plan;
                    o.Result = result;
                    o.CostUsd = ModelCatalog.EstimateCostUsd(result.ModelUsed, result.InputTokens, result.OutputTokens);
                    _budget.Record(o.CostUsd);
                    Write(o, provider);
                    return o;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    o.Outcome = "cancelled";
                    o.Profile = profile;
                    Note("呼び出し", "利用者が中止した");
                    Write(o, provider);
                    return o;
                }
                catch (Exception ex) when (ex is TransientProviderException or OperationCanceledException or TimeoutException)
                {
                    var msg = ex is OperationCanceledException ? $"{retry.TimeoutSeconds} 秒で時間切れ" : ex.Message;
                    if (attempt < retry.MaxAttempts)
                    {
                        var wait = TimeSpan.FromMilliseconds(retry.InitialDelayMs * Math.Pow(retry.Multiplier, attempt - 1));
                        Note("再試行", $"{profile.Name}: {msg} → {wait.TotalMilliseconds:0} ms 待って再試行 ({attempt + 1}/{retry.MaxAttempts})");
                        await _delay(wait, ct);
                    }
                    else
                    {
                        Note("再試行", $"{profile.Name}: {msg} → 再試行の上限に達したので次の候補へ");
                    }
                }
                catch (Exception ex)
                {
                    Note("呼び出し", $"{profile.Name}: {ex.Message} → 次の候補へ");
                    break;
                }
            }
        }

        o.Outcome = "error";
        Note("結果", "すべての候補で失敗した");
        Write(o, null);
        return o;
    }

    void Write(PipelineOutcome o, ILlmProvider? provider)
    {
        _audit?.Append(new AuditEntry
        {
            Time = DateTime.Now,
            Outcome = o.Outcome,
            Profile = o.Profile?.Name ?? "",
            Provider = provider?.Id ?? o.Profile?.ProviderId ?? "",
            Model = o.Result?.ModelUsed ?? o.Profile?.Model ?? "",
            RouteReason = o.RouteReason,
            Input = o.SentInput,
            Output = o.Text,
            InputTokens = o.Result?.InputTokens ?? 0,
            OutputTokens = o.Result?.OutputTokens ?? 0,
            CostUsd = o.CostUsd,
            TotalMs = o.Result?.TotalMs ?? 0,
            TtftMs = o.Result?.TimeToFirstTokenMs,
            TokensPerSecond = o.Result?.TokensPerSecond,
            Attempts = o.Attempts,
            StopReason = o.Result?.StopReason ?? "",
            Notes = o.Notes,
        });
    }
}
