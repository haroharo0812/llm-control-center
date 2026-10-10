using LlmControl.Core;

namespace LlmControl.App;

/// <summary>プロファイル (モデル + パラメーターの組) を編集し、実際に何が送られるかをその場で見せる。</summary>
public sealed class ProfilesPage : TabPage
{
    readonly AppServices _svc;
    ControlSettings _work;
    readonly ListBox _list = new() { Dock = DockStyle.Fill, Font = Ui.Base, IntegralHeight = false };
    readonly PropertyGrid _grid = new() { Dock = DockStyle.Fill, Font = Ui.Base, ToolbarVisible = false, PropertySort = PropertySort.Categorized };
    readonly DataGridView _plan = Ui.Grid();
    readonly Label _capability = Ui.Label("", Ui.Base, Ui.Muted);
    readonly Label _dirty = Ui.Label("", Ui.Bold, Ui.Warn);

    public ProfilesPage(AppServices svc)
    {
        _svc = svc;
        _work = svc.Settings.DeepClone();
        Text = "プロファイル";
        Padding = new Padding(6);
        _capability.MaximumSize = new Size(900, 0);

        var add = Ui.Button("追加", (_, _) => AddProfile(new ModelProfile { Name = Unique("新しいプロファイル"), ProviderId = "lmstudio", Model = "google/gemma-4-e4b" }));
        var dup = Ui.Button("複製", (_, _) => { if (Current is { } c) AddProfile(CloneOf(c)); });
        var del = Ui.Button("削除", (_, _) =>
        {
            if (Current is not { } c) return;
            _work.Profiles.Remove(c);
            Fill(); MarkDirty();
        });
        var save = Ui.Button("保存して適用", (_, _) => Save(), primary: true);
        var revert = Ui.Button("元に戻す", (_, _) => { _work = _svc.Settings.DeepClone(); Fill(); _dirty.Text = ""; });

        _list.SelectedIndexChanged += (_, _) => ShowCurrent();
        _grid.PropertyValueChanged += (_, _) => { MarkDirty(); var i = _list.SelectedIndex; Fill(); _list.SelectedIndex = Math.Min(i, _list.Items.Count - 1); };

        var leftPanel = new Panel { Dock = DockStyle.Fill };
        leftPanel.Controls.Add(_list);
        leftPanel.Controls.Add(Ui.Row(add, dup, del));

        var planGroup = new GroupBox { Text = "送信時の調整 (このプロファイルで送ると、モデルの仕様に合わせてこう直す)", Dock = DockStyle.Fill, Font = Ui.Bold };
        planGroup.Controls.Add(_plan);
        planGroup.Controls.Add(_capability);
        _capability.Dock = DockStyle.Top;

        var right = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        right.Panel1.Controls.Add(_grid);
        right.Panel2.Controls.Add(planGroup);

        var split = new SplitContainer { Dock = DockStyle.Fill };
        split.Panel1.Controls.Add(leftPanel);
        split.Panel2.Controls.Add(right);
        Controls.Add(split);
        Controls.Add(Ui.Row(save, revert, _dirty));
        HandleCreated += (_, _) => { split.SplitterDistance = 260; right.SplitterDistance = Math.Max(150, Height / 2); };

        _svc.SettingsChanged += () =>
        {
            if (_saving || _dirty.Text == "未保存の変更あり") return;
            _work = _svc.Settings.DeepClone();
            Fill();
        };

        foreach (var m in AnthropicProvider.KnownModels.Concat(["sim-echo", "sim-flaky", "sim-slow", "sim-pii"]))
            if (!ModelChoices.Known.Contains(m)) ModelChoices.Known.Add(m);
        Fill();
    }

    bool _saving;

    public string? SelectedName => Current?.Name;

    ModelProfile? Current => _list.SelectedItem as ModelProfile;

    string Unique(string baseName)
    {
        var n = baseName; int i = 2;
        while (_work.Profiles.Any(p => p.Name == n)) n = $"{baseName} {i++}";
        return n;
    }

    ModelProfile CloneOf(ModelProfile c) => new()
    {
        Name = Unique(c.Name + " のコピー"), ProviderId = c.ProviderId, Model = c.Model, System = c.System, Temperature = c.Temperature,
        TopP = c.TopP, MaxTokens = c.MaxTokens, Seed = c.Seed, Effort = c.Effort, ShowThinking = c.ShowThinking, StopSequences = [.. c.StopSequences],
    };

    void AddProfile(ModelProfile p)
    {
        _work.Profiles.Add(p);
        Fill();
        _list.SelectedItem = p;
        MarkDirty();
    }

    void Fill()
    {
        var cur = Current;
        _list.Items.Clear();
        foreach (var p in _work.Profiles) _list.Items.Add(p);
        if (cur is not null && _list.Items.Contains(cur)) _list.SelectedItem = cur;
        else if (_list.Items.Count > 0) _list.SelectedIndex = 0;
        ShowCurrent();
    }

    public void Select(string name)
    {
        var p = _work.Profiles.FirstOrDefault(x => x.Name == name);
        if (p is not null) _list.SelectedItem = p;
    }

    void ShowCurrent()
    {
        if (Current is not { } p) { _grid.SelectedObject = null; _plan.DataSource = null; return; }
        _grid.SelectedObject = new ProfileEditor(p);
        var plan = ParameterPlanner.Plan(p.ToRequest([new("user", "例: 今日の予定を整理して")]),
            p.ProviderId == "lmstudio" ? _svc.LoadedContext(p.Model) : null);
        var c = plan.Capability;
        _capability.Text = $"{c.Label}: 出力上限 {c.MaxOutputTokens:N0} / コンテキスト {c.ContextWindow:N0} / " +
            $"料金 入力 ${c.InputPerMTok} ・ 出力 ${c.OutputPerMTok} (100 万トークン) / サンプリング指定 {(c.SupportsSampling ? "可" : "不可")} / " +
            $"effort {(c.SupportsEffort ? string.Join("・", c.EffortLevels) : "なし")}  — {c.Note}";
        var e = plan.Effective;
        var rows = plan.Adjustments.Select(a => new { 項目 = a.Parameter, 扱い = Kind(a.Kind), 理由 = a.Reason }).ToList();
        rows.Add(new { 項目 = "→ 実際に送る値", 扱い = "", 理由 =
            $"model={e.Model} max_tokens={e.MaxTokens}" +
            (e.Temperature is { } t ? $" temperature={t}" : "") + (e.TopP is { } tp ? $" top_p={tp}" : "") +
            (e.Seed is { } sd ? $" seed={sd}" : "") + (e.Effort is { } ef ? $" effort={ef}" : "") +
            (e.ShowThinking ? " thinking=adaptive(要約表示)" : "") + (e.UseRefusalFallback ? " fallbacks=default" : "") +
            (e.StopSequences.Count > 0 ? $" stop=[{string.Join(",", e.StopSequences)}]" : "") +
            $"  / 最大費用 ${BudgetGuard.WorstCaseCost(e):0.0000}" });
        _plan.DataSource = rows;
    }

    static string Kind(AdjustKind k) => k switch
    {
        AdjustKind.Dropped => "送らない", AdjustKind.Clamped => "範囲に収める", AdjustKind.Defaulted => "既定値", _ => "注意",
    };

    void MarkDirty() => _dirty.Text = "未保存の変更あり";

    void Save()
    {
        var names = _work.Profiles.Select(p => p.Name).ToList();
        if (names.Any(string.IsNullOrWhiteSpace) || names.Distinct().Count() != names.Count)
        {
            MessageBox.Show(this, "プロファイル名は空にできず、重複もできない", "保存できない", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        // ルール・予算などは別画面で編集中の値を壊さないよう、最新設定のプロファイル部分だけ差し替える
        var s = _svc.Settings.DeepClone();
        s.Profiles = _work.Profiles;
        if (!names.Contains(s.DefaultProfile)) s.DefaultProfile = names.FirstOrDefault() ?? "";
        _saving = true;
        try { _svc.ApplySettings(s); } finally { _saving = false; }
        _work = _svc.Settings.DeepClone();
        Fill();
        _dirty.Text = "保存した";
    }
}
