using LlmControl.Core;

namespace LlmControl.App;

/// <summary>接続先の状態と本日の利用状況。</summary>
public sealed class StatusPage : TabPage
{
    readonly AppServices _svc;
    readonly DataGridView _providers = Ui.Grid();
    readonly DataGridView _today = Ui.Grid();
    readonly Label _budget = Ui.Label("", Ui.Title);
    readonly ProgressBar _bar = new() { Width = 420, Height = 18, Maximum = 1000 };
    readonly Label _flow = Ui.Label(
        "問い合わせ 1 回の流れ:  ① 入力検査 (禁止語・個人情報の伏字・ローカル限定語)  →  ② ルーティング (規則で送り先を決定)  →  " +
        "③ パラメーター調整 (モデルが受け付けない項目を外す)  →  ④ 予算・回数の確認  →  ⑤ 呼び出し (一時エラーは再試行、だめなら予備へ)  →  " +
        "⑥ 出力検査  →  ⑦ 監査ログ", Ui.Base, Ui.Muted);

    public StatusPage(AppServices svc)
    {
        _svc = svc;
        Text = "状況";
        Padding = new Padding(10);
        _flow.MaximumSize = new Size(1100, 0);

        var refresh = Ui.Button("状態を確認", async (_, _) => await RefreshAsync(), primary: true);
        var g1 = new GroupBox { Text = "接続先", Dock = DockStyle.Top, Height = 170, Font = Ui.Bold };
        g1.Controls.Add(_providers);
        var g2 = new GroupBox { Text = "本日の利用 (監査ログから集計)", Dock = DockStyle.Fill, Font = Ui.Bold };
        g2.Controls.Add(_today);

        Controls.Add(g2);
        Controls.Add(g1);
        Controls.Add(Ui.Row(_budget, _bar));
        Controls.Add(Ui.Row(refresh, _flow));
    }

    public async Task RefreshAsync()
    {
        var rows = new List<object>();
        foreach (var p in _svc.Providers)
        {
            var (ok, msg) = await p.CheckAsync(default);
            string models = "";
            if (ok)
            {
                try { var list = await p.ListModelsAsync(default); models = string.Join(", ", list.Take(4).Select(m => m.State == "loaded" ? m.Id + " (読込済)" : m.Id)) + (list.Count > 4 ? $" ほか {list.Count - 4} 件" : ""); }
                catch (Exception ex) { models = "一覧を取れない: " + ex.Message; }
            }
            rows.Add(new { 提供元 = p.DisplayName, 種別 = p.IsLocal ? "ローカル" : "クラウド", 状態 = ok ? "利用可" : "利用不可", 詳細 = msg, モデル = models });
        }
        _providers.DataSource = rows;
        foreach (DataGridViewRow r in _providers.Rows)
            r.Cells[2].Style.ForeColor = r.Cells[2].Value as string == "利用可" ? Ui.Ok : Ui.Bad;

        var today = _svc.Audit.ReadAll().Where(e => e.Time.Date == DateTime.Today).ToList();
        _today.DataSource = AuditLog.Summarize(today, e => $"{e.Provider}:{e.Model}").Select(s => new
        {
            モデル = s.Key, 回数 = s.Count, 失敗等 = s.Errors, 入力トークン = s.InTok, 出力トークン = s.OutTok,
            費用USD = s.Cost.ToString("0.00000"), 平均秒 = (s.AvgMs / 1000).ToString("0.0"), 平均tok毎秒 = s.AvgTps?.ToString("0.0") ?? "-",
        }).ToList();

        var spent = _svc.Budget.SpentToday;
        var limit = _svc.Settings.Budget.DailyLimitUsd;
        _budget.Text = limit > 0 ? $"本日 ${spent:0.0000} / 上限 ${limit}" : $"本日 ${spent:0.0000} (上限なし)";
        _bar.Value = limit > 0 ? (int)Math.Min(1000, spent / limit * 1000) : 0;
    }
}

/// <summary>同じ問いを複数のプロファイルに投げて、速さ・長さ・費用を比べる。</summary>
public sealed class BenchmarkPage : TabPage
{
    readonly AppServices _svc;
    readonly TextBox _prompt = new() { Multiline = true, Dock = DockStyle.Fill, Font = Ui.Base, Text = "東京タワーの高さを一文で答えてください。" };
    readonly CheckedListBox _profiles = new() { Dock = DockStyle.Fill, Font = Ui.Base, CheckOnClick = true, IntegralHeight = false };
    readonly NumericUpDown _runs = Ui.Num(1, 20, 1);
    readonly DataGridView _rows = Ui.Grid(), _summary = Ui.Grid();
    readonly TextBox _detail = Ui.Multi(readOnly: true);
    readonly Button _run, _stop;
    readonly Label _state = Ui.Label("", Ui.Base, Ui.Muted);
    readonly List<BenchmarkRow> _results = [];
    CancellationTokenSource? _cts;

    public BenchmarkPage(AppServices svc)
    {
        _svc = svc;
        Text = "比較・計測";
        Padding = new Padding(6);
        _run = Ui.Button("計測開始", async (_, _) => await RunAsync(), primary: true);
        _stop = Ui.Button("中止", (_, _) => _cts?.Cancel());
        _stop.Enabled = false;

        var top = new TableLayoutPanel { Dock = DockStyle.Top, Height = 150, ColumnCount = 2 };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 60));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
        top.Controls.Add(_prompt, 0, 0);
        top.Controls.Add(_profiles, 1, 0);

        _rows.SelectionChanged += (_, _) =>
        {
            if (_rows.CurrentRow?.Index is int i && i < _results.Count)
            {
                var r = _results[i];
                _detail.Text = (r.Ok ? r.Text : "失敗: " + r.Error) +
                    (r.Adjustments.Count > 0 ? "\r\n\r\n[送信時の調整]\r\n" + string.Join("\r\n", r.Adjustments.Select(a => $"{a.Parameter}: {a.Reason}")) : "");
            }
        };

        var lower = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        var g1 = new GroupBox { Text = "集計", Dock = DockStyle.Top, Height = 150, Font = Ui.Bold };
        g1.Controls.Add(_summary);
        var g2 = new GroupBox { Text = "1 回ごとの結果", Dock = DockStyle.Fill, Font = Ui.Bold };
        g2.Controls.Add(_rows);
        lower.Panel1.Controls.Add(g2);
        lower.Panel1.Controls.Add(g1);
        var g3 = new GroupBox { Text = "選んだ結果の本文", Dock = DockStyle.Fill, Font = Ui.Bold };
        g3.Controls.Add(_detail);
        lower.Panel2.Controls.Add(g3);

        Controls.Add(lower);
        Controls.Add(Ui.Row(Ui.Label("各プロファイルの回数"), _runs, _run, _stop, _state));
        Controls.Add(top);
        Controls.Add(Ui.Row(Ui.Label("問い (左) と比べるプロファイル (右でチェック)。ルーティングと予備経路は通さず、ガードレールと予算は通す。", Ui.Base, Ui.Muted)));
        HandleCreated += (_, _) => lower.SplitterDistance = Math.Max(200, Height * 45 / 100);
        svc.SettingsChanged += Fill;
        Fill();
    }

    void Fill()
    {
        var checkedNames = _profiles.CheckedItems.Cast<string>().ToHashSet();
        _profiles.Items.Clear();
        foreach (var p in _svc.Settings.Profiles) _profiles.Items.Add(p.Name, checkedNames.Contains(p.Name));
    }

    public void Check(params string[] names)
    {
        for (int i = 0; i < _profiles.Items.Count; i++) _profiles.SetItemChecked(i, names.Contains(_profiles.Items[i] as string));
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string Prompt { get => _prompt.Text; set => _prompt.Text = value; }
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int Runs { get => (int)_runs.Value; set => _runs.Value = value; }

    public async Task RunAsync()
    {
        var selected = _svc.Settings.Profiles.Where(p => _profiles.CheckedItems.Contains(p.Name)).ToList();
        if (selected.Count == 0) { _state.Text = "プロファイルを 1 つ以上チェックする"; return; }
        _results.Clear();
        _rows.DataSource = null;
        _run.Enabled = false; _stop.Enabled = true;
        _cts = new CancellationTokenSource();
        await _svc.RefreshLoadedAsync();
        var ui = SynchronizationContext.Current!;
        var total = selected.Count * (int)_runs.Value;
        try
        {
            await Task.Run(() => _svc.Benchmark.RunAsync(_prompt.Text, selected, (int)_runs.Value,
                row => ui.Post(_ => { _results.Add(row); ShowRows(); _state.Text = $"{_results.Count}/{total} 件"; }, null), _cts.Token));
            _state.Text = $"完了 ({_results.Count} 件)";
        }
        catch (OperationCanceledException) { _state.Text = "中止した"; }
        catch (Exception ex) { _state.Text = "失敗: " + ex.Message; }
        finally { _run.Enabled = true; _stop.Enabled = false; _cts.Dispose(); _cts = null; }
    }

    void ShowRows()
    {
        _rows.DataSource = _results.Select(r => new
        {
            プロファイル = r.Profile, 回 = r.Run, 結果 = r.Ok ? "成功" : "失敗", 初回秒 = r.TtftMs is { } t ? (t / 1000).ToString("0.00") : "-",
            全体秒 = (r.TotalMs / 1000).ToString("0.00"), tok毎秒 = r.TokensPerSecond?.ToString("0.0") ?? "-",
            入力 = r.InputTokens, 出力 = r.OutputTokens, 費用USD = r.CostUsd.ToString("0.00000"),
            本文 = r.Ok ? (r.Text.Length > 60 ? r.Text[..60] + "…" : r.Text) : r.Error,
        }).ToList();
        _summary.DataSource = BenchmarkRunner.Aggregate(_results).Select(a => new
        {
            プロファイル = a.Profile, 成功 = a.Ok, 平均初回秒 = a.AvgTtft is { } t ? (t / 1000).ToString("0.00") : "-",
            平均全体秒 = (a.AvgTotal / 1000).ToString("0.00"), 平均tok毎秒 = a.AvgTps?.ToString("0.0") ?? "-", 費用計USD = a.Cost.ToString("0.00000"),
        }).ToList();
    }

    public IReadOnlyList<BenchmarkRow> Results => _results;
}

/// <summary>監査ログの一覧・集計・CSV 出力。</summary>
public sealed class AuditPage : TabPage
{
    readonly AppServices _svc;
    readonly DataGridView _grid = Ui.Grid(), _sum = Ui.Grid();
    readonly ComboBox _group = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140, Font = Ui.Base };
    readonly ComboBox _outcome = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120, Font = Ui.Base };
    readonly TextBox _detail = Ui.Multi(readOnly: true);
    List<AuditEntry> _shown = [];

    public AuditPage(AppServices svc)
    {
        _svc = svc;
        Text = "監査ログ";
        Padding = new Padding(6);
        _group.Items.AddRange(["モデル別", "日別", "プロファイル別", "結果別"]);
        _group.SelectedIndex = 0;
        _outcome.Items.AddRange(["すべて", "ok", "blocked", "error", "cancelled"]);
        _outcome.SelectedIndex = 0;
        _group.SelectedIndexChanged += (_, _) => Reload();
        _outcome.SelectedIndexChanged += (_, _) => Reload();

        var csv = Ui.Button("CSV に書き出す", (_, _) =>
        {
            using var d = new SaveFileDialog { Filter = "CSV|*.csv", FileName = $"llm-audit-{DateTime.Now:yyyyMMdd}.csv" };
            if (d.ShowDialog(this) == DialogResult.OK) { _svc.Audit.ExportCsv(d.FileName); MessageBox.Show(this, "書き出した: " + d.FileName); }
        });
        var open = Ui.Button("ログの場所を開く", (_, _) => System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{_svc.Audit.Path}\""));

        _grid.SelectionChanged += (_, _) =>
        {
            if (_grid.CurrentRow?.Index is int i && i < _shown.Count)
            {
                var e = _shown[i];
                _detail.Text = $"[入力 (伏字後)]\r\n{e.Input}\r\n\r\n[出力]\r\n{e.Output}\r\n\r\n[制御の記録]\r\n" + string.Join("\r\n", e.Notes);
            }
        };

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        var g1 = new GroupBox { Text = "集計", Dock = DockStyle.Top, Height = 160, Font = Ui.Bold };
        g1.Controls.Add(_sum);
        split.Panel1.Controls.Add(_grid);
        split.Panel1.Controls.Add(g1);
        split.Panel2.Controls.Add(_detail);
        Controls.Add(split);
        Controls.Add(Ui.Row(Ui.Button("再読み込み", (_, _) => Reload(), primary: true), Ui.Label("集計:"), _group, Ui.Label("結果:"), _outcome, csv, open,
            Ui.Label("入力は伏字後の文だけを記録する", Ui.Base, Ui.Muted)));
        HandleCreated += (_, _) => split.SplitterDistance = Math.Max(200, Height * 60 / 100);
    }

    public void Reload()
    {
        var all = _svc.Audit.ReadAll();
        _shown = all.Where(e => _outcome.SelectedIndex <= 0 || e.Outcome == (string)_outcome.SelectedItem!).OrderByDescending(e => e.Time).ToList();
        _grid.DataSource = _shown.Select(e => new
        {
            時刻 = e.Time.ToString("MM/dd HH:mm:ss"), 結果 = e.Outcome, プロファイル = e.Profile, モデル = e.Model,
            入力 = e.InputTokens, 出力 = e.OutputTokens, 費用USD = e.CostUsd.ToString("0.00000"), 秒 = (e.TotalMs / 1000).ToString("0.0"),
            tok毎秒 = e.TokensPerSecond?.ToString("0.0") ?? "-", 試行 = e.Attempts, 問い = e.Input.Length > 40 ? e.Input[..40] + "…" : e.Input,
        }).ToList();
        foreach (DataGridViewRow r in _grid.Rows)
            r.Cells[1].Style.ForeColor = (r.Cells[1].Value as string) switch { "ok" => Ui.Ok, "blocked" => Ui.Warn, _ => Ui.Bad };
        Func<AuditEntry, string> key = _group.SelectedIndex switch
        {
            1 => e => e.Time.ToString("yyyy-MM-dd"), 2 => e => e.Profile, 3 => e => e.Outcome, _ => e => e.Model,
        };
        _sum.DataSource = AuditLog.Summarize(_shown, key).Select(s => new
        {
            区分 = s.Key, 回数 = s.Count, 失敗等 = s.Errors, 入力トークン = s.InTok, 出力トークン = s.OutTok,
            費用USD = s.Cost.ToString("0.00000"), 平均秒 = (s.AvgMs / 1000).ToString("0.0"), 平均tok毎秒 = s.AvgTps?.ToString("0.0") ?? "-",
        }).ToList();
    }
}
