namespace LlmControl.Core;

/// <summary>会話の 1 発言。Role は "user" / "assistant"。</summary>
public sealed record ChatTurn(string Role, string Text);

/// <summary>
/// 利用者が画面で指定した「こう動かしたい」という要求。
/// どの項目を実際にモデルへ送るかは <see cref="ParameterPlanner"/> がモデルの仕様を見て決める。
/// </summary>
public sealed class ChatRequest
{
    public string ProviderId { get; set; } = "";
    public string Model { get; set; } = "";
    public string? System { get; set; }
    public List<ChatTurn> Messages { get; set; } = [];
    public double? Temperature { get; set; }
    public double? TopP { get; set; }
    public int MaxTokens { get; set; } = 1024;
    public List<string> StopSequences { get; set; } = [];
    public int? Seed { get; set; }
    /// <summary>Claude の思考の深さ (low / medium / high / xhigh / max)。</summary>
    public string? Effort { get; set; }
    /// <summary>Claude の思考の要約を表示するか。</summary>
    public bool ShowThinking { get; set; }
    /// <summary>拒否時に別モデルへ自動で回すか (Claude のみ)。</summary>
    public bool UseRefusalFallback { get; set; } = true;

    public ChatRequest Clone() => new()
    {
        ProviderId = ProviderId, Model = Model, System = System,
        Messages = [.. Messages], Temperature = Temperature, TopP = TopP,
        MaxTokens = MaxTokens, StopSequences = [.. StopSequences], Seed = Seed,
        Effort = Effort, ShowThinking = ShowThinking, UseRefusalFallback = UseRefusalFallback,
    };

    public string LastUserText => Messages.LastOrDefault(m => m.Role == "user")?.Text ?? "";
}

public sealed class ChatResult
{
    public string Text { get; set; } = "";
    public string Thinking { get; set; } = "";
    public string ModelUsed { get; set; } = "";
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public string StopReason { get; set; } = "";
    public double? TimeToFirstTokenMs { get; set; }
    public double TotalMs { get; set; }
    public double? TokensPerSecond { get; set; }
    /// <summary>サーバー側で拒否→別モデルに切り替わったときの記録。</summary>
    public string? FallbackNote { get; set; }
}

/// <summary>ストリーミング中に UI へ流す出来事。</summary>
public abstract record ChatEvent;
public sealed record TextDelta(string Text) : ChatEvent;
public sealed record ThinkingDelta(string Text) : ChatEvent;
public sealed record Completed(ChatResult Result) : ChatEvent;

public sealed record ModelInfo(
    string Id,
    string DisplayName,
    string State,          // loaded / not-loaded / available
    int? MaxContext,
    string Detail);

public interface ILlmProvider
{
    string Id { get; }
    string DisplayName { get; }
    bool IsLocal { get; }
    /// <summary>接続先が使える状態か (鍵の有無・サーバーの起動など)。</summary>
    Task<(bool ok, string message)> CheckAsync(CancellationToken ct);
    Task<IReadOnlyList<ModelInfo>> ListModelsAsync(CancellationToken ct);
    IAsyncEnumerable<ChatEvent> StreamAsync(ChatRequest request, CancellationToken ct);
}

/// <summary>相手側の一時的な失敗 (再試行してよいもの)。</summary>
public sealed class TransientProviderException(string message, Exception? inner = null)
    : Exception(message, inner);
