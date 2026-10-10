using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Anthropic;
using Anthropic.Core;
using Anthropic.Exceptions;
using Anthropic.Models.Beta;
using Anthropic.Models.Beta.Messages;

namespace LlmControl.Core;

/// <summary>
/// Claude (Anthropic 公式 C# SDK)。拒否時の自動切替 (server-side fallback) を使うため beta 側の API を呼ぶ。
/// 認証は SDK の既定 (環境変数 ANTHROPIC_API_KEY など) に任せ、鍵をこのアプリに保存しない。
/// </summary>
public sealed class AnthropicProvider(Func<AnthropicClient>? clientFactory = null) : ILlmProvider
{
    readonly Func<AnthropicClient> _factory = clientFactory ?? (() => new AnthropicClient());
    AnthropicClient? _client;
    AnthropicClient Client => _client ??= _factory();

    public string Id => "anthropic";
    public string DisplayName => "Claude (Anthropic API)";
    public bool IsLocal => false;

    public static readonly string[] KnownModels =
        ["claude-opus-5-5", "claude-sonnet-5-5", "claude-haiku-5-5", "claude-fable-5-1", "claude-opus-5", "claude-opus-4-8", "claude-sonnet-4-6", "claude-haiku-4-5"];

    static bool HasCredential() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")) ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN"));

    public Task<(bool ok, string message)> CheckAsync(CancellationToken ct) =>
        Task.FromResult(HasCredential()
            ? (true, "環境変数の資格情報あり")
            : (false, "ANTHROPIC_API_KEY が未設定 (環境変数に設定すると使える。鍵はこのアプリに保存しない)"));

    public async Task<IReadOnlyList<ModelInfo>> ListModelsAsync(CancellationToken ct)
    {
        if (!HasCredential())
            return KnownModels.Select(m => new ModelInfo(m, ModelCatalog.Find(m).Label, "available", ModelCatalog.Find(m).ContextWindow, "既知の一覧 (未接続)")).ToList();
        var page = await Client.Models.List(cancellationToken: ct);
        return page.Items.Select(m => new ModelInfo(m.ID, m.DisplayName, "available", (int?)m.MaxInputTokens, "Models API")).ToList();
    }

    public static MessageCreateParams BuildParams(ChatRequest r)
    {
        var messages = r.Messages.Select(m => new BetaMessageParam
        {
            Role = m.Role == "assistant" ? Role.Assistant : Role.User,
            Content = m.Text,
        }).ToList();

        var betas = new List<ApiEnum<string, AnthropicBeta>>();
        var p = new MessageCreateParams
        {
            Model = r.Model,
            MaxTokens = r.MaxTokens,
            Messages = messages,
        };
        if (!string.IsNullOrWhiteSpace(r.System)) p = p with { System = r.System };
        // 旧世代モデル用。新しいモデルでは ParameterPlanner が事前に外している
#pragma warning disable CS0618
        if (r.Temperature is { } t) p = p with { Temperature = t };
        if (r.TopP is { } tp) p = p with { TopP = tp };
#pragma warning restore CS0618
        if (r.StopSequences.Count > 0) p = p with { StopSequences = r.StopSequences };
        if (r.Effort is { } e) p = p with { OutputConfig = new BetaOutputConfig { Effort = ToEffort(e) } };
        if (r.ShowThinking) p = p with { Thinking = new BetaThinkingConfigAdaptive { Display = Display.Summarized } };
        if (r.UseRefusalFallback)
        {
            betas.Add(AnthropicBeta.ServerSideFallback2026_07_01);
            p = p with { Fallbacks = new Default() };
        }
        if (betas.Count > 0) p = p with { Betas = betas };
        return p;
    }

    static ApiEnum<string, Effort> ToEffort(string e) => e switch
    {
        "low" => Effort.Low,
        "medium" => Effort.Medium,
        "high" => Effort.High,
        "xhigh" => Effort.Xhigh,
        _ => Effort.Max,
    };

    public async IAsyncEnumerable<ChatEvent> StreamAsync(ChatRequest r, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!HasCredential() && _factoryIsDefault)
            throw new InvalidOperationException("ANTHROPIC_API_KEY が未設定のため Claude を呼べない");

        var sw = Stopwatch.StartNew();
        var result = new ChatResult { ModelUsed = r.Model };
        var text = new StringBuilder();
        var thinking = new StringBuilder();

        var stream = Client.Beta.Messages.CreateStreaming(BuildParams(r), ct);
        await using var e = stream.GetAsyncEnumerator(ct);
        while (true)
        {
            BetaRawMessageStreamEvent ev;
            try
            {
                if (!await e.MoveNextAsync()) break;
                ev = e.Current;
            }
            catch (AnthropicRateLimitException ex) { throw new TransientProviderException($"Claude 429 (混雑): {ex.Message}", ex); }
            catch (Anthropic5xxException ex) { throw new TransientProviderException($"Claude 5xx: {ex.Message}", ex); }
            catch (HttpRequestException ex) { throw new TransientProviderException($"Claude に接続できない: {ex.Message}", ex); }

            if (ev.TryPickStart(out var start))
            {
                result.ModelUsed = start.Message.Model;
                result.InputTokens = start.Message.Usage.InputTokens
                    + (start.Message.Usage.CacheReadInputTokens ?? 0)
                    + (start.Message.Usage.CacheCreationInputTokens ?? 0);
            }
            else if (ev.TryPickContentBlockStart(out var bs))
            {
                if (bs.ContentBlock.TryPickBetaFallback(out var fb))
                    result.FallbackNote = $"{fb.From.Model} が拒否 → {fb.To.Model} が続行";
            }
            else if (ev.TryPickContentBlockDelta(out var d))
            {
                if (d.Delta.TryPickText(out var td))
                {
                    result.TimeToFirstTokenMs ??= sw.Elapsed.TotalMilliseconds;
                    text.Append(td.Text);
                    yield return new TextDelta(td.Text);
                }
                else if (d.Delta.TryPickThinking(out var th))
                {
                    result.TimeToFirstTokenMs ??= sw.Elapsed.TotalMilliseconds;
                    thinking.Append(th.Thinking);
                    yield return new ThinkingDelta(th.Thinking);
                }
            }
            else if (ev.TryPickDelta(out var md))
            {
                if (md.Delta.StopReason is { } sr) result.StopReason = sr.Raw();
                result.OutputTokens = md.Usage.OutputTokens;
            }
        }
        result.TotalMs = sw.Elapsed.TotalMilliseconds;
        result.Text = text.ToString();
        result.Thinking = thinking.ToString();
        var genMs = result.TotalMs - (result.TimeToFirstTokenMs ?? 0);
        if (result.OutputTokens > 1 && genMs > 0) result.TokensPerSecond = (result.OutputTokens - 1) / (genMs / 1000.0);
        yield return new Completed(result);
    }

    bool _factoryIsDefault => clientFactory is null;
}
