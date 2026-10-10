using LlmControl.Core;

namespace LlmControl.App;

/// <summary>画面どうしで共有する部品をまとめる。</summary>
public sealed class AppServices
{
    public string DataDir { get; }
    public string SettingsPath => Path.Combine(DataDir, "settings.json");
    public ControlSettings Settings { get; set; }
    public AuditLog Audit { get; }
    public BudgetGuard Budget { get; }
    public LmStudioControl Lms { get; }
    public LmStudioProvider LmStudio { get; private set; }
    public AnthropicProvider Claude { get; } = new();
    public SimulatedProvider Simulator { get; } = new();
    public ControlPipeline Pipeline { get; private set; } = null!;
    public BenchmarkRunner Benchmark { get; private set; } = null!;

    /// <summary>lms ps の結果 (読み込み済みモデル)。チャット前に更新する。</summary>
    public IReadOnlyList<LoadedModel> Loaded { get; set; } = [];

    public event Action? SettingsChanged;

    public AppServices(string? dataDir = null)
    {
        DataDir = dataDir ?? ControlSettings.DataDir;
        Directory.CreateDirectory(DataDir);
        Settings = ControlSettings.Load(SettingsPath);
        Audit = new AuditLog(Path.Combine(DataDir, "audit.jsonl"));
        Budget = new BudgetGuard(Settings.Budget, () => DateTime.Now);
        Budget.Seed(Audit.SpentOn(DateOnly.FromDateTime(DateTime.Now)));
        Lms = new LmStudioControl(new ProcessRunner());
        LmStudio = MakeLmStudio();
        Rebuild();
    }

    LmStudioProvider MakeLmStudio() =>
        new(new HttpClient { BaseAddress = new Uri(Settings.LmStudioBaseUrl), Timeout = Timeout.InfiniteTimeSpan }, Lms);

    void Rebuild()
    {
        ILlmProvider[] providers = [LmStudio, Claude, Simulator];
        Pipeline = new ControlPipeline(providers, () => Settings, Budget, Audit) { LoadedContextLookup = LoadedContext };
        Benchmark = new BenchmarkRunner(Pipeline.Providers, () => Settings, Budget) { LoadedContextLookup = LoadedContext };
    }

    public int? LoadedContext(string model) =>
        Loaded.FirstOrDefault(m => m.Identifier == model || m.ModelKey == model)?.ContextLength;

    public async Task RefreshLoadedAsync()
    {
        try { Loaded = await Lms.ListLoadedAsync(CancellationToken.None); }
        catch { Loaded = []; }
    }

    public void ApplySettings(ControlSettings s)
    {
        var urlChanged = s.LmStudioBaseUrl != Settings.LmStudioBaseUrl;
        Settings = s;
        // 予算は同じ BudgetGuard を使い続ける (本日の実績を失わない) ため中身だけ写す
        Budget.Policy.DailyLimitUsd = s.Budget.DailyLimitUsd;
        Budget.Policy.PerRequestLimitUsd = s.Budget.PerRequestLimitUsd;
        Budget.Policy.RequestsPerMinute = s.Budget.RequestsPerMinute;
        s.Budget = Budget.Policy;
        if (urlChanged) LmStudio = MakeLmStudio();
        Rebuild();
        Settings.Save(SettingsPath);
        SettingsChanged?.Invoke();
    }

    public IEnumerable<ILlmProvider> Providers => Pipeline.Providers.Values;
}
