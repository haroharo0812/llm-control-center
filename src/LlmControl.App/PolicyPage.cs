using LlmControl.Core;

namespace LlmControl.App;

/// <summary>ルーティング規則・ガードレール・予算・再試行を編集し、送らずに判定だけ試せる画面。</summary>
public sealed class PolicyPage : TabPage
{
    readonly AppServices _svc;
    readonly DataGridView _rules = new()
    {
        Dock = DockStyle.Fill, AllowUserToAddRows = true, RowHeadersVisible = true, Font = Ui.Base, BackgroundColor = Color.White,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.CellSelect,
    };
    readonly ComboBox _default = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200, Font = Ui.Base };
    readonly TextBox _fallback = new() { Width = 360, Font = Ui.Base };
    readonly TextBox _blocked = Ui.Multi(), _localOnly = Ui.Multi(), _watch = Ui.Multi();
    readonly CheckBox _maskIn = new() { Text = "入力の個人情報を伏せて送る", AutoSize = true, Font = Ui.Base };
    readonly CheckBox _maskOut = new() { Text = "出力の個人情報を伏せて表示", AutoSize = true, Font = Ui.Base };
    readonly NumericUpDown _maxChars = Ui.Num(100, 1_000_000, 20000, inc: 1000);
    readonly NumericUpDown _daily = Ui.Num(0, 10_000, 5, 2, 0.5m), _perReq = Ui.Num(0, 1000, 0.5m, 3, 0.05m), _rpm = Ui.Num(0, 10_000, 20);
    readonly NumericUpDown _attempts = Ui.Num(1, 10, 3), _delay = Ui.Num(0, 60_000, 500, inc: 100), _timeout = Ui.Num(5, 3600, 180, inc: 10);
    readonly TextBox _url = new() { Width = 260, Font = Ui.Base };
    readonly TextBox _test = new() { Font = Ui.Base, Dock = DockStyle.Fill, Multiline = true, Text = "社外秘の議事録を要約して。連絡先は taro@example.com" };
    readonly TextBox _verdict = Ui.Multi(readOnly: true);
    readonly Label _status = Ui.Label("", Ui.Bold, Ui.Ok);

    public PolicyPage(AppServices svc)
    {
        _svc = svc;
        Text = "ルール・制限";
        Padding = new Padding(6);
        AutoScroll = true;

        _rules.Columns.Add(new DataGridViewCheckBoxColumn { Name = "有効", FillWeight = 30 });
        _rules.Columns.Add(new DataGridViewTextBoxColumn { Name = "規則名", FillWeight = 100 });
        var cond = new DataGridViewComboBoxColumn { Name = "条件", FillWeight = 80, DisplayMember = "Text", ValueMember = "Value" };
        cond.Items.AddRange(CondItems.Cast<object>().ToArray());
        _rules.Columns.Add(cond);
        _rules.Columns.Add(new DataGridViewTextBoxColumn { Name = "値 (語はカンマ区切り / 文字数)", FillWeight = 120 });
        _rules.Columns.Add(new DataGridViewComboBoxColumn { Name = "行き先プロファイル", FillWeight = 100 });
        _rules.DataError += (_, e) => e.ThrowException = false;

        var save = Ui.Button("保存して適用", (_, _) => Save(), primary: true);
        var revert = Ui.Button("元に戻す", (_, _) => Load());
        var up = Ui.Button("↑", (_, _) => MoveRule(-1));
        var down = Ui.Button("↓", (_, _) => MoveRule(1));

        var routeGroup = Group("① ルーティング (上から順に評価し、最初に当てはまった規則で送り先を決める)", 200);
        routeGroup.Controls.Add(_rules);
        routeGroup.Controls.Add(Ui.Row(Ui.Label("どれにも当たらないとき:"), _default, Ui.Label("失敗時の予備 (順に, カンマ区切り):"), _fallback, up, down));

        var guard = Group("② ガードレール", 180);
        var gt = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 2 };
        for (int i = 0; i < 3; i++) gt.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.3f));
        gt.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        gt.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        gt.Controls.Add(Ui.Label("禁止語 (含むと送らない・1 行 1 語)"), 0, 0);
        gt.Controls.Add(Ui.Label("ローカル限定語 (含むとクラウドへ出さない)"), 1, 0);
        gt.Controls.Add(Ui.Label("出力の監視語 (含むと警告)"), 2, 0);
        gt.Controls.Add(_blocked, 0, 1); gt.Controls.Add(_localOnly, 1, 1); gt.Controls.Add(_watch, 2, 1);
        guard.Controls.Add(gt);
        guard.Controls.Add(Ui.Row(_maskIn, _maskOut, Ui.Label("入力の上限文字数"), _maxChars));

        var limits = Group("③ 予算・回数・再試行・接続先", 120);
        limits.Controls.Add(Ui.Row(
            Ui.Label("1 日の上限 $"), _daily, Ui.Label("1 回の上限 $"), _perReq, Ui.Label("1 分あたり回数"), _rpm,
            Ui.Label("(0 = 無制限)", Ui.Base, Ui.Muted)));
        limits.Controls.Add(Ui.Row(
            Ui.Label("試行回数"), _attempts, Ui.Label("初回待ち ms (倍々で増える)"), _delay, Ui.Label("時間切れ 秒"), _timeout,
            Ui.Label("LM Studio の URL"), _url));

        var test = Group("④ 試し判定 (モデルには送らない)", 230);
        var tt = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2 };
        tt.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        tt.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        tt.Controls.Add(_test, 0, 0);
        tt.Controls.Add(_verdict, 1, 0);
        test.Controls.Add(tt);
        test.Controls.Add(Ui.Row(Ui.Button("判定する (未保存の設定で)", (_, _) => DryRun(), primary: true)));

        Controls.Add(test);
        Controls.Add(limits);
        Controls.Add(guard);
        Controls.Add(routeGroup);
        Controls.Add(Ui.Row(save, revert, _status));
        _svc.SettingsChanged += () => { if (!_saving) Load(); };
        Load();
    }

    static readonly (string Text, RuleCondition Value)[] CondTuples =
    [
        ("常に", RuleCondition.Always), ("語を含む", RuleCondition.ContainsAny), ("文字数が超える", RuleCondition.LongerThan), ("文字数が未満", RuleCondition.ShorterThan),
    ];
    static readonly List<CondItem> CondItems = CondTuples.Select(t => new CondItem(t.Text, t.Value)).ToList();
    public sealed record CondItem(string Text, RuleCondition Value);

    static GroupBox Group(string title, int height) => new() { Text = title, Dock = DockStyle.Top, Height = height, Font = Ui.Bold, Padding = new Padding(6) };

    bool _saving;

    void Load()
    {
        var s = _svc.Settings;
        var names = s.Profiles.Select(p => p.Name).ToArray();
        var target = (DataGridViewComboBoxColumn)_rules.Columns[4];
        target.Items.Clear();
        target.Items.AddRange(names);
        _rules.Rows.Clear();
        foreach (var r in s.Rules)
            _rules.Rows.Add(r.Enabled, r.Name, r.Condition, r.Value, names.Contains(r.TargetProfile) ? r.TargetProfile : null!);
        _default.Items.Clear();
        _default.Items.AddRange(names);
        _default.SelectedItem = s.DefaultProfile;
        _fallback.Text = string.Join(", ", s.FallbackChain);
        _blocked.Text = string.Join("\r\n", s.Guardrails.BlockedTerms);
        _localOnly.Text = string.Join("\r\n", s.Guardrails.LocalOnlyTerms);
        _watch.Text = string.Join("\r\n", s.Guardrails.OutputWatchTerms);
        _maskIn.Checked = s.Guardrails.MaskPiiInInput;
        _maskOut.Checked = s.Guardrails.MaskPiiInOutput;
        _maxChars.Value = Math.Clamp(s.Guardrails.MaxInputChars, (int)_maxChars.Minimum, (int)_maxChars.Maximum);
        _daily.Value = s.Budget.DailyLimitUsd; _perReq.Value = s.Budget.PerRequestLimitUsd; _rpm.Value = s.Budget.RequestsPerMinute;
        _attempts.Value = s.Retry.MaxAttempts; _delay.Value = s.Retry.InitialDelayMs; _timeout.Value = Math.Clamp(s.Retry.TimeoutSeconds, 5, 3600);
        _url.Text = s.LmStudioBaseUrl;
        _status.Text = "";
    }

    static List<string> Lines(TextBox t) => [.. t.Lines.Select(l => l.Trim()).Where(l => l.Length > 0)];

    ControlSettings Collect()
    {
        var s = _svc.Settings.DeepClone();
        s.Rules = [];
        foreach (DataGridViewRow row in _rules.Rows)
        {
            if (row.IsNewRow) continue;
            s.Rules.Add(new RoutingRule
            {
                Enabled = row.Cells[0].Value is true,
                Name = row.Cells[1].Value as string ?? "",
                Condition = row.Cells[2].Value is RuleCondition c ? c : RuleCondition.ContainsAny,
                Value = row.Cells[3].Value?.ToString() ?? "",
                TargetProfile = row.Cells[4].Value as string ?? "",
            });
        }
        s.DefaultProfile = _default.SelectedItem as string ?? s.DefaultProfile;
        s.FallbackChain = [.. _fallback.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        s.Guardrails = new GuardrailPolicy
        {
            BlockedTerms = Lines(_blocked), LocalOnlyTerms = Lines(_localOnly), OutputWatchTerms = Lines(_watch),
            MaskPiiInInput = _maskIn.Checked, MaskPiiInOutput = _maskOut.Checked, MaxInputChars = (int)_maxChars.Value,
        };
        s.Budget = new BudgetPolicy { DailyLimitUsd = _daily.Value, PerRequestLimitUsd = _perReq.Value, RequestsPerMinute = (int)_rpm.Value };
        s.Retry = new RetryPolicy { MaxAttempts = (int)_attempts.Value, InitialDelayMs = (int)_delay.Value, TimeoutSeconds = (int)_timeout.Value, Multiplier = 2 };
        s.LmStudioBaseUrl = _url.Text.Trim().EndsWith('/') ? _url.Text.Trim() : _url.Text.Trim() + "/";
        return s;
    }

    void Save()
    {
        var s = Collect();
        var names = s.Profiles.Select(p => p.Name).ToHashSet();
        var bad = s.Rules.Where(r => !names.Contains(r.TargetProfile)).Select(r => r.Name)
            .Concat(s.FallbackChain.Where(n => !names.Contains(n))).ToList();
        if (bad.Count > 0)
        {
            _status.ForeColor = Ui.Bad;
            _status.Text = "行き先のプロファイルが見つからない: " + string.Join("、", bad);
            return;
        }
        if (!Uri.TryCreate(s.LmStudioBaseUrl, UriKind.Absolute, out _))
        {
            _status.ForeColor = Ui.Bad;
            _status.Text = "LM Studio の URL が正しくない";
            return;
        }
        _saving = true;
        try { _svc.ApplySettings(s); } finally { _saving = false; }
        _status.ForeColor = Ui.Ok;
        _status.Text = $"保存した ({DateTime.Now:HH:mm:ss})";
    }

    void MoveRule(int delta)
    {
        if (_rules.CurrentRow is not { IsNewRow: false } row) return;
        int i = row.Index, j = i + delta;
        if (j < 0 || j >= _rules.Rows.Count - 1) return;
        var values = row.Cells.Cast<DataGridViewCell>().Select(c => c.Value!).ToArray();
        _rules.Rows.RemoveAt(i);
        _rules.Rows.Insert(j, values);
        _rules.CurrentCell = _rules.Rows[j].Cells[1];
    }

    public void SetTestText(string text) => _test.Text = text;

    public void DryRun()
    {
        var s = Collect();
        var text = _test.Text;
        var lines = new List<string>();
        var g = Guardrails.CheckInput(text, s.Guardrails);
        if (g.Blocked)
        {
            _verdict.Text = "■ 送信しない\r\n" + g.BlockReason;
            return;
        }
        lines.Add("■ 入力検査");
        lines.Add(g.Findings.Count == 0 ? "  個人情報らしき文字列なし" : "  伏字: " + string.Join("、", g.Findings.Select(f => $"{f.Kind}「{f.Original}」→{f.Replacement}")));
        if (g.ForceLocal) lines.Add("  " + g.ForceLocalReason);
        lines.Add("  送る文: " + g.Text);
        try
        {
            var d = Router.Decide(g.Text, s.Rules, s.Profiles, s.DefaultProfile, s.FallbackChain, g.ForceLocal,
                id => _svc.Pipeline.Providers.TryGetValue(id, out var p) && p.IsLocal);
            lines.Add("");
            lines.Add("■ 経路");
            lines.Add($"  {d.Primary} — {d.Reason}");
            if (d.Fallbacks.Count > 0) lines.Add("  失敗時: " + string.Join(" → ", d.Fallbacks.Select(f => f.Name)));
            var plan = ParameterPlanner.Plan(d.Primary.ToRequest([new("user", g.Text)]), _svc.LoadedContext(d.Primary.Model));
            lines.Add("");
            lines.Add("■ パラメーター");
            if (plan.Adjustments.Count == 0) lines.Add("  調整なし");
            foreach (var a in plan.Adjustments) lines.Add($"  {a.Parameter}: {a.Reason}");
            var worst = BudgetGuard.WorstCaseCost(plan.Effective);
            lines.Add("");
            lines.Add("■ 予算");
            lines.Add($"  最大 ${worst:0.0000} / 1 回の上限 ${s.Budget.PerRequestLimitUsd} / 本日の実績 ${_svc.Budget.SpentToday:0.0000} (日次上限 ${s.Budget.DailyLimitUsd})");
            if (s.Budget.PerRequestLimitUsd > 0 && worst > s.Budget.PerRequestLimitUsd) lines.Add("  → 1 回の上限を超えるので、この経路は飛ばされる");
        }
        catch (InvalidOperationException ex)
        {
            lines.Add("■ 経路を決められない: " + ex.Message);
        }
        _verdict.Text = string.Join("\r\n", lines);
        ScrollControlIntoView(_verdict);
    }
}
