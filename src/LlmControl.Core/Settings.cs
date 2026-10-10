using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LlmControl.Core;

public sealed class RetryPolicy
{
    public int MaxAttempts { get; set; } = 3;
    public int InitialDelayMs { get; set; } = 500;
    public double Multiplier { get; set; } = 2.0;
    public int TimeoutSeconds { get; set; } = 180;
}

/// <summary>画面で編集してファイルに保存する設定一式。API キーは含めない。</summary>
public sealed class ControlSettings
{
    public string LmStudioBaseUrl { get; set; } = "http://localhost:1234/";
    public List<ModelProfile> Profiles { get; set; } = [];
    public List<RoutingRule> Rules { get; set; } = [];
    public string DefaultProfile { get; set; } = "";
    /// <summary>主経路が失敗したときに順に試すプロファイル名。</summary>
    public List<string> FallbackChain { get; set; } = [];
    public GuardrailPolicy Guardrails { get; set; } = new();
    public BudgetPolicy Budget { get; set; } = new();
    public RetryPolicy Retry { get; set; } = new();

    public static ControlSettings CreateDefault() => new()
    {
        Profiles =
        [
            new() { Name = "ローカル標準", ProviderId = "lmstudio", Model = "google/gemma-4-e4b", Temperature = 0.7, MaxTokens = 512,
                    System = "あなたは日本語で簡潔に答えるアシスタントです。" },
            new() { Name = "ローカル厳密", ProviderId = "lmstudio", Model = "google/gemma-4-e4b", Temperature = 0.0, Seed = 42, MaxTokens = 512,
                    System = "事実だけを短く答える。分からないときは分からないと言う。" },
            new() { Name = "Claude 標準", ProviderId = "anthropic", Model = "claude-opus-5-5", Effort = "medium", MaxTokens = 4096 },
            new() { Name = "Claude 熟考", ProviderId = "anthropic", Model = "claude-opus-5-5", Effort = "high", ShowThinking = true, MaxTokens = 16000 },
            new() { Name = "Claude 軽量", ProviderId = "anthropic", Model = "claude-haiku-5-5", Effort = "low", MaxTokens = 1024 },
            new() { Name = "シミュレーター", ProviderId = "sim", Model = "sim-echo", Temperature = 0.5, MaxTokens = 256 },
        ],
        Rules =
        [
            new() { Name = "設計・レビューは熟考", Condition = RuleCondition.ContainsAny, Value = "設計,レビュー,アーキテクチャ", TargetProfile = "Claude 熟考" },
            new() { Name = "長文は Claude", Condition = RuleCondition.LongerThan, Value = "2000", TargetProfile = "Claude 標準" },
            new() { Name = "短い質問はローカル", Condition = RuleCondition.ShorterThan, Value = "200", TargetProfile = "ローカル標準" },
        ],
        DefaultProfile = "ローカル標準",
        FallbackChain = ["Claude 軽量", "シミュレーター"],
    };

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    public static ControlSettings Load(string path)
    {
        if (!File.Exists(path)) return CreateDefault();
        try { return JsonSerializer.Deserialize<ControlSettings>(File.ReadAllText(path, Encoding.UTF8), Json) ?? CreateDefault(); }
        catch (JsonException) { return CreateDefault(); }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json), Encoding.UTF8);
    }

    public ControlSettings DeepClone() =>
        JsonSerializer.Deserialize<ControlSettings>(JsonSerializer.Serialize(this, Json), Json)!;

    public static string DataDir =>
        Environment.GetEnvironmentVariable("LLMCONTROL_DATA")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LlmControlCenter");
}
